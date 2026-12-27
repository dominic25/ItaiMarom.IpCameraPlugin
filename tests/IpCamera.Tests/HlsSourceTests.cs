using System.Diagnostics;
using System.Net;
using IpCamera.Cameras;
using IpCamera.Streaming;
using IpCamera.VideoStreams;
using MacroDeck.Plugin.Testing.Fakes;
using MacroDeck.Sdk.VideoStreams;
using NUnit.Framework;
using Serilog;

namespace IpCamera.Tests;

[TestFixture]
public sealed class HlsSourceTests
{
	private static readonly ILogger _logger = new LoggerConfiguration().CreateLogger();

	[OneTimeTearDown]
	public void DisposeLogger()
	{
		(_logger as IDisposable)?.Dispose();
	}

	private static CameraDefinition Camera()
	{
		return new CameraDefinition(
			"camera-1",
			"Front door",
			CameraSourceKind.Rtsp,
			new Uri("rtsp://192.168.1.30/live"),
			null,
			null,
			5,
			640,
			"tcp");
	}

	[Test]
	public void The_hls_arguments_remux_into_fmp4_without_re_encoding()
	{
		var arguments = FfmpegHlsSource.BuildArguments(Camera());

		Assert.Multiple(() =>
		{
			Assert.That(arguments, Does.Contain("-rtsp_transport"));
			Assert.That(arguments, Does.Contain("tcp"));
			Assert.That(arguments, Does.Contain("-i"));
			Assert.That(arguments, Does.Contain("rtsp://192.168.1.30/live"));
			Assert.That(arguments, Does.Contain("-an"));
			Assert.That(arguments, Does.Contain("-c:v"));
			Assert.That(arguments, Does.Not.Contain("libx264"));
			Assert.That(arguments, Does.Not.Contain("-vf"));
			Assert.That(arguments[arguments.ToList().IndexOf("-c:v") + 1], Is.EqualTo("copy"));
			Assert.That(arguments, Does.Contain("-hls_segment_type"));
			Assert.That(arguments[arguments.ToList().IndexOf("-hls_segment_type") + 1], Is.EqualTo("fmp4"));
			Assert.That(arguments, Does.Contain(HlsFiles.InitName));
			Assert.That(arguments, Does.Contain("seg_%05d.m4s"));
			Assert.That(arguments, Does.Contain(HlsFiles.PlaylistName));
			Assert.That(arguments, Does.Contain("-tag:v"));
			Assert.That(arguments[arguments.ToList().IndexOf("-tag:v") + 1], Is.EqualTo("hvc1"));
			var flags = arguments[arguments.ToList().IndexOf("-hls_flags") + 1];
			Assert.That(flags, Does.Contain("delete_segments"));
			Assert.That(flags, Does.Contain("independent_segments"));
			Assert.That(flags, Does.Contain("omit_endlist"));
			Assert.That(flags, Does.Contain("temp_file"));
		});
	}

	[Test]
	public void The_hls_arguments_use_the_configured_transport_and_credentials()
	{
		var camera = Camera() with
		{
			Url = new Uri("rtsp://192.168.1.30/live"),
			Username = "admin",
			Password = "secret",
			RtspTransport = "udp"
		};

		var arguments = FfmpegHlsSource.BuildArguments(camera);
		var input = arguments[arguments.ToList().IndexOf("-i") + 1];

		Assert.Multiple(() =>
		{
			Assert.That(arguments[arguments.ToList().IndexOf("-rtsp_transport") + 1], Is.EqualTo("udp"));
			Assert.That(input, Does.Contain("admin"));
			Assert.That(input, Does.Contain("secret"));
			Assert.That(input, Does.Contain("192.168.1.30"));
		});
	}

	[Test]
	public void A_camera_password_is_redacted_from_hls_errors()
	{
		var camera = Camera() with { Password = "secret" };

		Assert.That(
			FfmpegFrameSource.Redact(camera, "rtsp://admin:secret@192.168.1.30/live failed"),
			Does.Not.Contain("secret"));
	}

	[Test]
	public void Only_the_expected_hls_file_names_are_allowed()
	{
		Assert.Multiple(() =>
		{
			Assert.That(HlsFiles.IsAllowedName(HlsFiles.PlaylistName), Is.True);
			Assert.That(HlsFiles.IsAllowedName(HlsFiles.InitName), Is.True);
			Assert.That(HlsFiles.IsAllowedName("seg_00000.m4s"), Is.True);
			Assert.That(HlsFiles.IsAllowedName("seg_1.m4s"), Is.True);
			Assert.That(HlsFiles.IsAllowedName("seg_.m4s"), Is.False);
			Assert.That(HlsFiles.IsAllowedName("seg_abc.m4s"), Is.False);
			Assert.That(HlsFiles.IsAllowedName("seg_00000.ts"), Is.False);
			Assert.That(HlsFiles.IsAllowedName("../cookie"), Is.False);
			Assert.That(HlsFiles.IsAllowedName("index.m3u8.bak"), Is.False);
			Assert.That(HlsFiles.ContentType(HlsFiles.PlaylistName), Is.EqualTo("application/vnd.apple.mpegurl"));
			Assert.That(HlsFiles.ContentType(HlsFiles.InitName), Is.EqualTo("video/mp4"));
			Assert.That(HlsFiles.ContentType("seg_00000.m4s"), Is.EqualTo("video/iso.segment"));
		});
	}

	[Test]
	public async Task Hls_without_ffmpeg_fails_to_start_and_leaves_no_directory()
	{
		var root = Path.Combine(Path.GetTempPath(), "ipcam-hls-missing-" + Guid.NewGuid().ToString("N"));
		var hls = new FfmpegHlsSource(
			new FfmpegLocator(null),
			Camera(),
			_logger,
			root,
			TimeSpan.FromMilliseconds(50));
		try
		{
			var started = await hls.AddViewerAsync("session-1", TimeSpan.FromSeconds(5), CancellationToken.None);

			Assert.Multiple(() =>
			{
				Assert.That(started, Is.False);
				Assert.That(hls.State, Is.EqualTo(VideoStreamState.Disconnected));
				Assert.That(Directory.Exists(hls.DirectoryPath), Is.False);
			});
		}
		finally
		{
			await hls.DisposeAsync();
		}
	}

	[Test]
	public async Task A_camera_reports_hls_live_and_its_directory_while_hls_runs()
	{
		var hls = new FakeHlsSource { DirectoryPath = "hls-dir" };
		await using var stream = new CameraStream(
			Camera(),
			_ => throw new NotSupportedException(),
			_logger,
			hls);

		var added = await stream.AddHlsViewerAsync("session-1", TimeSpan.FromSeconds(1), CancellationToken.None);

		Assert.Multiple(() =>
		{
			Assert.That(added, Is.True);
			Assert.That(stream.State, Is.EqualTo(VideoStreamState.Connected));
			Assert.That(stream.IsHlsLive, Is.True);
			Assert.That(stream.HlsDirectory, Is.EqualTo("hls-dir"));
			Assert.That(stream.HasFailed, Is.False);
			Assert.That(hls.Viewers, Does.Contain("session-1"));
		});

		stream.RemoveHlsViewer("session-1");
		hls.State = VideoStreamState.Disconnected;
		hls.HasFailed = true;
		hls.RaiseStateChanged();

		Assert.Multiple(() =>
		{
			Assert.That(hls.Viewers, Is.Empty);
			Assert.That(stream.State, Is.EqualTo(VideoStreamState.Disconnected));
			Assert.That(stream.HasFailed, Is.True);
			Assert.That(stream.HlsHasFailed, Is.True);
			Assert.That(stream.IsHlsLive, Is.False);
			Assert.That(stream.HlsDirectory, Is.Null);
		});

		await stream.RestartAsync();
		Assert.That(hls.Restarts, Is.EqualTo(1));
	}

	private sealed class FakeHlsSource : IHlsSource
	{
		public VideoStreamState State { get; set; } = VideoStreamState.Disconnected;

		public bool HasFailed { get; set; }

		public string DirectoryPath { get; set; } = string.Empty;

		public List<string> Viewers { get; } = [];

		public int Restarts { get; private set; }

		public event EventHandler? StateChanged;

		public Task<bool> AddViewerAsync(string sessionId, TimeSpan timeout, CancellationToken cancellationToken)
		{
			Viewers.Add(sessionId);
			State = VideoStreamState.Connected;
			HasFailed = false;
			RaiseStateChanged();
			return Task.FromResult(true);
		}

		public void RemoveViewer(string sessionId)
		{
			Viewers.Remove(sessionId);
		}

		public Task RestartAsync()
		{
			Restarts++;
			return Task.CompletedTask;
		}

		public void RaiseStateChanged()
		{
			StateChanged?.Invoke(this, EventArgs.Empty);
		}

		public ValueTask DisposeAsync()
		{
			return ValueTask.CompletedTask;
		}
	}
}

/// <summary>
/// Runs the real ffmpeg HLS muxer on a generated fixture and fetches the result through the loopback
/// server. Skipped where ffmpeg is missing, like the aspect fixture tests.
/// </summary>
[TestFixture]
public sealed class HlsFixtureTests
{
	private static readonly ILogger _logger = new LoggerConfiguration().CreateLogger();

	private string _ffmpeg = null!;
	private string _root = null!;

	[OneTimeSetUp]
	public void FindFfmpeg()
	{
		_ffmpeg = new FfmpegLocator().Path ?? string.Empty;
		if (_ffmpeg.Length == 0)
		{
			Assert.Ignore("ffmpeg is not installed.");
		}

		_root = Path.Combine(Path.GetTempPath(), "ipcam-hls-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_root);
	}

	[OneTimeTearDown]
	public void RemoveFixtures()
	{
		if (_root is not null && Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		(_logger as IDisposable)?.Dispose();
	}

	[Test]
	public async Task Ffmpeg_remuxes_a_camera_into_served_hls_and_cleans_up_when_idle()
	{
		var fixture = Path.Combine(_root, "source.mp4");
		Run(
			_ffmpeg,
			[
				"-y", "-hide_banner", "-loglevel", "error",
				"-f", "lavfi", "-i", "testsrc2=size=320x180:rate=15",
				"-t", "5",
				"-c:v", "libx264", "-preset", "ultrafast", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0",
				"-pix_fmt", "yuv420p", fixture
			],
			60);

		var camera = new CameraDefinition(
			"hls-camera",
			"HLS test",
			CameraSourceKind.Rtsp,
			new Uri("rtsp://127.0.0.1/live"),
			null,
			null,
			5,
			640,
			"tcp");

		var production = FfmpegHlsSource.BuildArguments(camera).ToList();
		var inputIndex = production.IndexOf("-i");
		var arguments = new List<string>
		{
			"-hide_banner", "-nostdin", "-loglevel", "error",
			"-re", "-stream_loop", "-1", "-i", fixture
		};
		arguments.AddRange(production.Skip(inputIndex + 2));

		var hls = new FfmpegHlsSource(
			new FfmpegLocator(_ffmpeg),
			camera,
			_logger,
			Path.Combine(_root, "hls"),
			TimeSpan.FromMilliseconds(200),
			_ => arguments);
		await using var registry = new CameraRegistry(_ => new CameraStream(
			camera,
			_ => throw new NotSupportedException(),
			_logger,
			hls));
		await registry.SetCamerasAsync([camera], CancellationToken.None);
		var stream = (CameraStream)registry.Find(camera.Id)!;
		await using var server = new MjpegServer(id => registry.Find(id), _logger);
		await server.StartAsync(CancellationToken.None);
		await using var provider = new CameraStreamProvider(
			registry,
			server,
			server,
			new FakeVideoStreamProviderContext(),
			_logger);

		var description = await provider.OpenAsync(
			new VideoStreamOpenRequest("session-1", camera.Id, ["hls", "mjpeg"]),
			CancellationToken.None);

		Assert.That(description.Transport, Is.EqualTo("hls"));
		Assert.That(stream.IsHlsLive, Is.True);
		Assert.That(
			(await provider.GetStreamsAsync(CancellationToken.None)).Single().State,
			Is.EqualTo(VideoStreamState.Connected));

		using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
		using var playlistResponse = await http.GetAsync(description.Url);
		var playlist = await playlistResponse.Content.ReadAsStringAsync();
		Assert.That(playlistResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
		Assert.That(playlist, Does.StartWith("#EXTM3U"));
		Assert.That(playlist, Does.Contain("#EXT-X-MAP:URI=\"" + HlsFiles.InitName + "\""));

		var segmentName = playlist
			.Split('\n')
			.Select(line => line.Trim())
			.First(line => HlsFiles.IsSegmentName(line));
		using var segmentResponse = await http.GetAsync(
			$"http://127.0.0.1:{server.Port}/hls/{camera.Id}/{segmentName}");
		var segment = await segmentResponse.Content.ReadAsByteArrayAsync();
		Assert.That(segmentResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
		Assert.That(segment, Is.Not.Empty);

		await provider.CloseAsync("session-1", VideoStreamSessionReason.ConsumerClosed, CancellationToken.None);
		var deadline = DateTime.UtcNow.AddSeconds(5);
		while (DateTime.UtcNow < deadline && (Directory.Exists(hls.DirectoryPath) || stream.IsHlsLive))
		{
			await Task.Delay(50);
		}

		Assert.Multiple(() =>
		{
			Assert.That(Directory.Exists(hls.DirectoryPath), Is.False);
			Assert.That(stream.IsHlsLive, Is.False);
		});
	}

	private static void Run(string executable, IReadOnlyList<string> arguments, int timeoutSeconds)
	{
		using var process = new Process
		{
			StartInfo = new ProcessStartInfo(executable)
			{
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true
			}
		};

		foreach (var argument in arguments)
		{
			process.StartInfo.ArgumentList.Add(argument);
		}

		process.Start();
		var error = process.StandardError.ReadToEnd();
		process.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds));
		Assert.That(process.ExitCode, Is.Zero, error);
	}
}
