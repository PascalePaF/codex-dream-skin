using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace CodexDreamSkin.Manager;

internal static class WallpaperHealthBackup
{
  internal sealed record Result(int Saved, int Failed);

  internal static Result Write(string cache, string directory, WallpaperHealthReport report, WallpaperHealthExport mode,
    WallpaperHealthRow? selection, IProgress<WallpaperHealthProgress> progress, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    using var output = new WallpaperHealthStorage.Destination(directory, cache);
    if (mode == WallpaperHealthExport.Report)
    {
      output.Write($"壁纸库检查-{DateTime.Now:yyyyMMdd-HHmmss}", ".txt", stream =>
      {
        using var writer = new StreamWriter(stream, new UTF8Encoding(true), 8192, leaveOpen: true);
        foreach (var line in report.AnonymousLines()) { token.ThrowIfCancellationRequested(); writer.WriteLine(line); }
      }, token);
      return new(1, 0);
    }
    var files = report.Rows.Where(row => mode switch
    {
      WallpaperHealthExport.Selected => ReferenceEquals(row, selection),
      WallpaperHealthExport.Remaining => row.Remaining,
      _ => false,
    }).SelectMany(row => row.Files.Select(file => (row, file))).ToArray();
    if (files.Length == 0) throw new InvalidDataException("没有已验证的成品。");

    var saved = 0;
    var failed = 0;
    var elapsed = Stopwatch.StartNew();
    foreach (var (row, file) in files)
    {
      token.ThrowIfCancellationRequested();
      if (saved + failed == 0 || elapsed.ElapsedMilliseconds >= 100)
      { progress.Report(new(saved + failed, files.Length, "正在备份成品")); elapsed.Restart(); }
      try
      {
        if (!WallpaperHealthCheck.IsOwned(cache, file.Path, file.Sha256, file.Kind)) throw new InvalidDataException();
        using var input = WallpaperHealthStorage.Open(file.Path);
        if (input.Length != file.Length || input.Length is < 12 or > WallpaperVideoEncoder.MaximumBytes ||
            (file.Kind == WallpaperKind.Image && input.Length > RenderedSceneFiles.MaximumBytes))
          throw new InvalidDataException();
        var label = file.Kind == WallpaperKind.Image ? "静态" : "动态";
        output.Write($"{row.Number:D4} - {SafeName(row.Name)} - {label}", Path.GetExtension(file.Path).ToLowerInvariant(),
          destination => CopyAndCheck(input, destination, file.Sha256, token), token);
        saved++;
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or CryptographicException or ArgumentException)
      {
        failed++;
        if (error is IOException io && (io.HResult & 0xffff) is 39 or 112) { failed = files.Length - saved; break; }
      }
    }
    progress.Report(new(saved + failed, files.Length, "备份完成"));
    return new(saved, failed);
  }

  private static string SafeName(string title)
  {
    var invalid = Path.GetInvalidFileNameChars();
    var name = new StringBuilder();
    foreach (var rune in title.EnumerateRunes())
    {
      if (name.Length + rune.Utf16SequenceLength > 72) break;
      if (Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format ||
          (rune.IsBmp && invalid.Contains((char)rune.Value))) name.Append('_');
      else name.Append(rune.ToString());
    }
    var value = name.ToString().Trim().TrimEnd('.');
    return value.Length == 0 ? "壁纸" : value;
  }

  private static void CopyAndCheck(FileStream input, FileStream output, string expected, CancellationToken token)
  {
    var buffer = new byte[65536];
    while (true)
    {
      token.ThrowIfCancellationRequested();
      int read = input.Read(buffer);
      if (read == 0) break;
      output.Write(buffer, 0, read);
    }
    if (input.Length != output.Length) throw new InvalidDataException();
    output.Position = 0;
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    while (true)
    {
      token.ThrowIfCancellationRequested();
      int read = output.Read(buffer);
      if (read == 0) break;
      hash.AppendData(buffer, 0, read);
    }
    if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("成品已变更，未保存。");
  }
}
