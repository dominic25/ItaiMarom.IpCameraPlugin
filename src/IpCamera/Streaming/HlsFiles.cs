namespace IpCamera.Streaming;

/// <summary>
/// Names and content types of the files the HLS pipeline writes with ffmpeg and the loopback server serves.
/// The playlist names its init and media segments relative to itself, so only these names are accepted.
/// </summary>
internal static class HlsFiles
{
	public const string PlaylistName = "index.m3u8";
	public const string InitName = "init.mp4";

	public static bool IsAllowedName(string name)
	{
		return name is PlaylistName or InitName || IsSegmentName(name);
	}

	public static bool IsSegmentName(string name)
	{
		if (!name.StartsWith("seg_", StringComparison.Ordinal) ||
			!name.EndsWith(".m4s", StringComparison.Ordinal) ||
			name.Length <= "seg_.m4s".Length)
		{
			return false;
		}

		var digits = name.AsSpan("seg_".Length, name.Length - "seg_".Length - ".m4s".Length);
		foreach (var character in digits)
		{
			if (character is < '0' or > '9')
			{
				return false;
			}
		}

		return true;
	}

	public static string ContentType(string name)
	{
		return name switch
		{
			PlaylistName => "application/vnd.apple.mpegurl",
			InitName => "video/mp4",
			_ => "video/iso.segment"
		};
	}

	/// <summary>
	/// Reads a file ffmpeg may be replacing at the same time. Sharing delete and write keeps the rename
	/// and the read from failing each other; a missing or busy file simply answers null.
	/// </summary>
	public static async Task<byte[]?> TryReadAllBytesAsync(string path, CancellationToken cancellationToken)
	{
		try
		{
			await using var file = new FileStream(
				path,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 64 * 1024,
				FileOptions.Asynchronous | FileOptions.SequentialScan);
			using var buffer = new MemoryStream();
			await file.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
			return buffer.ToArray();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}
}
