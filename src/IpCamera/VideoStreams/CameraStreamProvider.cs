using System.Collections.Concurrent;
using System.Threading.Channels;
using IpCamera.Cameras;
using IpCamera.Streaming;
using MacroDeck.Localization;
using MacroDeck.Sdk.VideoStreams;
using Serilog;

namespace IpCamera.VideoStreams;

/// <summary>
/// Offers every configured camera as one stream. Macro Deck fetches the frames from the loopback relay, so
/// the camera itself never has to be reachable from the device showing the widget.
/// </summary>
internal sealed class CameraStreamProvider : IVideoStreamProvider, IAsyncDisposable
{
	private const string HlsTransport = "hls";
	private const string MjpegTransport = "mjpeg";
	private static readonly TimeSpan _primeTimeout = TimeSpan.FromSeconds(10);

	private readonly CameraRegistry _registry;
	private readonly IMjpegEndpoint _endpoint;
	private readonly IHlsEndpoint _hlsEndpoint;
	private readonly IVideoStreamProviderContext _context;
	private readonly ILogger _logger;
	private readonly CancellationTokenSource _dispose = new();
	private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
	private readonly Channel<bool> _pendingNotifications = Channel.CreateBounded<bool>(
		new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

	private Task? _notificationLoop;

	public CameraStreamProvider(
		CameraRegistry registry,
		IMjpegEndpoint endpoint,
		IHlsEndpoint hlsEndpoint,
		IVideoStreamProviderContext context,
		ILogger logger)
	{
		_registry = registry;
		_endpoint = endpoint;
		_hlsEndpoint = hlsEndpoint;
		_context = context;
		_logger = logger.ForContext<CameraStreamProvider>();
	}

	public string Id => "cameras";

	public LocalizedText Name => Strings.VideoStreams.Provider.Name();

	public void Start()
	{
		_registry.StreamChanged += OnStreamChanged;
		_notificationLoop = Task.Run(() => NotifyLoopAsync(_dispose.Token));
	}

	public Task<IReadOnlyList<VideoStreamDescriptor>> GetStreamsAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		IReadOnlyList<VideoStreamDescriptor> streams = _registry.Cameras
			.Select(camera =>
			{
				var stream = _registry.Find(camera.Id);
				return new VideoStreamDescriptor(
					camera.Id,
					LocalizedText.FromLiteral(camera.Name),
					Description(camera.Kind),
					stream?.Width ?? camera.StreamWidth,
					stream?.Height ?? camera.StreamHeight,
					HasAudio: false,
					State: ReportState(stream?.State ?? VideoStreamState.Disconnected));
			})
			.ToList();

		return Task.FromResult(streams);
	}

	public async Task<VideoStreamSessionDescription> OpenAsync(
		VideoStreamOpenRequest request,
		CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		var camera = _registry.Cameras.FirstOrDefault(candidate => candidate.Id == request.StreamId)
			?? throw new VideoStreamException(
				VideoStreamErrorCode.UnknownStream,
				$"No camera with id '{request.StreamId}' is configured.");

		var stream = _registry.Find(camera.Id);
		var hlsAttempted = false;

		if (camera.Kind == CameraSourceKind.Rtsp &&
			camera.HlsEnabled &&
			request.AcceptedTransports.Contains(HlsTransport, StringComparer.Ordinal) &&
			stream is not null)
		{
			hlsAttempted = true;
			if (await stream
				.AddHlsViewerAsync(request.SessionId, _primeTimeout, cancellationToken)
				.ConfigureAwait(false))
			{
				_sessions[request.SessionId] = new Session(camera.Id, IsHls: true);
				_logger.Information("Opened HLS session for camera {Camera}.", camera.Name);
				return VideoStreamSessionDescription.Hls(_hlsEndpoint.HlsUrlFor(camera.Id));
			}
		}

		if (!request.AcceptedTransports.Contains(MjpegTransport, StringComparer.Ordinal))
		{
			throw hlsAttempted
				? new VideoStreamException(
					VideoStreamErrorCode.StreamUnavailable,
					"The camera did not deliver HLS in time.")
				: new VideoStreamException(
					VideoStreamErrorCode.TransportNotAccepted,
					"This provider serves MJPEG only.");
		}

		if (stream is not null)
		{
			var primed = await stream.PrimeAsync(_primeTimeout, cancellationToken).ConfigureAwait(false);
			if (!primed)
			{
				throw new VideoStreamException(
					VideoStreamErrorCode.StreamUnavailable,
					"The camera did not deliver a frame in time.");
			}
		}

		_sessions[request.SessionId] = new Session(camera.Id, IsHls: false);
		_logger.Information("Opened MJPEG session for camera {Camera}.", camera.Name);

		return VideoStreamSessionDescription.Mjpeg(_endpoint.UrlFor(camera.Id));
	}

	public Task SuspendAsync(string sessionId, CancellationToken cancellationToken)
	{
		if (_sessions.TryGetValue(sessionId, out var session) && session.IsHls)
		{
			_registry.Find(session.CameraId)?.RemoveHlsViewer(sessionId);
		}

		return Task.CompletedTask;
	}

	public async Task<VideoStreamSessionDescription?> ResumeAsync(
		string sessionId,
		CancellationToken cancellationToken)
	{
		if (!_sessions.TryGetValue(sessionId, out var session) || !session.IsHls)
		{
			return null;
		}

		var stream = _registry.Find(session.CameraId);
		if (stream is null ||
			!await stream
				.AddHlsViewerAsync(sessionId, _primeTimeout, cancellationToken)
				.ConfigureAwait(false))
		{
			throw new VideoStreamException(
				VideoStreamErrorCode.StreamUnavailable,
				"The camera did not deliver HLS in time.");
		}

		return null;
	}

	public Task CloseAsync(
		string sessionId,
		VideoStreamSessionReason reason,
		CancellationToken cancellationToken)
	{
		// The relay aborts the HTTP response, which ends the MJPEG subscription; only the session
		// bookkeeping is left here. An HLS session also releases its viewer from the remux pipeline.
		if (_sessions.TryRemove(sessionId, out var session) && session.IsHls)
		{
			_registry.Find(session.CameraId)?.RemoveHlsViewer(sessionId);
		}

		return Task.CompletedTask;
	}

	private static LocalizedText Description(CameraSourceKind kind)
	{
		return kind switch
		{
			CameraSourceKind.Rtsp => Strings.VideoStreams.Kinds.Rtsp(),
			CameraSourceKind.Mjpeg => Strings.VideoStreams.Kinds.Mjpeg(),
			_ => Strings.VideoStreams.Kinds.Snapshot()
		};
	}

	/// <summary>
	/// A configured camera can always be opened, even when its source is not running yet: Macro Deck's
	/// readers refuse to open a stream reported as <c>Disconnected</c> or <c>Unavailable</c>, and the
	/// producer only starts once somebody opens it. Reporting the idle state as <c>Connected</c> breaks
	/// that deadlock; <c>Connecting</c> would be just as openable but reads worse in a picker.
	/// </summary>
	private static VideoStreamState ReportState(VideoStreamState state)
	{
		return state == VideoStreamState.Connected ? VideoStreamState.Connected : VideoStreamState.Connecting;
	}

	private void OnStreamChanged(IFrameStream stream)
	{
		_pendingNotifications.Writer.TryWrite(true);

		foreach (var (sessionId, session) in _sessions)
		{
			if (session.CameraId == stream.Definition.Id)
			{
				_ = ReportSessionStateAsync(sessionId, stream);
			}
		}
	}

	internal async Task ReportSessionStateAsync(string sessionId, IFrameStream stream)
	{
		try
		{
			var isHls = _sessions.TryGetValue(sessionId, out var session) && session.IsHls;

			if (isHls ? stream.IsHlsLive : stream.State == VideoStreamState.Connected)
			{
				await _context.UpdateSessionAsync(
					sessionId,
					VideoStreamSessionState.Active,
					reason: VideoStreamSessionReason.SourceRecovered,
					cancellationToken: _dispose.Token).ConfigureAwait(false);
			}
			else if (isHls ? stream.HlsHasFailed : stream.HasFailed)
			{
				await _context.UpdateSessionAsync(
					sessionId,
					VideoStreamSessionState.Reconnecting,
					reason: VideoStreamSessionReason.SourceLost,
					message: Strings.VideoStreams.Session.Offline(),
					cancellationToken: _dispose.Token).ConfigureAwait(false);
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			_logger.Debug("Could not report a session state: {Reason}", exception.Message);
		}
	}

	private async Task NotifyLoopAsync(CancellationToken cancellationToken)
	{
		try
		{
			while (await _pendingNotifications.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
			{
				while (_pendingNotifications.Reader.TryRead(out _))
				{
				}

				// A camera that reconnects in a loop should not turn into a notification storm.
				await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);

				try
				{
					await _context.NotifyStreamsChangedAsync(Id, cancellationToken).ConfigureAwait(false);
				}
				catch (Exception exception) when (exception is not OperationCanceledException)
				{
					_logger.Debug("Could not report a stream change: {Reason}", exception.Message);
				}
			}
		}
		catch (OperationCanceledException)
		{
		}
	}

	public async ValueTask DisposeAsync()
	{
		_registry.StreamChanged -= OnStreamChanged;
		_pendingNotifications.Writer.TryComplete();

		foreach (var (sessionId, session) in _sessions)
		{
			if (session.IsHls)
			{
				_registry.Find(session.CameraId)?.RemoveHlsViewer(sessionId);
			}
		}

		_sessions.Clear();
		await _dispose.CancelAsync().ConfigureAwait(false);

		if (_notificationLoop is not null)
		{
			try
			{
				await _notificationLoop.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
			}
		}

		_dispose.Dispose();
	}

	private readonly record struct Session(string CameraId, bool IsHls);
}
