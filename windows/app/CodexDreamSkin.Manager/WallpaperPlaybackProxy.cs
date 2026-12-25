using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace CodexDreamSkin.Manager;

// Only fixed, path-free messages from this exception may be used as UI hints.
internal sealed class PlaybackLimitException(string message) : IOException(message);

internal static class WallpaperPlaybackProxy
{
  internal sealed record Cached(FileStream Lease, Size SourceSize, Size DecodedSize, PlaybackTimeline Timing, bool SourceHasAudio);
  internal sealed record Preparation(FileStream? Lease, string Reason, bool SourceHasAudio = false, PlaybackTimeline Timing = default);
  private const long MaximumSourceBytes = 512L * 1024 * 1024;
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

  private static Cached? OpenVerified(string cache, string key, WallpaperVideoEncoder.PlaybackInfo original,
    Size wanted, CancellationToken token)
  {
    foreach (var entry in new DirectoryInfo(cache).EnumerateFiles(key + "*.mp4"))
    {
      token.ThrowIfCancellationRequested();
      if (!entry.Name.StartsWith(key, StringComparison.Ordinal) || !CacheName.IsMatch(entry.Name)) continue;
      FileStream? file = null;
      try
      {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
            entry.Length is <= 0 or > WallpaperVideoEncoder.MaximumBytes) continue;
        SettingsStore.EnsureNoReparsePoints(entry.FullName);
        file = entry.OpenRead();
        if (file.Length is <= 0 or > WallpaperVideoEncoder.MaximumBytes ||
            OutputDigest(entry.Name) != Digest(file, token) ||
            WallpaperVideoEncoder.GetPlaybackInfo(file.Name) is not { } copy || !original.MatchesSilentCopy(copy, wanted))
          continue;
        token.ThrowIfCancellationRequested();
        file.Position = 0;
        try { File.SetLastWriteTimeUtc(entry.FullName, DateTime.UtcNow); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        var result = new Cached(file, original.Size, wanted, new(original.Duration, copy.Duration), original.HasAudio);
        file = null; // Only a verified candidate transfers its read lease.
        return result;
      }
      // A concurrent cleanup, exclusive reader or invalid bitstream affects
      // this candidate only. Never modify it or mask cancellation.
      catch (Exception error) when (OptionalFailure(error)) { token.ThrowIfCancellationRequested(); }
      finally { file?.Dispose(); }
    }
    return null;
  }

  internal static Cached? FindReady(string root, string source, Size viewport, WallpaperPresentation presentation,
    bool lowGpu, CancellationToken token) =>
    FindReady(root, source, viewport, presentation, lowGpu, false, token, out _);

  internal static Cached? FindReady(string root, string source, Size viewport, WallpaperPresentation presentation,
    bool lowGpu, bool adaptive, CancellationToken token, out bool highMemory)
  {
    highMemory = false;
    if (!Path.GetExtension(source).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return null;
    try
    {
      var cache = Path.Combine(root, "playback-proxies");
      SettingsStore.EnsureNoReparsePoints(cache);
      bool hasCache = Directory.Exists(cache) && Directory.EnumerateFiles(cache, "v1-*.mp4").Any();
      SettingsStore.EnsureNoReparsePoints(source);
      using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
      if (input.Length is < 16 or > MaximumSourceBytes || WallpaperVideoEncoder.GetPlaybackInfo(source) is not { } info)
        return null;
      highMemory = info.HighMemoryDecode;
      lowGpu = WallpaperPlaybackSizing.UseReducedSize(lowGpu, adaptive, highMemory);
      if (!hasCache || viewport.IsEmpty || presentation.Fit is WallpaperFitMode.Center or WallpaperFitMode.Tile ||
          info.HasAudio && !WallpaperPlaybackSizing.AllowMutedAudio(presentation, lowGpu)) return null;
      var wanted = WallpaperPlaybackSizing.Choose(info.Size, viewport, presentation, lowGpu);
      if (wanted == info.Size) return null;
      return OpenVerified(cache, Key(input, wanted, token), info, wanted, token);
    }
    catch (Exception error) when (OptionalFailure(error)) { return null; }
  }

  internal static async Task<string?> GetOrCreateAsync(string cacheRoot, string validatedPath,
    Size originalSize, Size proxySize, CancellationToken token)
  {
    var result = await PrepareAsync(cacheRoot, validatedPath, originalSize, proxySize, false, token).ConfigureAwait(false);
    using var lease = result.Lease;
    return lease?.Name;
  }

  internal static async Task<Preparation> PrepareAsync(string cacheRoot, string validatedPath,
    Size originalSize, Size proxySize, bool allowMutedAudio, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    if (!Path.IsPathFullyQualified(cacheRoot) || !Path.IsPathFullyQualified(validatedPath) ||
        validatedPath.StartsWith(@"\\", StringComparison.Ordinal) || cacheRoot.StartsWith(@"\\", StringComparison.Ordinal) ||
        !Path.GetExtension(validatedPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
        originalSize.Width < 1 || originalSize.Height < 1 || proxySize.Width < 2 || proxySize.Height < 2 ||
        proxySize.Width >= originalSize.Width || proxySize.Height >= originalSize.Height ||
        proxySize.Width > 4096 || proxySize.Height > 4096 || (proxySize.Width & 1) != 0 || (proxySize.Height & 1) != 0 ||
        Math.Abs(proxySize.Width * (double)originalSize.Height / (proxySize.Height * (double)originalSize.Width) - 1) > .01)
      return new(null, "文件格式或画面尺寸不适合生成播放副本");

    await Encoder.WaitAsync(token).ConfigureAwait(false);
    try
    {
      return await Task.Run(() => FindOrEncode(cacheRoot, validatedPath, originalSize, proxySize, allowMutedAudio, token), token).ConfigureAwait(false);
    }
    catch (PlaybackLimitException error) { return new(null, error.Message); }
    catch (InvalidDataException) { return new(null, "格式或时间轴不兼容，保留原片"); }
    catch (COMException) { return new(null, "当前解码器无法生成播放副本"); }
    catch (Exception ex) when (OptionalFailure(ex)) { return new(null, "无法使用播放缓存，保留原片"); }
    finally { Encoder.Release(); }
  }

  private static Preparation FindOrEncode(string root, string source, Size original, Size wanted, bool allowMutedAudio, CancellationToken token)
  {
    var cache = Path.Combine(root, "playback-proxies");
    SettingsStore.EnsureNoReparsePoints(cache);
    SettingsStore.EnsureNoReparsePoints(source);
    Directory.CreateDirectory(cache);
    // Hold the original read-only throughout hashing and conversion. A replaced
    // source therefore cannot publish frames under an earlier content key.
    using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length > MaximumSourceBytes) return new(null, "原片超过 512 MiB，保留原片");
    if (input.Length < 16) return new(null, "视频文件不完整");
    Span<byte> header = stackalloc byte[12];
    input.ReadExactly(header);
    if (!header[4..8].SequenceEqual("ftyp"u8) || WallpaperVideoEncoder.GetPlaybackInfo(source) is not { } info ||
        info.Size != original) return new(null, "视频编码、画面或轨道不兼容，保留原片");
    // Check eligibility even on a cache hit. A previous mute selection must
    // never make a silent rendition eligible for an audible playback request.
    if (info.HasAudio && !allowMutedAudio) return new(null, "已保留原片音轨", true);
    input.Position = 0;
    var key = Key(input, wanted, token);
    if (OpenVerified(cache, key, info, wanted, token) is { } cached) return new(cached.Lease, "", info.HasAudio, cached.Timing);
    if (!ReserveSpace(cache, token)) return new(null, "播放缓存可用空间不足，保留原片");
    var temporary = Path.Combine(cache, $"pending-{Guid.NewGuid():N}.mp4");
    try
    {
      if (!WallpaperVideoEncoder.CreatePlaybackProxy(source, original, wanted, temporary, allowMutedAudio, token, out var duration))
        return new(null, "播放副本的画面或时间轴校验未通过");
      string hash;
      using (var output = File.OpenRead(temporary))
      {
        if (output.Length <= 0) return new(null, "播放副本没有有效画面");
        if (output.Length > WallpaperVideoEncoder.MaximumBytes) return new(null, "播放副本超过 128 MiB，保留原片");
        hash = Digest(output, token);
      }
      token.ThrowIfCancellationRequested();
      string final = Path.Combine(cache, key + FileKey(hash) + ".mp4");
      SettingsStore.EnsureNoReparsePoints(final);
      // Other managers or cache maintenance can race the handover. Pin the
      // verified result until the player has finished with it.
      try { File.Move(temporary, final); }
      catch (IOException) when (File.Exists(final)) { }
      SettingsStore.EnsureNoReparsePoints(final);
      var lease = File.OpenRead(final);
      try
      {
        if (lease.Length > WallpaperVideoEncoder.MaximumBytes || Digest(lease, token) != hash)
        { lease.Dispose(); return new(null, "播放缓存校验未通过，保留原片"); }
        lease.Position = 0;
        return new(lease, "", info.HasAudio, new(info.Duration, duration));
      }
      catch { lease.Dispose(); throw; }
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
    // The source and rendition are each verified on every warm open. Do not
    // allocate a fresh large object for each pass over a 4K movie.
    var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
    try
    {
      while (true)
      {
        token.ThrowIfCancellationRequested();
        int read = file.Read(buffer, 0, buffer.Length);
        if (read == 0) return Convert.ToHexString(hash.GetHashAndReset());
        hash.AppendData(buffer, 0, read);
      }
    }
    finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
  }
}
