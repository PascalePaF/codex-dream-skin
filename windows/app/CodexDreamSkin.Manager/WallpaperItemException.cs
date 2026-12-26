namespace CodexDreamSkin.Manager;

// Tag only failures proved to belong to the submitted media. A generic
// host, window, storage or command failure must not consume the playlist.
internal sealed class WallpaperItemException(string message, Exception? cause = null)
  : InvalidOperationException(message, cause)
{
  internal static T Read<T>(Func<T> read)
  {
    try { return read(); }
    catch (Exception error) when (WallpaperStill.Unavailable(error) || error is ArgumentException)
    {
      throw new WallpaperItemException("无法读取这张壁纸，请检查文件是否完整。", error);
    }
  }

  internal static async Task<WallpaperItem> ResolveAsync(Task<WallpaperItem> source)
  {
    try { return await source; }
    // The resolver can also write cache files. Don't swallow disk full,
    // ACL, application configuration or other general storage failures.
    catch (Exception error) when (error is InvalidDataException or FileNotFoundException or
      DirectoryNotFoundException or FormatException or NotSupportedException or System.Text.Json.JsonException)
    {
      throw new WallpaperItemException("壁纸素材缺失或校验未通过，请重新检查源文件。", error);
    }
  }

  internal static async Task CheckCommandAsync(ProcessResult result, string action, string path, CancellationToken token)
  {
    if (result.ExitCode == 0) return;
    // The theme store and input validation share an exit code. Diagnose only
    // a rejected file, never match strings in localized command output.
    await Task.Run(() => Read(() =>
    {
      token.ThrowIfCancellationRequested();
      SettingsStore.EnsureNoReparsePoints(path);
      if (WallpaperCatalog.GetKind(path) == WallpaperKind.Image)
      {
        // Match the Windows active theme store limit, not the rendered PNG limit.
        if (new FileInfo(path).Length > 16L * 1024 * 1024)
          throw new WallpaperItemException("图片超过本地主题的 16 MiB 限制。");
        _ = WallpaperImageSource.Read(path, new Size(32, 32));
      }
      else
      {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[12];
        var mp4 = Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
        if (input.Length > WallpaperOriginalVideoStore.MaximumBytes || input.Length < (mp4 ? 12 : 4))
          throw new WallpaperItemException("视频长度无效或超出本地主题限制。");
        input.ReadExactly(header[..(mp4 ? 12 : 4)]);
        if (mp4 ? !header[4..8].SequenceEqual("ftyp"u8) :
            !header[..4].SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }))
          throw new WallpaperItemException("视频格式和文件内容不一致。");
      }
      return true;
    }), token);
    token.ThrowIfCancellationRequested();
    result.ThrowIfFailed(action);
  }
}
