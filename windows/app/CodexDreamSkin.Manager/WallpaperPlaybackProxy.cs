using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace CodexDreamSkin.Manager;

internal static class WallpaperPlaybackProxy
{
  internal sealed record Cached(FileStream Lease, Size SourceSize, Size DecodedSize, TimeSpan Duration);
  private const long MaximumCacheBytes = 512L * 1024 * 1024;
  private static readonly SemaphoreSlim Encoder = new(1);
  private static readonly Regex CacheName = new(
    @"^v1-[A-Za-z0-9_-]{43}-[0-9]{1,4}x[0-9]{1,4}-[A-Za-z0-9_-]{43}\.mp4$",
    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
  private static readonly Regex TempName = new(
    @"^pending-[a-f0-9]{32}\.mp4$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
  internal static bool IsComplete(string name) => CacheName.IsMatch(name);
  internal static bool IsTemporary(string name) => TempName.IsMatch(name);
  internal static string OutputDigest(string name) =>
    Convert.ToHexString(Convert.FromBase64String(name[^47..^4].Replace('-', '+').Replace('_', '/') + "="));
  // Keep both complete SHA-256 digests without exhausting the path budget of
  // Windows media decoders on installations nested several directories deep.
  private static string FileKey(string hexDigest) =>
    Convert.ToBase64String(Convert.FromHexString(hexDigest)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

  private static bool OptionalFailure(Exception error) => error is IOException or UnauthorizedAccessException or
    System.ComponentModel.Win32Exception or CryptographicException or InvalidDataException or COMException or
    OverflowException or NotSupportedException;

  private static string Key(Stream source, Size size, CancellationToken token) =>
    string.Create(CultureInfo.InvariantCulture, $"v1-{FileKey(Digest(source, token))}-{size.Width}x{size.Height}-");

  private static FileStream? OpenVerified(string cache, string key, CancellationToken token)
  {
    foreach (var entry in new DirectoryInfo(cache).EnumerateFiles(key + "*.mp4"))
    {
      token.ThrowIfCancellationRequested();
      if (!entry.Name.StartsWith(key, StringComparison.Ordinal) || !CacheName.IsMatch(entry.Name) ||
          entry.Length is <= 0 or > WallpaperVideoEncoder.MaximumBytes) continue;
      SettingsStore.EnsureNoReparsePoints(entry.FullName);
      var file = entry.OpenRead();
      try
      {
        if (OutputDigest(entry.Name) != Digest(file, token)) { file.Dispose(); continue; }
        file.Position = 0;
        try { File.SetLastWriteTimeUtc(entry.FullName, DateTime.UtcNow); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return file;
      }
      catch { file.Dispose(); throw; }
    }
    return null;
  }

  internal static Cached? FindReady(string root, string source, Size viewport, WallpaperPresentation presentation,
    bool lowGpu, CancellationToken token)
  {
    if (viewport.IsEmpty || presentation.Fit is WallpaperFitMode.Center or WallpaperFitMode.Tile ||
        !Path.GetExtension(source).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return null;
    try
    {
      var cache = Path.Combine(root, "playback-proxies");
      SettingsStore.EnsureNoReparsePoints(cache);
      if (!Directory.Exists(cache) || !Directory.EnumerateFiles(cache, "v1-*.mp4").Any()) return null;
      SettingsStore.EnsureNoReparsePoints(source);
      using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
      if (input.Length is < 16 or > 512L * 1024 * 1024 || WallpaperVideoEncoder.GetSilentPlaybackInfo(source) is not { } info) return null;
      var wanted = WallpaperPlaybackSizing.Choose(info.Size, viewport, presentation, lowGpu);
      if (wanted == info.Size) return null;
      var lease = OpenVerified(cache, Key(input, wanted, token), token);
      return lease == null ? null : new Cached(lease, info.Size, wanted, info.Duration);
    }
    catch (Exception error) when (OptionalFailure(error)) { return null; }
  }

  internal static async Task<string?> GetOrCreateAsync(string cacheRoot, string validatedPath,
    Size originalSize, Size proxySize, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    if (!Path.IsPathFullyQualified(cacheRoot) || !Path.IsPathFullyQualified(validatedPath) ||
        validatedPath.StartsWith(@"\\", StringComparison.Ordinal) || cacheRoot.StartsWith(@"\\", StringComparison.Ordinal) ||
        !Path.GetExtension(validatedPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
        originalSize.Width < 1 || originalSize.Height < 1 || proxySize.Width < 2 || proxySize.Height < 2 ||
        proxySize.Width >= originalSize.Width || proxySize.Height >= originalSize.Height ||
        proxySize.Width > 4096 || proxySize.Height > 4096 || (proxySize.Width & 1) != 0 || (proxySize.Height & 1) != 0 ||
        Math.Abs(proxySize.Width * (double)originalSize.Height / (proxySize.Height * (double)originalSize.Width) - 1) > .01)
      return null;

    await Encoder.WaitAsync(token).ConfigureAwait(false);
    try
    {
      return await Task.Run(() => FindOrEncode(cacheRoot, validatedPath, originalSize, proxySize, token), token).ConfigureAwait(false);
    }
    catch (Exception ex) when (OptionalFailure(ex)) { return null; }
    finally { Encoder.Release(); }
  }

  private static string? FindOrEncode(string root, string source, Size original, Size wanted, CancellationToken token)
  {
    var cache = Path.Combine(root, "playback-proxies");
    SettingsStore.EnsureNoReparsePoints(cache);
    SettingsStore.EnsureNoReparsePoints(source);
    Directory.CreateDirectory(cache);
    // Hold the original read-only throughout hashing and conversion. A replaced
    // source therefore cannot publish frames under an earlier content key.
    using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length is < 16 or > 512L * 1024 * 1024) return null;
    Span<byte> header = stackalloc byte[12];
    input.ReadExactly(header);
    if (!header[4..8].SequenceEqual("ftyp"u8)) return null;
    input.Position = 0;
    var key = Key(input, wanted, token);
    using (var cached = OpenVerified(cache, key, token))
      if (cached != null) return cached.Name;
    if (!ReserveSpace(cache, token)) return null;
    var temporary = Path.Combine(cache, $"pending-{Guid.NewGuid():N}.mp4");
    try
    {
      if (!WallpaperVideoEncoder.CreatePlaybackProxy(source, original, wanted, temporary, token)) return null;
      string hash;
      using (var output = File.OpenRead(temporary))
      {
        if (output.Length is <= 0 or > WallpaperVideoEncoder.MaximumBytes) return null;
        hash = Digest(output, token);
      }
      token.ThrowIfCancellationRequested();
      string final = Path.Combine(cache, key + FileKey(hash) + ".mp4");
      SettingsStore.EnsureNoReparsePoints(final);
      // Other manager processes can race on the same source. Only accept their
      // already-published file if its complete contents match.
      try { File.Move(temporary, final); }
      catch (IOException) when (File.Exists(final))
      {
        using var other = File.OpenRead(final);
        if (other.Length > WallpaperVideoEncoder.MaximumBytes || Digest(other, token) != hash) return null;
      }
      return final;
    }
    finally { TryDelete(temporary); }
  }

  private static bool ReserveSpace(string cache, CancellationToken token)
  {
    var entries = new DirectoryInfo(cache).EnumerateFiles("*.mp4")
      .Where(file => (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
        (CacheName.IsMatch(file.Name) || TempName.IsMatch(file.Name)))
      .Take(4097).ToArray();
    if (entries.Length > 4096) return false;
    long total = entries.Sum(entry => entry.Length);
    var now = DateTime.UtcNow;
    foreach (var entry in entries.OrderBy(file => file.LastWriteTimeUtc))
    {
      token.ThrowIfCancellationRequested();
      bool interrupted = TempName.IsMatch(entry.Name) && now - entry.LastWriteTimeUtc > TimeSpan.FromDays(1);
      if (!interrupted && (total <= MaximumCacheBytes - WallpaperVideoEncoder.MaximumBytes ||
          !CacheName.IsMatch(entry.Name) || now - entry.LastWriteTimeUtc < TimeSpan.FromMinutes(10))) continue;
      long size = entry.Length;
      if (WallpaperCacheMaintenance.RemovePlaybackCopy(cache, entry, interrupted, token)) total -= size;
    }
    return total <= MaximumCacheBytes - WallpaperVideoEncoder.MaximumBytes;
  }

  private static bool TryDelete(string path)
  {
    try { SettingsStore.EnsureNoReparsePoints(path); File.Delete(path); return true; }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
  }

  private static string Digest(Stream file, CancellationToken token)
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var buffer = new byte[128 * 1024];
    int read;
    while ((read = file.Read(buffer)) > 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, read); }
    return Convert.ToHexString(hash.GetHashAndReset());
  }
}
