using System.Security.Cryptography;

namespace CodexDreamSkin.Manager;

// Existing workshop videos already contain the finished animation. Preserve
// their bytes; never turn a small preview into a claimed 4K source.
internal static class WallpaperOriginalVideoStore
{
  internal const long MaximumBytes = 128L * 1024 * 1024;

  internal static async Task<WallpaperAutoRenderArtifact> PreserveAsync(WallpaperEngineItem item,
    string directory, CancellationToken token)
  {
    var source = Path.GetFullPath(item.MediaPath);
    var project = Path.GetFullPath(item.ProjectDirectory).TrimEnd(Path.DirectorySeparatorChar);
    var root = Path.GetFullPath(item.WorkshopRoot).TrimEnd(Path.DirectorySeparatorChar);
    var extension = Path.GetExtension(source).ToLowerInvariant();
    if (item.Kind != WallpaperKind.Video || extension is not (".mp4" or ".webm") ||
        !Path.IsPathFullyQualified(item.MediaPath) || !Path.IsPathFullyQualified(directory) ||
        !root.EndsWith(Path.Combine("steamapps", "workshop", "content", "431960"), StringComparison.OrdinalIgnoreCase) ||
        !System.Text.RegularExpressions.Regex.IsMatch(item.WorkshopId, "^[0-9]{1,20}$") ||
        !project.Equals(Path.Combine(root, item.WorkshopId), StringComparison.OrdinalIgnoreCase) ||
        !source.StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("视频必须来自已确认的 Wallpaper Engine 本地项目。");
    directory = Path.GetFullPath(directory);
    if (directory.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("生成目录不能写入 Wallpaper Engine 源项目。");
    SettingsStore.EnsureNoReparsePoints(source); SettingsStore.EnsureNoReparsePoints(directory);
    Directory.CreateDirectory(directory); SettingsStore.EnsureNoReparsePoints(directory);
    await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
      128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    if (input.Length is < 12 or > MaximumBytes || input.Length != item.Length)
      throw new InvalidDataException("视频尚未下载完成或超过当前 128 MiB 媒体上限，原文件保持不变。");
    var header = new byte[12]; await input.ReadExactlyAsync(header, token);
    if (extension == ".mp4" ? !header.AsSpan(4, 4).SequenceEqual("ftyp"u8) :
      !header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }))
      throw new InvalidDataException("本地视频内容与文件类型不符。");
    input.Position = 0;
    var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token)).ToLowerInvariant();
    var path = Path.Combine(directory, hash + extension);
    SettingsStore.EnsureNoReparsePoints(path);
    if (File.Exists(path))
    {
      await VerifyAsync(path, input.Length, hash, token);
      return new WallpaperAutoRenderArtifact(path, input.Length, hash);
    }
    var temporary = Path.Combine(directory, ".source-video-" + Guid.NewGuid().ToString("N") + ".tmp");
    try
    {
      input.Position = 0;
      await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
      {
        await input.CopyToAsync(output, token); await output.FlushAsync(token); output.Flush(true);
      }
      await VerifyAsync(temporary, input.Length, hash, token);
      token.ThrowIfCancellationRequested();
      SettingsStore.EnsureNoReparsePoints(path); SettingsStore.EnsureNoReparsePoints(temporary);
      try { File.Move(temporary, path, overwrite: false); }
      catch (IOException) when (File.Exists(path)) { await VerifyAsync(path, input.Length, hash, token); }
      return new WallpaperAutoRenderArtifact(path, input.Length, hash);
    }
    finally
    {
      SettingsStore.EnsureNoReparsePoints(temporary);
      if (File.Exists(temporary)) File.Delete(temporary);
    }
  }

  private static async Task VerifyAsync(string path, long length, string sha256, CancellationToken token)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
      128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    if (stream.Length != length || !Convert.ToHexString(await SHA256.HashDataAsync(stream, token))
      .Equals(sha256, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("本地保存的视频校验失败，未覆盖已有文件。");
  }
}
