using IpCamera.Cameras;
using IpCamera.Streaming;
using IpCamera.VideoStreams;
using MacroDeck.Plugin.Testing.Fakes;
using MacroDeck.Sdk.VideoStreams;
using NUnit.Framework;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using System.Threading.Channels;

namespace IpCamera.Tests;

[TestFixture]
public sealed class CameraStreamProviderTests
{
	private static readonly ILogger _logger = new LoggerConfiguration().CreateLogger();

	[OneTimeTearDown]
	public void DisposeLogger()
	{
		(_logger as IDisposable)?.Dispose();
	}

	private static CameraDefinition Camera(
		string id = "camera-1",
		CameraSourceKind kind = CameraSourceKind.Snapshot)
	{
		return new CameraDefinition(
			id,
			"Front door",
			kind,
			kind == CameraSourceKind.Rtsp
				? new Uri("rtsp://127.0.0.1/live")
				: new Uri("http://127.0.0.1/snapshot.jpg"),
			null,
			null,
			5,
			640,
			"tcp");
	}

	private static async Task<CameraRegistry> RegistryAsync(params CameraDefinition[] cameras)
	{
		var registry = new CameraRegistry(camera => new StatefulStream(camera));
		await registry.SetCamerasAsync(cameras, CancellationToken.None);
		return registry;
	}

	private static CameraStreamProvider Provider(CameraRegistry registry)
	{
		var endpoint = new StubEndpoint();
		return new CameraStreamProvider(
			registry,
			endpoint,
			endpoint,
			new FakeVideoStreamProviderContext(),
			_logger);
	}

	[Test]
	public async Task Every_configured_camera_is_listed_with_its_state()
	{
		await using var registry = await RegistryAsync(Camera("one"), Camera("two"));
		await using var provider = Provider(registry);

		var streams = await provider.GetStreamsAsync(CancellationToken.None);

		Assert.That(streams.Select(stream => stream.Id), Is.EquivalentTo(["one", "two"]));
	}

	[Test]
	public async Task The_setup_frame_size_is_reported_before_the_first_live_frame()
	{
		var camera = Camera("one") with { StreamWidth = 1920, StreamHeight = 1080 };
		await using var registry = await RegistryAsync(camera);
		await using var provider = Provider(registry);

		var stream = (await provider.GetStreamsAsync(CancellationToken.None)).Single();

		Assert.Multiple(() =>
		{
			Assert.That(stream.Width, Is.EqualTo(1920));
			Assert.That(stream.Height, Is.EqualTo(1080));
		});
	}

	[Test]
	public async Task An_idle_camera_is_still_reported_as_openable()
	{
		// Macro Deck's readers do not open a stream reported as Disconnected or Unavailable, and the
		// producer only starts when a reader opens one. Reporting it as Connecting keeps it openable.
		await using var registry = await RegistryAsync(Camera());
		await using var provider = Provider(registry);

		var streams = await provider.GetStreamsAsync(CancellationToken.None);

		Assert.That(streams.Single().State, Is.EqualTo(VideoStreamState.Connecting));
	}

	[Test]
	public async Task Opening_a_stream_returns_the_loopback_mjpeg_address()
	{
		await using var registry = await RegistryAsync(Camera());
		await using var provider = Provider(registry);

		var description = await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["mjpeg"]),
			CancellationToken.None);

		Assert.That(description.Transport, Is.EqualTo("mjpeg"));
		Assert.That(description.Url, Is.EqualTo("http://127.0.0.1:41234/camera/camera-1"));
	}

	[Test]
	public async Task An_hls_client_gets_the_hls_address_without_priming_frames()
	{
		var camera = Camera("camera-1", CameraSourceKind.Rtsp);
		var stream = new StatefulStream(camera) { AddHlsViewerResult = true, PrimeResult = false };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		await using var provider = Provider(registry);

		var description = await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["hls", "mjpeg"]),
			CancellationToken.None);

		Assert.Multiple(() =>
		{
			Assert.That(description.Transport, Is.EqualTo("hls"));
			Assert.That(description.Url, Is.EqualTo("http://127.0.0.1:41234/hls/camera-1/index.m3u8"));
			Assert.That(stream.PrimeCalls, Is.Zero);
			Assert.That(stream.HlsViewers, Does.Contain("session-1"));
		});
	}

	[Test]
	public async Task An_hls_disabled_camera_uses_mjpeg_even_when_hls_is_offered()
	{
		var camera = Camera("camera-1", CameraSourceKind.Rtsp) with { HlsEnabled = false };
		var stream = new StatefulStream(camera) { AddHlsViewerResult = true };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		await using var provider = Provider(registry);

		var description = await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["hls", "mjpeg"]),
			CancellationToken.None);

		Assert.Multiple(() =>
		{
			Assert.That(description.Transport, Is.EqualTo("mjpeg"));
			Assert.That(stream.HlsViewers, Is.Empty);
		});
	}

	[Test]
	public async Task An_hls_disabled_camera_refuses_an_hls_only_client()
	{
		var camera = Camera("camera-1", CameraSourceKind.Rtsp) with { HlsEnabled = false };
		var stream = new StatefulStream(camera) { AddHlsViewerResult = true };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		await using var provider = Provider(registry);

		var exception = Assert.ThrowsAsync<VideoStreamException>(() => provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["hls"]),
			CancellationToken.None));

		Assert.That(exception!.ErrorCode, Is.EqualTo(VideoStreamErrorCode.TransportNotAccepted));
	}

	[Test]
	public async Task Opening_a_session_logs_its_transport()
	{
		var camera = Camera("camera-1", CameraSourceKind.Rtsp);
		var stream = new StatefulStream(camera) { AddHlsViewerResult = true };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		var sink = new CapturingSink();
		using var logger = new LoggerConfiguration()
			.MinimumLevel.Information()
			.WriteTo.Sink(sink)
			.CreateLogger();
		var endpoint = new StubEndpoint();
		await using var provider = new CameraStreamProvider(
			registry,
			endpoint,
			endpoint,
			new FakeVideoStreamProviderContext(),
			logger);

		await provider.OpenAsync(
			new VideoStreamOpenRequest("hls-session", camera.Id, ["hls"]),
			CancellationToken.None);
		await provider.OpenAsync(
			new VideoStreamOpenRequest("mjpeg-session", camera.Id, ["mjpeg"]),
			CancellationToken.None);

		var messages = sink.Events
			.Select(evt => evt.RenderMessage(System.Globalization.CultureInfo.InvariantCulture))
			.ToList();
		Assert.Multiple(() =>
		{
			Assert.That(messages, Has.Some.Contains("Opened HLS session for camera"));
			Assert.That(messages, Has.Some.Contains("Opened MJPEG session for camera"));
			Assert.That(messages, Has.Some.Contains("Front door"));
		});
	}

	[Test]
	public async Task An_mjpeg_client_uses_mjpeg_even_when_hls_is_available()
	{
		var camera = Camera("camera-1", CameraSourceKind.Rtsp);
		var stream = new StatefulStream(camera) { AddHlsViewerResult = true };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		await using var provider = Provider(registry);

		var description = await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["mjpeg"]),
			CancellationToken.None);

		Assert.Multiple(() =>
		{
			Assert.That(description.Transport, Is.EqualTo("mjpeg"));
			Assert.That(stream.HlsViewers, Is.Empty);
			Assert.That(stream.PrimeCalls, Is.EqualTo(1));
		});
	}

	[Test]
	public async Task An_hls_failure_falls_back_to_mjpeg_when_both_are_accepted()
	{
		var camera = Camera("camera-1", CameraSourceKind.Rtsp);
		var stream = new StatefulStream(camera) { AddHlsViewerResult = false, PrimeResult = true };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		await using var provider = Provider(registry);

		var description = await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["hls", "mjpeg"]),
			CancellationToken.None);

		Assert.That(description.Transport, Is.EqualTo("mjpeg"));
	}

	[Test]
	public async Task An_rtsp_camera_that_fails_hls_and_only_offers_hls_is_unavailable()
	{
		var camera = Camera("camera-1", CameraSourceKind.Rtsp);
		var stream = new StatefulStream(camera) { AddHlsViewerResult = false };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		await using var provider = Provider(registry);

		var exception = Assert.ThrowsAsync<VideoStreamException>(() => provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["hls"]),
			CancellationToken.None));

		Assert.That(exception!.ErrorCode, Is.EqualTo(VideoStreamErrorCode.StreamUnavailable));
	}

	[Test]
	public async Task Closing_and_suspending_an_hls_session_release_the_viewer()
	{
		var camera = Camera("camera-1", CameraSourceKind.Rtsp);
		var stream = new StatefulStream(camera) { AddHlsViewerResult = true };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		await using var provider = Provider(registry);

		await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["hls"]),
			CancellationToken.None);
		await provider.SuspendAsync("session-1", CancellationToken.None);
		Assert.That(stream.HlsViewers, Is.Empty);

		await provider.ResumeAsync("session-1", CancellationToken.None);
		Assert.That(stream.HlsViewers, Does.Contain("session-1"));

		await provider.CloseAsync("session-1", VideoStreamSessionReason.ConsumerClosed, CancellationToken.None);
		Assert.That(stream.HlsViewers, Is.Empty);
	}

	[Test]
	public async Task An_unknown_stream_is_refused_with_the_matching_code()
	{
		await using var registry = await RegistryAsync(Camera());
		await using var provider = Provider(registry);

		var exception = Assert.ThrowsAsync<VideoStreamException>(() => provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "no-such-camera", ["mjpeg"]),
			CancellationToken.None));

		Assert.That(exception!.ErrorCode, Is.EqualTo(VideoStreamErrorCode.UnknownStream));
	}

	[Test]
	public async Task A_client_without_mjpeg_is_refused_for_a_camera_without_hls()
	{
		await using var registry = await RegistryAsync(Camera());
		await using var provider = Provider(registry);

		var exception = Assert.ThrowsAsync<VideoStreamException>(() => provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["hls"]),
			CancellationToken.None));

		Assert.That(exception!.ErrorCode, Is.EqualTo(VideoStreamErrorCode.TransportNotAccepted));
	}

	[Test]
	public async Task A_camera_that_sends_no_frame_refuses_the_session()
	{
		var camera = Camera();
		var stream = new StatefulStream(camera) { PrimeResult = false };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		await using var provider = Provider(registry);

		var exception = Assert.ThrowsAsync<VideoStreamException>(() => provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", camera.Id, ["mjpeg"]),
			CancellationToken.None));

		Assert.That(exception!.ErrorCode, Is.EqualTo(VideoStreamErrorCode.StreamUnavailable));
	}

	[Test]
	public async Task A_failed_camera_reports_its_session_as_reconnecting()
	{
		var camera = Camera();
		var stream = new StatefulStream(camera);
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		var context = new FakeVideoStreamProviderContext();
		var endpoint = new StubEndpoint();
		await using var provider = new CameraStreamProvider(registry, endpoint, endpoint, context, _logger);

		await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", camera.Id, ["mjpeg"]),
			CancellationToken.None);

		stream.State = VideoStreamState.Disconnected;
		stream.HasFailed = true;
		await provider.ReportSessionStateAsync("session-1", stream);

		var update = context.Calls.Last(call => call.Kind == VideoStreamProviderCallKind.SessionUpdate);
		Assert.That(update.State, Is.EqualTo(VideoStreamSessionState.Reconnecting));
		Assert.That(update.Reason, Is.EqualTo(VideoStreamSessionReason.SourceLost));
		Assert.That(update.Message, Is.Not.Null);
	}

	[Test]
	public async Task A_recovered_camera_reports_its_session_as_active()
	{
		var camera = Camera();
		var stream = new StatefulStream(camera) { State = VideoStreamState.Connected };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		var context = new FakeVideoStreamProviderContext();
		var endpoint = new StubEndpoint();
		await using var provider = new CameraStreamProvider(registry, endpoint, endpoint, context, _logger);

		await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", camera.Id, ["mjpeg"]),
			CancellationToken.None);
		await provider.ReportSessionStateAsync("session-1", stream);

		var update = context.Calls.Last(call => call.Kind == VideoStreamProviderCallKind.SessionUpdate);
		Assert.That(update.State, Is.EqualTo(VideoStreamSessionState.Active));
		Assert.That(update.Reason, Is.EqualTo(VideoStreamSessionReason.SourceRecovered));
	}

	[Test]
	public async Task An_hls_failure_and_recovery_update_the_hls_session()
	{
		var camera = Camera("camera-1", CameraSourceKind.Rtsp);
		var stream = new StatefulStream(camera) { AddHlsViewerResult = true };
		await using var registry = new CameraRegistry(_ => stream);
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		var context = new FakeVideoStreamProviderContext();
		var endpoint = new StubEndpoint();
		await using var provider = new CameraStreamProvider(registry, endpoint, endpoint, context, _logger);

		await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", "camera-1", ["hls"]),
			CancellationToken.None);

		stream.IsHlsLive = false;
		stream.HlsHasFailed = true;
		await provider.ReportSessionStateAsync("session-1", stream);
		var failed = context.Calls.Last(call => call.Kind == VideoStreamProviderCallKind.SessionUpdate);
		Assert.Multiple(() =>
		{
			Assert.That(failed.State, Is.EqualTo(VideoStreamSessionState.Reconnecting));
			Assert.That(failed.Reason, Is.EqualTo(VideoStreamSessionReason.SourceLost));
		});

		stream.IsHlsLive = true;
		stream.HlsHasFailed = false;
		await provider.ReportSessionStateAsync("session-1", stream);
		var recovered = context.Calls.Last(call => call.Kind == VideoStreamProviderCallKind.SessionUpdate);
		Assert.Multiple(() =>
		{
			Assert.That(recovered.State, Is.EqualTo(VideoStreamSessionState.Active));
			Assert.That(recovered.Reason, Is.EqualTo(VideoStreamSessionReason.SourceRecovered));
		});
	}

	private sealed class StatefulStream(CameraDefinition definition) : IFrameStream
	{
		public CameraDefinition Definition => definition;

		public VideoStreamState State { get; set; } = VideoStreamState.Disconnected;

		public bool HasFailed { get; set; }

		public DateTimeOffset? LastFrameAt => null;

		public int? Width => null;

		public int? Height => null;

		public bool IsHlsLive { get; set; }

		public bool HlsHasFailed { get; set; }

		public string? HlsDirectory => IsHlsLive ? "hls" : null;

		public byte[]? CurrentFrame => null;

		public List<string> HlsViewers { get; } = [];

		public event EventHandler? StateChanged
		{
			add { }
			remove { }
		}

		public FrameSubscription Subscribe()
		{
			return new FrameSubscription(Channel.CreateBounded<byte[]>(1).Reader, () => { });
		}

		public Task RestartAsync()
		{
			return Task.CompletedTask;
		}

		public bool PrimeResult { get; set; } = true;

		public int PrimeCalls { get; private set; }

		public Task<bool> PrimeAsync(TimeSpan timeout, CancellationToken cancellationToken)
		{
			PrimeCalls++;
			return Task.FromResult(PrimeResult);
		}

		public bool AddHlsViewerResult { get; set; }

		public Task<bool> AddHlsViewerAsync(string sessionId, TimeSpan timeout, CancellationToken cancellationToken)
		{
			if (!AddHlsViewerResult)
			{
				return Task.FromResult(false);
			}

			HlsViewers.Add(sessionId);
			IsHlsLive = true;
			return Task.FromResult(true);
		}

		public void RemoveHlsViewer(string sessionId)
		{
			HlsViewers.Remove(sessionId);
		}

		public ValueTask DisposeAsync()
		{
			return ValueTask.CompletedTask;
		}
	}

	private sealed class CapturingSink : ILogEventSink
	{
		public List<LogEvent> Events { get; } = [];

		public void Emit(LogEvent logEvent)
		{
			Events.Add(logEvent);
		}
	}

	private sealed class StubEndpoint : IMjpegEndpoint, IHlsEndpoint
	{
		public string UrlFor(string cameraId)
		{
			return $"http://127.0.0.1:41234/camera/{cameraId}";
		}

		public string HlsUrlFor(string cameraId)
		{
			return $"http://127.0.0.1:41234/hls/{cameraId}/index.m3u8";
		}
	}
}
