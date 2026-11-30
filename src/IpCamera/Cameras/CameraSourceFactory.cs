using IpCamera.Streaming;

namespace IpCamera.Cameras;

/// <summary>Builds the frame source that fits a camera's configured kind.</summary>
internal sealed class CameraSourceFactory(IHttpClientFactory httpClients, FfmpegLocator ffmpeg)
{
	public const string HttpClientName = "ip-camera";

	public IFrameSource Create(CameraDefinition camera)
	{
		return camera.Kind switch
		{
			// A forced shape has to be re-encoded, so an MJPEG camera that has one goes through
			// ffmpeg exactly like an RTSP camera does.
			CameraSourceKind.Mjpeg when camera.NeedsFfmpeg => new FfmpegFrameSource(ffmpeg, camera),
			CameraSourceKind.Rtsp => new FfmpegFrameSource(ffmpeg, camera),
			CameraSourceKind.Mjpeg => new MjpegFrameSource(httpClients.CreateClient(HttpClientName), camera),
			_ => new SnapshotFrameSource(httpClients.CreateClient(HttpClientName), camera)
		};
	}
}
