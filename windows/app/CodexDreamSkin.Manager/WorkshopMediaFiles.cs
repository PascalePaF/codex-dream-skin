using System.Security.Cryptography;

namespace CodexDreamSkin.Manager;

internal static class WorkshopMediaFiles
{
  internal static bool IsMovie(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".webm";

  internal static WallpaperItem AsLibraryItem(WallpaperEngineItem item)
  {
    var reference = new WallpaperEngineReference { WorkshopId = item.WorkshopId, WorkshopRoot = item.WorkshopRoot,
      RelativePath = item.RelativePath, Name = item.Name, ProjectType = item.ProjectType };
    return new(item.MediaPath, item.Name, Path.GetExtension(item.MediaPath).ToUpperInvariant(), item.Kind, item.Length,
      File.GetLastWriteTime(item.MediaPath), WallpaperSource.WallpaperEngine, reference) { ProjectType = item.ProjectType };
  }

  internal static bool HasVideo(WallpaperEngineReference? reference)
  {
    if (reference?.RenderedVideoPath is not { Length: > 0 and <= 4096 } path ||
        reference.RenderedVideoSha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) ||
        !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || !IsMovie(path) ||
        Path.GetFileName(Path.GetDirectoryName(path)) is not ("scene-renders" or "source-videos") ||
        !Path.GetFileNameWithoutExtension(path).Equals(hash, StringComparison.OrdinalIgnoreCase)) return false;
    try
    {
      SettingsStore.EnsureNoReparsePoints(path);
      return new FileInfo(path) is { Exists: true, Length: >= 12 and <= WallpaperVideoEncoder.MaximumBytes };
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
  }

  internal static void CheckLocation(string cacheRoot, WallpaperKind kind, WallpaperAutoRenderArtifact artifact)
  {
    var extension = Path.GetExtension(artifact.Path).ToLowerInvariant();
    if (artifact.Sha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) ||
        artifact.Length is < 12 or > WallpaperVideoEncoder.MaximumBytes ||
        (kind == WallpaperKind.Scene ? extension != ".mp4" : extension is not (".mp4" or ".webm")) ||
        !Path.GetFullPath(artifact.Path).Equals(Path.Combine(cacheRoot, kind == WallpaperKind.Scene ? "scene-renders" : "source-videos",
          hash + extension), StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("动态壁纸的缓存位置或校验记录无效。");
    SettingsStore.EnsureNoReparsePoints(artifact.Path);
  }

  internal static string ReadVideo(string cacheRoot, WallpaperKind kind, WallpaperEngineReference reference, CancellationToken token)
  {
    var file = new FileInfo(reference.RenderedVideoPath!);
    var artifact = new WallpaperAutoRenderArtifact(file.FullName, file.Length, reference.RenderedVideoSha256!);
    CheckLocation(cacheRoot, kind, artifact);
    using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length != artifact.Length) throw new InvalidDataException("读取动态壁纸时文件大小发生变化。");
    VerifyDigest(input, artifact.Sha256, token);
    return file.FullName;
  }

  internal static void VerifyDigest(Stream input, string expected, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var buffer = new byte[65536];
    int count;
    while ((count = input.Read(buffer)) > 0) { token.ThrowIfCancellationRequested(); digest.AppendData(buffer, 0, count); }
    if (!Convert.ToHexString(digest.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("本地动态壁纸内容与下载记录不一致。");
  }
}
