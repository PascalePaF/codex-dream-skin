namespace CodexDreamSkin.Manager;

// Measurement is read-only and deliberately covers more than the cleanup
// allow-list. Count logical bytes even for a busy movie or an unknown file.
internal static class WallpaperCacheUsage
{
  internal static IEnumerable<FileInfo> Files(string root, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    SettingsStore.EnsureNoReparsePoints(root);
    if (!Directory.Exists(root)) return [];
    return WallpaperAutoRenderMonitor.TreeFiles(root, 100000, token, useDirectoryMetadata: true);
  }

  internal static long Measure(string root, CancellationToken token)
  {
    long bytes = 0;
    foreach (var file in Files(root, token)) bytes = checked(bytes + file.Length);
    return bytes;
  }
}

// One cycle can start at most one job. Keep its budget local so testing
// smaller candidates never consumes a reservation or changes the queue.
internal sealed class WallpaperCacheBudget(long limit, long used, Func<long> freeSpace)
{
  private const long MiB = 1024L * 1024;
  private long? _free;
  internal int DeferredForCache { get; private set; }
  internal int DeferredForDisk { get; private set; }

  internal bool CanStart(WallpaperKind kind, bool generateVideo)
  {
    var reservation = (kind == WallpaperKind.Video ? 128 : generateVideo ? 192 : 64) * MiB;
    if (used > limit - reservation) { DeferredForCache++; return false; }
    if ((_free ??= freeSpace()) < reservation + 32 * MiB) { DeferredForDisk++; return false; }
    return true;
  }
}
