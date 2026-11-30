using System.Net;
using IpCamera.Cameras;
using IpCamera.Streaming;
using NUnit.Framework;

namespace IpCamera.Tests;

[TestFixture]
public sealed class FrameSourceTests
{
	private static CameraDefinition Camera(string url = "http://127.0.0.1/snapshot.jpg")
	{
		return new CameraDefinition(
			"camera-1",
			"Test camera",
			CameraSourceKind.Snapshot,
			new Uri(url),
			null,
			null,
			5,
			640,
			"tcp");
	}

	[Test]
	public async Task A_snapshot_source_yields_the_fetched_jpeg()
	{
		var jpeg = JpegTests.Frame();
		using var http = new HttpClient(new StubHandler(jpeg)) { Timeout = Timeout.InfiniteTimeSpan };
		await using var source = new SnapshotFrameSource(http, Camera());
		using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		var frames = new List<byte[]>();

		await foreach (var frame in source.ReadFramesAsync(cancellation.Token))
		{
			frames.Add(frame);
			break;
		}

		Assert.That(frames, Has.Count.EqualTo(1));
		Assert.That(frames[0], Is.EqualTo(jpeg));
	}

	[Test]
	public async Task A_snapshot_that_is_not_a_jpeg_fails()
	{
		using var http = new HttpClient(new StubHandler("not a jpeg"u8.ToArray())) { Timeout = Timeout.InfiniteTimeSpan };
		await using var source = new SnapshotFrameSource(http, Camera());
		using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

		Assert.ThrowsAsync<FrameSourceException>(async () =>
		{
			await foreach (var _ in source.ReadFramesAsync(cancellation.Token))
			{
				break;
			}
		});
	}

	[Test]
	public void The_ffmpeg_arguments_ask_for_mjpeg_on_stdout()
	{
		var arguments = FfmpegFrameSource.BuildArguments(Camera("rtsp://192.168.1.30/live/ch00_0") with
		{
			Kind = CameraSourceKind.Rtsp,
			RtspTransport = "tcp"
		});

		Assert.That(arguments, Does.Contain("-rtsp_transport"));
		Assert.That(arguments, Does.Contain("tcp"));
		Assert.That(arguments, Does.Contain("rtsp://192.168.1.30/live/ch00_0"));
		Assert.That(arguments, Does.Contain("pipe:1"));
	}

	[Test]
	public void The_mjpeg_encoder_is_given_full_range_pixels()
	{
		var arguments = FfmpegFrameSource.BuildArguments(Camera("rtsp://192.168.1.30/live/ch00_0") with
		{
			Kind = CameraSourceKind.Rtsp,
			RtspTransport = "tcp"
		});

		// ffmpeg 9 refuses to encode limited-range YUV to MJPEG and writes no frames at all,
		// which the widget reported as an offline camera.
		Assert.That(arguments, Does.Contain("-pix_fmt"));
		Assert.That(arguments, Does.Contain("yuvj420p"));
	}

	[Test]
	public void The_ffmpeg_arguments_keep_the_shape_the_camera_means()
	{
		// An anamorphic frame has to be scaled to its display aspect, or the MJPEG output is squeezed.
		Assert.Multiple(() =>
		{
			Assert.That(
				FfmpegFrameSource.ScaleFilter(640, CameraAspect.Auto),
				Is.EqualTo("scale=w=640:h=trunc(ow/dar/2)*2,setsar=1"));
			Assert.That(
				FfmpegFrameSource.ScaleFilter(0, CameraAspect.Auto),
				Is.EqualTo("scale=w=iw:h=trunc(ow/dar/2)*2,setsar=1"));
		});
	}

	[Test]
	public void A_forced_shape_replaces_the_streams_own_ratio()
	{
		// A camera that sends no pixel aspect, or a wrong one, is corrected by the shape the user picked.
		Assert.That(FfmpegFrameSource.ScaleFilter(1280, CameraAspect.SixteenNine), Does.Contain("h=trunc(ow*9/16/2)*2"));
		Assert.That(FfmpegFrameSource.ScaleFilter(1280, CameraAspect.FourThree), Does.Contain("h=trunc(ow*3/4/2)*2"));
		Assert.That(FfmpegFrameSource.ScaleFilter(1280, CameraAspect.OneOne), Does.Contain("h=trunc(ow/2)*2"));
		Assert.That(FfmpegFrameSource.ScaleFilter(1280, CameraAspect.Auto), Does.Contain("h=trunc(ow/dar/2)*2"));
	}

	[Test]
	public void An_mjpeg_camera_with_a_forced_shape_is_read_as_mpjpeg()
	{
		var arguments = FfmpegFrameSource.BuildArguments(Camera("http://192.168.1.30/video.mjpg") with
		{
			Kind = CameraSourceKind.Mjpeg,
			Aspect = CameraAspect.SixteenNine,
			MaxWidth = 1280
		});

		Assert.That(arguments, Does.Contain("mpjpeg"));
		Assert.That(arguments, Does.Not.Contain("-rtsp_transport"));
		Assert.That(arguments, Does.Contain(FfmpegFrameSource.ScaleFilter(1280, CameraAspect.SixteenNine)));
	}

	[Test]
	public void An_mjpeg_camera_without_a_forced_shape_does_not_need_ffmpeg()
	{
		var mjpeg = Camera("http://192.168.1.30/video.mjpg") with { Kind = CameraSourceKind.Mjpeg };
		Assert.That(mjpeg.NeedsFfmpeg, Is.False);
		Assert.That((mjpeg with { Aspect = CameraAspect.FourThree }).NeedsFfmpeg, Is.True);
	}

	[Test]
	public void Credentials_are_carried_in_the_rtsp_url_for_ffmpeg()
	{
		var arguments = FfmpegFrameSource.BuildArguments(Camera("rtsp://192.168.1.30/live") with
		{
			Kind = CameraSourceKind.Rtsp,
			Username = "admin",
			Password = "secret"
		});

		var inputIndex = arguments.ToList().IndexOf("-i");
		Assert.That(arguments[inputIndex + 1], Does.Contain("admin"));
		Assert.That(arguments[inputIndex + 1], Does.Contain("192.168.1.30"));
	}

	private sealed class StubHandler(byte[] body) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request,
			CancellationToken cancellationToken)
		{
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new ByteArrayContent(body)
			});
		}
	}
}
