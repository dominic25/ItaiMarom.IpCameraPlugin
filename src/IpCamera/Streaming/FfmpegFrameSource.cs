using System.Diagnostics;
using IpCamera.Cameras;

namespace IpCamera.Streaming;

/// <summary>
/// Finds the ffmpeg executable used for RTSP sources. The PATH is the normal case, and
/// <c>IPCAM_FFMPEG_PATH</c> overrides it for a portable install the PATH does not see.
/// </summary>
internal sealed class FfmpegLocator
{
	public FfmpegLocator()
		: this(ResolveFromEnvironment())
	{
	}

	internal FfmpegLocator(string? path)
	{
		Path = path;
	}

	public string? Path { get; }

	public bool IsAvailable => Path is not null;

	private static string? ResolveFromEnvironment()
	{
		var configured = Environment.GetEnvironmentVariable("IPCAM_FFMPEG_PATH");
		if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
		{
			return configured;
		}

		var fileName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
		var searchPath = Environment.GetEnvironmentVariable("PATH");
		if (searchPath is null)
		{
			return null;
		}

		foreach (var directory in searchPath.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
		{
			try
			{
				var candidate = System.IO.Path.Combine(directory.Trim('"'), fileName);
				if (File.Exists(candidate))
				{
					return candidate;
				}
			}
			catch (ArgumentException)
			{
			}
		}

		return null;
	}
}

/// <summary>
/// Turns a camera into JPEG frames by running ffmpeg and reading its <c>mjpeg</c> output: RTSP as RTSP,
/// and a multipart MJPEG camera through the <c>mpjpeg</c> demuxer when its picture shape has to be
/// corrected, since a finished JPEG cannot describe its own shape. One process runs per camera while a
/// client watches it.
/// </summary>
internal sealed class FfmpegFrameSource(FfmpegLocator ffmpeg, CameraDefinition camera) : IFrameSource
{
	public async IAsyncEnumerable<byte[]> ReadFramesAsync(
		[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
	{
		if (ffmpeg.Path is not { } executable)
		{
			throw new FrameSourceException("ffmpeg was not found on this computer.");
		}

		using var process = Start(executable, cancellationToken);
		var stderrTail = new StderrTail(process.StandardError);

		try
		{
			await foreach (var frame in JpegFrameReader
				.ReadAsync(process.StandardOutput.BaseStream, cancellationToken)
				.ConfigureAwait(false))
			{
				yield return frame;
			}
		}
		finally
		{
			Kill(process);
		}

		var reason = Redact(camera, await stderrTail.ReadAsync().ConfigureAwait(false));
		throw new FrameSourceException($"ffmpeg stopped: {reason}");
	}

	internal static string Redact(CameraDefinition camera, string message)
	{
		if (string.IsNullOrEmpty(camera.Password))
		{
			return message;
		}

		return message.Replace(camera.Password, "***", StringComparison.Ordinal);
	}

	internal static IReadOnlyList<string> BuildArguments(CameraDefinition camera)
	{
		var arguments = new List<string>
		{
			"-hide_banner",
			"-nostdin",
			"-loglevel", "error"
		};

		if (camera.Kind == CameraSourceKind.Rtsp)
		{
			arguments.Add("-rtsp_transport");
			arguments.Add(camera.RtspTransport);
		}
		else
		{
			// A multipart MJPEG response is a stream of finished JPEGs, so its demuxer has to be named.
			arguments.Add("-f");
			arguments.Add("mpjpeg");
		}

		arguments.Add("-i");
		arguments.Add(BuildInputUrl(camera));
		arguments.Add("-an");
		arguments.Add("-r");
		arguments.Add(camera.FramesPerSecond.ToString(System.Globalization.CultureInfo.InvariantCulture));
		arguments.Add("-vf");
		arguments.Add(ScaleFilter(camera.MaxWidth, camera.Aspect));

		// ffmpeg 9 refuses to encode limited-range YUV to MJPEG ("Non full-range YUV is
		// non-standard") and then writes no frames at all, which shows up as an offline camera.
		// Asking for full-range JPEG pixels converts the range in swscale instead.
		arguments.Add("-pix_fmt");
		arguments.Add("yuvj420p");

		arguments.Add("-f");
		arguments.Add("mjpeg");
		arguments.Add("-q:v");
		arguments.Add("5");
		arguments.Add("pipe:1");

		return arguments;
	}

	/// <summary>
	/// A JPEG carries no pixel aspect ratio, so an anamorphic camera would arrive squeezed: Dahua and
	/// Amcrest sub streams report a 4:3 frame with a 4:3 pixel aspect for a 16:9 picture, and VLC or a
	/// phone app unsqueeze it while a browser player cannot. Scaling to the width and letting the height
	/// come from the stream's own display aspect gives square pixels of the shape the camera means. A
	/// camera that describes no shape, or describes it wrongly, is corrected by a forced
	/// <see cref="CameraAspect"/> instead of by the stream.
	/// </summary>
	internal static string ScaleFilter(int maxWidth, CameraAspect aspect)
	{
		var width = maxWidth > 0
			? maxWidth.ToString(System.Globalization.CultureInfo.InvariantCulture)
			: "iw";

		var height = aspect switch
		{
			CameraAspect.SixteenNine => "trunc(ow*9/16/2)*2",
			CameraAspect.FourThree => "trunc(ow*3/4/2)*2",
			CameraAspect.OneOne => "trunc(ow/2)*2",
			_ => "trunc(ow/dar/2)*2"
		};

		return $"scale=w={width}:h={height},setsar=1";
	}

	internal static string BuildInputUrl(CameraDefinition camera)
	{
		if (string.IsNullOrEmpty(camera.Username))
		{
			return camera.Url.ToString();
		}

		var builder = new UriBuilder(camera.Url)
		{
			UserName = camera.Username,
			Password = camera.Password ?? string.Empty
		};

		return builder.Uri.ToString();
	}

	private Process Start(string executable, CancellationToken cancellationToken)
	{
		var startInfo = new ProcessStartInfo(executable)
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};

		foreach (var argument in BuildArguments(camera))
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

	private static void Kill(Process process)
	{
		try
		{
			if (!process.HasExited)
			{
				process.Kill(entireProcessTree: true);
			}
		}
		catch (InvalidOperationException)
		{
		}
	}

	public ValueTask DisposeAsync()
	{
		return ValueTask.CompletedTask;
	}

	/// <summary>Keeps the end of ffmpeg's error output so a failure has a reason to log.</summary>
	private sealed class StderrTail
	{
		private const int MaxLines = 20;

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
			while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
			{
				lock (_gate)
				{
					_lines.Enqueue(line);
					while (_lines.Count > MaxLines)
					{
						_lines.Dequeue();
					}
				}
			}
		}
	}
}
