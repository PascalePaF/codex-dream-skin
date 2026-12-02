namespace CodexDreamSkin.Manager;

internal sealed record WallpaperAutoRenderOptions(
  bool Enabled = true,
  bool GenerateVideo = true,
  int VideoSeconds = 10,
  long CacheLimitBytes = 10L * 1024 * 1024 * 1024)
{
  public void Validate()
  {
    if (VideoSeconds is not (5 or 10 or 15 or 30)) throw new ArgumentOutOfRangeException(nameof(VideoSeconds));
    if (CacheLimitBytes <= 0 || CacheLimitBytes > 1024L * 1024 * 1024 * 1024)
      throw new ArgumentOutOfRangeException(nameof(CacheLimitBytes));
  }
}

internal enum WallpaperAutoRenderPhase
{
  Disabled, Paused, Pausing, Scanning, WaitingStable, Generating,
  WaitingRetry, CacheFull, Idle, Failed, Stopping, Stopped,
}

internal sealed record WallpaperAutoRenderRequest(
  WallpaperEngineItem Item, string SourceFingerprint, bool GenerateVideo, int VideoSeconds);
internal sealed record WallpaperAutoRenderArtifact(string Path, long Length, string Sha256);
internal sealed record WallpaperAutoRenderResult(IReadOnlyList<WallpaperAutoRenderArtifact> Artifacts);
internal sealed record WallpaperAutoRenderProgress(double Percent, string Stage);

internal sealed record WallpaperAutoRenderSnapshot(
  WallpaperAutoRenderPhase Phase,
  int CompletedCount,
  int QueuedCount,
  int WaitingCount,
  string? CurrentName,
  double Progress,
  string Stage,
  string? LatestFailure,
  long CacheBytes,
  bool Enabled,
  bool IsPaused,
  DateTimeOffset? NextAttemptUtc);

// Injected clock keeps scheduling tests deterministic; no test sleeps or real
// Wallpaper Engine process are needed to exercise stability and backoff.
internal interface IWallpaperAutoRenderClock
{
  DateTimeOffset UtcNow { get; }
  Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}
