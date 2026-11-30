using IpCamera.Cameras;
using System.Diagnostics;
using IpCamera.Streaming;
using NUnit.Framework;

namespace IpCamera.Tests;

/// <summary>
/// Ingests a camera stream of every shape an IP camera really sends and checks the frame that leaves the
/// pipeline. A camera that squeezes a 16:9 picture into a 4:3 frame, which every Dahua and Amcrest sub
/// stream does, has to come out square pixel and unsqueezed; a camera that honestly sends 4:3 has to stay
/// that way. Each fixture is built the way a camera builds it: the picture at its display shape, squeezed
/// into the stored frame, tagged with the sample aspect ratio that tells a player how to unsqueeze it.
/// The fixture needs ffmpeg, so the run is skipped where it is missing.
/// </summary>
[TestFixture]
public sealed class AspectFixtureTests
{
	private const int Width = 640;

	private static readonly (string Name, int StoredWidth, int StoredHeight, string? Sar, double DisplayAspect)[] _cases =
	[
		("control 1080p", 1920, 1080, null, 16.0 / 9.0),
		("amcrest sub", 640, 480, "1.333333", 16.0 / 9.0),
		("dahua ntsc d1", 704, 480, "1.185185", 1.7384259),
		("dahua pal d1", 704, 576, "1.454545", 16.0 / 9.0),
		("true 4:3", 640, 480, null, 4.0 / 3.0),
		("xiaomi 720p", 1280, 720, null, 16.0 / 9.0)
	];

	private string _root = null!;
	private string _ffmpeg = null!;

	[OneTimeSetUp]
	public void FindFfmpeg()
	{
		_ffmpeg = new FfmpegLocator().Path ?? string.Empty;
		if (_ffmpeg.Length == 0)
		{
			Assert.Ignore("ffmpeg is not installed.");
		}

		_root = Path.Combine(Path.GetTempPath(), "ipcam-aspect-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_root);
	}

	[OneTimeTearDown]
	public void RemoveFixtures()
	{
		if (_root is not null && Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	[TestCase("control 1080p")]
	[TestCase("amcrest sub")]
	[TestCase("dahua ntsc d1")]
	[TestCase("dahua pal d1")]
	[TestCase("true 4:3")]
	[TestCase("xiaomi 720p")]
	public void The_delivered_frame_keeps_the_picture_square(string name)
	{
		var frame = ReadFirstFrame(BuildFixture(name), FfmpegFrameSource.ScaleFilter(Width, CameraAspect.Auto));

		Assert.Multiple(() =>
		{
			Assert.That(frame.Width, Is.EqualTo(Width), "the configured width is honoured");
			Assert.That(
				frame.Aspect,
				Is.EqualTo(DisplayAspect(name)).Within(0.02),
				$"{name}: the delivered shape follows the picture, not the frame it was squeezed into");
		});
	}

	[Test]
	public void The_previous_filter_fails_this_check()
	{
		// The filter this replaces, kept as the regression proof: same source, same width, distortion.
		var frame = ReadFirstFrame(BuildFixture("amcrest sub"), "scale=640:-2");

		Assert.Multiple(() =>
		{
			Assert.That(frame.Height, Is.EqualTo(480), "the squeezed frame keeps its coded height");
			Assert.That(frame.Aspect, Is.EqualTo(4.0 / 3.0).Within(0.02), "and the picture stays squeezed");
		});
	}

	private static double DisplayAspect(string name)
	{
		return _cases.Single(candidate => candidate.Name == name).DisplayAspect;
	}

	private Frame ReadFirstFrame(string fixture, string filter)
	{
		var output = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".jpg");
		Run(
			_ffmpeg,
			[
				"-hide_banner", "-nostdin", "-loglevel", "error",
				"-i", fixture,
				"-frames:v", "1",
				"-vf", filter,
				"-f", "image2", output
			],
			30);

		var jpeg = File.ReadAllBytes(output);
		Assert.That(JpegInfo.IsJpeg(jpeg), Is.True, "ffmpeg wrote a frame");
		Assert.That(JpegInfo.TryReadSize(jpeg, out var width, out var height), Is.True);

		return new Frame(width, height);
	}

	/// <summary>
	/// Builds what a camera sends: the picture at its display shape, squeezed into the stored frame, with
	/// the sample aspect ratio that tells a player how to unsqueeze it.
	/// </summary>
	private string BuildFixture(string name)
	{
		var (_, storedWidth, storedHeight, sar, displayAspect) = _cases.Single(candidate => candidate.Name == name);
		var pictureHeight = Math.Max(2, (int)Math.Round(storedWidth / displayAspect / 2) * 2);
		var square = Math.Min(120, pictureHeight / 2);
		var path = Path.Combine(_root, name.Replace(' ', '-') + ".mp4");

		var filter =
			$"drawbox=x=(iw-{square})/2:y=(ih-{square})/2:w={square}:h={square}:color=white:t=fill," +
			$"scale={storedWidth}:{storedHeight}" +
			(sar is null ? string.Empty : $",setsar={sar}");

		Run(
			_ffmpeg,
			[
				"-y", "-hide_banner", "-loglevel", "error",
				"-f", "lavfi",
				"-i", $"color=c=0x202020:s={storedWidth}x{pictureHeight}:d=2:r=25",
				"-vf", filter,
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
				path
			],
			60);

		return path;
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

	private readonly record struct Frame(int Width, int Height)
	{
		public double Aspect => (double)Width / Height;
	}
}
