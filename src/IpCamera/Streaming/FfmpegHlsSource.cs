using System.Diagnostics;
using System.Text;
using IpCamera.Cameras;
using MacroDeck.Sdk.VideoStreams;
using Serilog;

namespace IpCamera.Streaming;

/// <summary>
/// Turns an RTSP camera into live HLS by copying its video stream into fMP4 segments with ffmpeg. One
/// process runs per camera while at least one HLS client watches it; the last client leaving stops it
/// after a short idle delay and removes the temp directory.
/// </summary>
internal sealed class FfmpegHlsSource : IHlsSource
{
	private const int MaxErrorLines = 20;

	private static readonly TimeSpan _defaultIdleStopDelay = TimeSpan.FromSeconds(20);

	private readonly FfmpegLocator _ffmpeg;
	private readonly CameraDefinition _camera;
	private readonly ILogger _logger;
	private readonly Func<CameraDefinition, IReadOnlyList<string>> _argumentBuilder;
	private readonly TimeSpan _idleStopDelay;
	private readonly object _gate = new();
	private readonly HashSet<string> _viewers = new(StringComparer.Ordinal);
	private readonly CancellationTokenSource _dispose = new();

	private Task? _pump;
	private CancellationTokenSource? _run;
	private CancellationTokenSource? _idleStop;
	private VideoStreamState _state = VideoStreamState.Disconnected;
	private bool _hasFailed;
	private bool _disposed;

	public FfmpegHlsSource(
		FfmpegLocator ffmpeg,
		CameraDefinition camera,
		ILogger logger,
		string? rootDirectory = null,
		TimeSpan? idleStopDelay = null,
		Func<CameraDefinition, IReadOnlyList<string>>? argumentBuilder = null)
	{
		_ffmpeg = ffmpeg;
		_camera = camera;
		_logger = logger.ForContext<FfmpegHlsSource>().ForContext("Camera", camera.Name);
		_argumentBuilder = argumentBuilder ?? BuildArguments;
		_idleStopDelay = idleStopDelay ?? _defaultIdleStopDelay;
		var root = rootDirectory ?? Path.Combine(Path.GetTempPath(), "IpCamera", "hls");
		DirectoryPath = Path.Combine(root, camera.Id);
	}

	public string DirectoryPath { get; }

	public event EventHandler? StateChanged;

	public VideoStreamState State
	{
		get
		{
			lock (_gate)
			{
				return _state;
			}
		}
	}

	public bool HasFailed
	{
		get
		{
			lock (_gate)
			{
				return _hasFailed;
			}
		}
	}

	public async Task<bool> AddViewerAsync(
		string sessionId,
		TimeSpan timeout,
		CancellationToken cancellationToken)
	{
		lock (_gate)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			_viewers.Add(sessionId);
			CancelIdleStop();
			EnsureRunning();
		}

		var deadline = DateTime.UtcNow + timeout;

		while (DateTime.UtcNow < deadline)
		{
			if (IsConnected())
			{
				return true;
			}

			if (IsFailed())
			{
				break;
			}

			try
			{
				await Task.Delay(100, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				break;
			}
		}

		RemoveViewer(sessionId);
		await StopIfIdleAsync().ConfigureAwait(false);
		return false;
	}

	public void RemoveViewer(string sessionId)
	{
		lock (_gate)
		{
			if (!_viewers.Remove(sessionId))
			{
				return;
			}

			if (_viewers.Count == 0)
			{
				ScheduleIdleStop();
			}
		}
	}

	public async Task RestartAsync()
	{
		Task? pump;
		CancellationTokenSource? run;

		lock (_gate)
		{
			if (_disposed || _viewers.Count == 0)
			{
				return;
			}

			pump = _pump;
			run = _run;
			_pump = null;
			_run = null;
		}

		if (run is not null)
		{
			await run.CancelAsync().ConfigureAwait(false);
		}

		if (pump is not null)
		{
			try
			{
				await pump.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
			}
		}

		run?.Dispose();
		SetIdle();

		lock (_gate)
		{
			if (_viewers.Count > 0 && !_disposed)
			{
				EnsureRunning();
			}
		}
	}

	internal static IReadOnlyList<string> BuildArguments(CameraDefinition camera)
	{
		return
		[
			"-hide_banner",
			"-nostdin",
			"-loglevel", "error",
			"-rtsp_transport", camera.RtspTransport,
			"-i", FfmpegFrameSource.BuildInputUrl(camera),
			"-an",
			"-map", "0:v:0",
			"-c:v", "copy",
			// Apple's HLS player wants hvc1 for HEVC; with H.264 the mp4 muxer keeps avc1.
			"-tag:v", "hvc1",
			"-f", "hls",
			"-hls_time", "2",
			"-hls_list_size", "6",
			"-hls_flags", "delete_segments+independent_segments+omit_endlist+temp_file",
			"-hls_segment_type", "fmp4",
			"-hls_fmp4_init_filename", HlsFiles.InitName,
			"-hls_segment_filename", "seg_%05d.m4s",
			HlsFiles.PlaylistName
		];
	}

	// Callers hold _gate.
	private void EnsureRunning()
	{
		if (_pump is not null)
		{
			return;
		}

		CancelIdleStop();
		_run = CancellationTokenSource.CreateLinkedTokenSource(_dispose.Token);
		var token = _run.Token;
		_pump = Task.Run(() => PumpAsync(token));
	}

	// Callers hold _gate.
	private void CancelIdleStop()
	{
		_idleStop?.Cancel();
		_idleStop?.Dispose();
		_idleStop = null;
	}

	// Callers hold _gate.
	private void ScheduleIdleStop()
	{
		CancelIdleStop();
		var stop = CancellationTokenSource.CreateLinkedTokenSource(_dispose.Token);
		_idleStop = stop;
		_ = StopAfterIdleAsync(stop);
	}

	private async Task StopAfterIdleAsync(CancellationTokenSource stop)
	{
		try
		{
			await Task.Delay(_idleStopDelay, stop.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			return;
		}

		lock (_gate)
		{
			if (!ReferenceEquals(_idleStop, stop))
			{
				return;
			}

			_idleStop = null;
		}

		await StopIfIdleAsync().ConfigureAwait(false);
	}

	private async Task StopIfIdleAsync()
	{
		Task? pump;
		CancellationTokenSource? run;

		lock (_gate)
		{
			if (_viewers.Count > 0 || _pump is null)
			{
				return;
			}

			CancelIdleStop();
			pump = _pump;
			run = _run;
			_pump = null;
			_run = null;
		}

		if (run is not null)
		{
			await run.CancelAsync().ConfigureAwait(false);
		}

		if (pump is not null)
		{
			try
			{
				await pump.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
			}
		}

		run?.Dispose();
		SetIdle();
	}

	private async Task PumpAsync(CancellationToken cancellationToken)
	{
		var backoff = TimeSpan.FromSeconds(1);

		while (!cancellationToken.IsCancellationRequested)
		{
			SetState(VideoStreamState.Connecting);
			Process? process = null;
			StderrTail? stderr = null;

			try
			{
				if (_ffmpeg.Path is not { } executable)
				{
					throw new FrameSourceException("ffmpeg was not found on this computer.");
				}

				PrepareDirectory();
				process = Start(executable, cancellationToken);
				stderr = new StderrTail(process.StandardError);

				if (await WaitUntilReadyOrExitAsync(process, cancellationToken).ConfigureAwait(false) &&
					!process.HasExited)
				{
					backoff = TimeSpan.FromSeconds(1);
					SetConnected();
				}

				await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
				var reason = Redact(await stderr.ReadAsync().ConfigureAwait(false));
				throw new FrameSourceException($"ffmpeg stopped: {reason}");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception exception) when (exception is not OutOfMemoryException)
			{
				SetFailed();
				_logger.Warning("Camera HLS source failed: {Reason}", exception.Message);
			}
			finally
			{
				Kill(process);
				CleanupDirectory();
				process?.Dispose();
			}

			try
			{
				await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				break;
			}

			backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, TimeSpan.FromSeconds(15).Ticks));
		}

		SetIdle();
	}

	private async Task<bool> WaitUntilReadyOrExitAsync(Process process, CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			if (process.HasExited)
			{
				return false;
			}

			if (IsPlaylistReady())
			{
				return true;
			}

			await Task.Delay(100, cancellationToken).ConfigureAwait(false);
		}

		return false;
	}

	private bool IsPlaylistReady()
	{
		var playlistPath = Path.Combine(DirectoryPath, HlsFiles.PlaylistName);
		var initPath = Path.Combine(DirectoryPath, HlsFiles.InitName);

		if (!TryCreateInfo(initPath, out var init) || init.Length == 0)
		{
			return false;
		}

		if (ReadPlaylist(playlistPath) is not { } playlist ||
			!playlist.StartsWith("#EXTM3U", StringComparison.Ordinal))
		{
			return false;
		}

		foreach (var line in playlist.Split('\n'))
		{
			var name = line.Trim();
			if (name.Length == 0 || name[0] == '#' || !HlsFiles.IsSegmentName(name))
			{
				continue;
			}

			if (TryCreateInfo(Path.Combine(DirectoryPath, name), out var segment) && segment.Length > 0)
			{
				return true;
			}
		}

		return false;
	}

	private static string? ReadPlaylist(string path)
	{
		try
		{
			using var file = new FileStream(
				path,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 4096,
				FileOptions.SequentialScan);
			using var reader = new StreamReader(file, Encoding.UTF8);
			return reader.ReadToEnd();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	private static bool TryCreateInfo(string path, out FileInfo info)
	{
		try
		{
			info = new FileInfo(path);
			return info.Exists;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
		{
			info = null!;
			return false;
		}
	}

	private Process Start(string executable, CancellationToken cancellationToken)
	{
		var startInfo = new ProcessStartInfo(executable)
		{
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
			WorkingDirectory = DirectoryPath
		};

		foreach (var argument in _argumentBuilder(_camera))
		{
			startInfo.ArgumentList.Add(argument);
		}

		var process = new Process { StartInfo = startInfo };

		try
		{
			if (!process.Start())
			{
				process.Dispose();
				throw new FrameSourceException("ffmpeg could not be started.");
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			process.Dispose();
			cancellationToken.ThrowIfCancellationRequested();
			throw new FrameSourceException($"ffmpeg could not be started: {exception.Message}", exception);
		}

		return process;
	}

	private void PrepareDirectory()
	{
		CleanupDirectory();
		Directory.CreateDirectory(DirectoryPath);
	}

	private void CleanupDirectory()
	{
		try
		{
			if (Directory.Exists(DirectoryPath))
			{
				Directory.Delete(DirectoryPath, recursive: true);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			_logger.Debug("Could not remove the HLS segment directory: {Reason}", exception.Message);
		}
	}

	private string Redact(string message)
	{
		return FfmpegFrameSource.Redact(_camera, message);
	}

	private static void Kill(Process? process)
	{
		if (process is null)
		{
			return;
		}

		try
		{
			if (!process.HasExited)
			{
				process.Kill(entireProcessTree: true);
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
		{
		}
	}

	private bool IsConnected()
	{
		lock (_gate)
		{
			return _state == VideoStreamState.Connected;
		}
	}

	private bool IsFailed()
	{
		lock (_gate)
		{
			return _hasFailed;
		}
	}

	private void SetConnected()
	{
		SetState(VideoStreamState.Connected);
	}

	private void SetState(VideoStreamState state)
	{
		bool changed;

		lock (_gate)
		{
			changed = _state != state;
			_state = state;

			if (state == VideoStreamState.Connected && _hasFailed)
			{
				_hasFailed = false;
				changed = true;
			}
		}

		if (changed)
		{
			StateChanged?.Invoke(this, EventArgs.Empty);
		}
	}

	private void SetFailed()
	{
		bool changed;

		lock (_gate)
		{
			changed = !_hasFailed || _state != VideoStreamState.Disconnected;
			_hasFailed = true;
			_state = VideoStreamState.Disconnected;
		}

		if (changed)
		{
			StateChanged?.Invoke(this, EventArgs.Empty);
		}
	}

	private void SetIdle()
	{
		bool changed;

		lock (_gate)
		{
			changed = _hasFailed || _state != VideoStreamState.Disconnected;
			_hasFailed = false;
			_state = VideoStreamState.Disconnected;
		}

		if (changed)
		{
			StateChanged?.Invoke(this, EventArgs.Empty);
		}
	}

	public async ValueTask DisposeAsync()
	{
		Task? pump;
		CancellationTokenSource? run;

		lock (_gate)
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;
			pump = _pump;
			run = _run;
			_pump = null;
			_run = null;
			_viewers.Clear();
			CancelIdleStop();
		}

		await _dispose.CancelAsync().ConfigureAwait(false);

		if (run is not null)
		{
			await run.CancelAsync().ConfigureAwait(false);
		}

		if (pump is not null)
		{
			try
			{
				await pump.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
			}
		}

		run?.Dispose();
		CleanupDirectory();
		_dispose.Dispose();
	}

	/// <summary>Keeps the end of ffmpeg's error output so a failure has a reason to log.</summary>
	private sealed class StderrTail
	{
		private readonly Queue<string> _lines = new();
		private readonly Task _reader;
		private readonly object _gate = new();

		public StderrTail(StreamReader reader)
		{
			_reader = ReadLoopAsync(reader);
		}

		public async Task<string> ReadAsync()
		{
			try
			{
				await _reader.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
			}
			catch (TimeoutException)
			{
			}

			lock (_gate)
			{
				return _lines.Count == 0 ? "no error output" : string.Join(" | ", _lines);
			}
		}

		private async Task ReadLoopAsync(StreamReader reader)
		{
			try
			{
				while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
				{
					lock (_gate)
					{
						if (_lines.Count == MaxErrorLines)
						{
							_lines.Dequeue();
						}

						_lines.Enqueue(line);
					}
				}
			}
			catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
			{
			}
		}
	}
}
