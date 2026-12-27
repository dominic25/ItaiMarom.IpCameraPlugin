using System.Net;
using System.Text;
using System.Threading.Channels;
using IpCamera.Cameras;
using IpCamera.Streaming;
using MacroDeck.Sdk.VideoStreams;
using NUnit.Framework;
using Serilog;

namespace IpCamera.Tests;

[TestFixture]
public sealed class MjpegServerTests
{
	private static readonly ILogger _logger = new LoggerConfiguration().CreateLogger();

	[OneTimeTearDown]
	public void DisposeLogger()
	{
		(_logger as IDisposable)?.Dispose();
	}

	[Test]
	public async Task A_client_receives_the_current_frame_as_a_multipart_part()
	{
		var jpeg = JpegTests.Frame();
		var stream = new TestFrameStream { CurrentFrame = jpeg };
		await using var server = new MjpegServer(id => id == "camera-1" ? stream : null, _logger);
		await server.StartAsync(CancellationToken.None);
		using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

		using var response = await http.GetAsync(
			server.UrlFor("camera-1"),
			HttpCompletionOption.ResponseHeadersRead);

		Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
		Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("multipart/x-mixed-replace"));

		var body = await ReadUntilAsync(response, jpeg);
		Assert.That(Contains(body, jpeg), Is.True);
	}

	[Test]
	public async Task A_frame_published_after_the_client_connected_reaches_it()
	{
		var stream = new TestFrameStream();
		await using var server = new MjpegServer(id => id == "camera-1" ? stream : null, _logger);
		await server.StartAsync(CancellationToken.None);
		using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

		using var response = await http.GetAsync(
			server.UrlFor("camera-1"),
			HttpCompletionOption.ResponseHeadersRead);
		var jpeg = JpegTests.Frame(320, 240);
		var pending = ReadUntilAsync(response, jpeg);

		stream.Publish(jpeg);

		var body = await pending;
		Assert.That(Contains(body, jpeg), Is.True);
	}

	[Test]
	public async Task A_head_request_answers_with_the_stream_headers()
	{
		var stream = new TestFrameStream { CurrentFrame = JpegTests.Frame() };
		await using var server = new MjpegServer(id => id == "camera-1" ? stream : null, _logger);
		await server.StartAsync(CancellationToken.None);
		using var http = new HttpClient();
		using var request = new HttpRequestMessage(HttpMethod.Head, server.UrlFor("camera-1"));

		using var response = await http.SendAsync(request);

		Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
		Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("multipart/x-mixed-replace"));
	}

	[Test]
	public async Task An_unknown_camera_is_a_404()
	{
		await using var server = new MjpegServer(_ => null, _logger);
		await server.StartAsync(CancellationToken.None);
		using var http = new HttpClient();

		using var response = await http.GetAsync(server.UrlFor("missing"));

		Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
	}

	[Test]
	public async Task The_health_endpoint_answers()
	{
		await using var server = new MjpegServer(_ => null, _logger);
		await server.StartAsync(CancellationToken.None);
		using var http = new HttpClient();

		var body = await http.GetStringAsync($"http://127.0.0.1:{server.Port}/health");

		Assert.That(body, Is.EqualTo("ok"));
	}

	[Test]
	public async Task A_live_hls_camera_serves_its_playlist_init_and_segment()
	{
		var directory = Path.Combine(Path.GetTempPath(), "ipcam-hls-server-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			const string playlist = "#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\nseg_00000.m4s\n";
			await File.WriteAllTextAsync(Path.Combine(directory, HlsFiles.PlaylistName), playlist);
			await File.WriteAllBytesAsync(Path.Combine(directory, HlsFiles.InitName), [1, 2, 3, 4]);
			await File.WriteAllBytesAsync(Path.Combine(directory, "seg_00000.m4s"), [5, 6, 7, 8, 9]);

			var stream = new TestFrameStream { HlsDirectory = directory };
			await using var server = new MjpegServer(id => id == "camera-1" ? stream : null, _logger);
			await server.StartAsync(CancellationToken.None);
			using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

			using var playlistResponse = await http.GetAsync(server.HlsUrlFor("camera-1"));
			var playlistBody = await playlistResponse.Content.ReadAsStringAsync();
			using var initResponse = await http.GetAsync(
				$"http://127.0.0.1:{server.Port}/hls/camera-1/{HlsFiles.InitName}");
			using var segmentResponse = await http.GetAsync(
				$"http://127.0.0.1:{server.Port}/hls/camera-1/seg_00000.m4s");
			var segmentBody = await segmentResponse.Content.ReadAsByteArrayAsync();

			Assert.Multiple(() =>
			{
				Assert.That(playlistResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
				Assert.That(playlistResponse.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/vnd.apple.mpegurl"));
				Assert.That(playlistBody, Is.EqualTo(playlist));
				Assert.That(initResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
				Assert.That(initResponse.Content.Headers.ContentType?.MediaType, Is.EqualTo("video/mp4"));
				Assert.That(segmentResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
				Assert.That(segmentResponse.Content.Headers.ContentType?.MediaType, Is.EqualTo("video/iso.segment"));
				Assert.That(segmentBody, Is.EqualTo(new byte[] { 5, 6, 7, 8, 9 }));
			});
		}
		finally
		{
			if (Directory.Exists(directory))
			{
				Directory.Delete(directory, recursive: true);
			}
		}
	}

	[Test]
	public async Task An_hls_head_request_answers_with_headers_only()
	{
		var directory = Path.Combine(Path.GetTempPath(), "ipcam-hls-head-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			await File.WriteAllTextAsync(
				Path.Combine(directory, HlsFiles.PlaylistName),
				"#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\nseg_00000.m4s\n");
			var stream = new TestFrameStream { HlsDirectory = directory };
			await using var server = new MjpegServer(id => id == "camera-1" ? stream : null, _logger);
			await server.StartAsync(CancellationToken.None);
			using var http = new HttpClient();
			using var request = new HttpRequestMessage(HttpMethod.Head, server.HlsUrlFor("camera-1"));

			using var response = await http.SendAsync(request);

			Assert.Multiple(() =>
			{
				Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
				Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/vnd.apple.mpegurl"));
				Assert.That(response.Content.Headers.ContentLength, Is.GreaterThan(0));
			});
		}
		finally
		{
			if (Directory.Exists(directory))
			{
				Directory.Delete(directory, recursive: true);
			}
		}
	}

	[TestCase("missing.m3u8")]
	[TestCase("other.txt")]
	[TestCase("..%2F..%2Fsecret.m4s")]
	[TestCase("seg_abc.m4s")]
	public async Task An_hls_path_outside_the_allowed_files_is_a_404(string fileName)
	{
		var stream = new TestFrameStream { HlsDirectory = Path.GetTempPath() };
		await using var server = new MjpegServer(id => id == "camera-1" ? stream : null, _logger);
		await server.StartAsync(CancellationToken.None);
		using var http = new HttpClient();

		using var response = await http.GetAsync($"http://127.0.0.1:{server.Port}/hls/camera-1/{fileName}");

		Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
	}

	[Test]
	public async Task An_hls_request_for_a_camera_without_a_live_producer_is_a_404()
	{
		await using var server = new MjpegServer(_ => null, _logger);
		await server.StartAsync(CancellationToken.None);
		using var http = new HttpClient();

		using var response = await http.GetAsync(server.HlsUrlFor("missing"));

		Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
	}

	private static async Task<byte[]> ReadUntilAsync(HttpResponseMessage response, byte[] needle)
	{
		await using var stream = await response.Content.ReadAsStreamAsync();
		var collected = new MemoryStream();
		var buffer = new byte[8192];

		using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		try
		{
			while (collected.Length < 64 * 1024)
			{
				var read = await stream.ReadAsync(buffer, cancellation.Token);
				if (read == 0)
				{
					break;
				}

				collected.Write(buffer, 0, read);
				if (collected.GetBuffer().AsSpan(0, (int)collected.Length).IndexOf(needle) >= 0)
				{
					break;
				}
			}
		}
		catch (OperationCanceledException)
		{
		}

		return collected.ToArray();
	}

	private static bool Contains(byte[] haystack, byte[] needle)
	{
		return haystack.AsSpan().IndexOf(needle) >= 0;
	}

	private sealed class TestFrameStream : IFrameStream
	{
		private readonly object _gate = new();
		private readonly List<Channel<byte[]>> _subscribers = [];

		public VideoStreamState State => VideoStreamState.Connected;

		public CameraDefinition Definition { get; } = new(
		"camera-1",
		"Test camera",
		CameraSourceKind.Snapshot,
		new Uri("http://127.0.0.1/snapshot.jpg"),
		null,
		null,
		5,
		640,
		"tcp");

	public bool HasFailed => false;

	public DateTimeOffset? LastFrameAt => null;

	public int? Width => 640;

		public int? Height => 360;

		public bool IsHlsLive => HlsDirectory is not null;

		public bool HlsHasFailed => false;

		public string? HlsDirectory { get; init; }

		public byte[]? CurrentFrame { get; set; }

		public event EventHandler? StateChanged
		{
			add { }
			remove { }
		}

		public FrameSubscription Subscribe()
		{
			var channel = Channel.CreateBounded<byte[]>(4);
			lock (_gate)
			{
				if (CurrentFrame is { } frame)
				{
					channel.Writer.TryWrite(frame);
				}

				_subscribers.Add(channel);
			}

			return new FrameSubscription(channel.Reader, () =>
			{
				lock (_gate)
				{
					_subscribers.Remove(channel);
				}
			});
		}

		public Task RestartAsync()
		{
			return Task.CompletedTask;
		}

		public bool PrimeResult { get; set; } = true;

		public Task<bool> PrimeAsync(TimeSpan timeout, CancellationToken cancellationToken)
		{
			return Task.FromResult(PrimeResult);
		}

		public Task<bool> AddHlsViewerAsync(string sessionId, TimeSpan timeout, CancellationToken cancellationToken)
		{
			return Task.FromResult(false);
		}

		public void RemoveHlsViewer(string sessionId)
		{
		}

		public ValueTask DisposeAsync()
		{
			return ValueTask.CompletedTask;
		}

		public void Publish(byte[] frame)
		{
			CurrentFrame = frame;
			lock (_gate)
			{
				foreach (var subscriber in _subscribers)
				{
					subscriber.Writer.TryWrite(frame);
				}
			}
		}
	}
}
