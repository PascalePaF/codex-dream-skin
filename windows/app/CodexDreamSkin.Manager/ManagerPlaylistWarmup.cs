namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private sealed record PlaylistWarmup(string Key, WallpaperItem Item, long Revision, long CommittedAt)
  {
    internal WallpaperAdaptiveStatus? Started { get; set; }
  }

  internal IWallpaperPerformanceProbe PlaylistPerformanceProbe { get; init; } = new WindowsWallpaperPerformanceProbe();
  internal Task<bool>? PlaylistWarmupWork { get; private set; }

  private void PlanPlaylistWarmup(PlaybackSession session, IReadOnlyList<string> keys, Func<string, WallpaperItem?> find)
  {
    // Keep one item from the scan that just committed. Never read the
    // editable group, enumerate the library again or advance a shuffle bag.
    if (session.Retry != null || session.Order.PeekNext(keys) is not { } next ||
        StringComparer.OrdinalIgnoreCase.Equals(next, session.CurrentKey) ||
        find(next) is not { } item ||
        item.Kind != WallpaperKind.Video && item.WallpaperEngineReference?.RenderedVideoPath == null) return;
    session.Warmup = new(next, item, _playlistSettingsVersion, session.Stamp);
  }

  private void CancelPlaylistWarmup(PlaybackSession? session)
  {
    if (session?.Warmup is not { } plan) return;
    session.Warmup = null;
    if (plan.Started != null && PlaylistWarmupWork is { IsCompleted: false }) _service.CancelPlaylistWarmup();
  }

  // Drive admission and cancellation from the ordinary one-second playlist
  // tick. Never await encoding on the switch path or retry within an interval.
  private void TickPlaylistWarmup(PlaybackSession session, long now)
  {
    if (session.Warmup is not { } plan) return;
    try
    {
      var left = session.Remaining;
      if (plan.Revision != _playlistSettingsVersion || left <= TimeSpan.FromSeconds(5) ||
          plan.Started != null && PlaylistWarmupWork is { IsCompleted: true })
      {
        CancelPlaylistWarmup(session);
        return;
      }
      // Even a seven-day interval gets only the final 75 seconds. Reserve
      // the first six for the live decoder and the last five for the switch.
      if (left > TimeSpan.FromSeconds(75) || PlaylistClock.GetElapsedTime(plan.CommittedAt, now) < TimeSpan.FromSeconds(6) ||
          plan.Started == null && left < TimeSpan.FromSeconds(12)) return;

      var phase = (_autoRenderMonitor?.Snapshot ?? _autoRenderSnapshot).Phase;
      // A read-only catalog scan recurs every 30 seconds. Let it finish
      // before starting, but do not starve longer conversions already running.
      if (phase == WallpaperAutoRenderPhase.Scanning && plan.Started == null) return;
      if (!CanManageCache || _resumingUpdate || UpdateIsBusy || _generationPaused ||
          phase is not (WallpaperAutoRenderPhase.Disabled or WallpaperAutoRenderPhase.Idle or WallpaperAutoRenderPhase.Scanning or
            WallpaperAutoRenderPhase.WaitingRetry or WallpaperAutoRenderPhase.WaitingStable or WallpaperAutoRenderPhase.WaitingConditions) ||
          _service.PlaybackStatus is not { Viewport.IsEmpty: false } playback ||
          playback.Video != null && (!playback.IsPlaying || playback.Video.IsPreparing) ||
          plan.Started is { } prior && (prior.Viewport != playback.Viewport || prior.Reduced != playback.Reduced ||
            prior.Adaptive != playback.Adaptive))
      {
        if (plan.Started != null) CancelPlaylistWarmup(session);
        return;
      }
      var options = AutoRenderOptions() with { OnlyOnAcPower = true, PauseWhenFullscreen = true };
      if (WallpaperPerformancePolicy.Evaluate(options, PlaylistPerformanceProbe.Capture()) != null)
      {
        CancelPlaylistWarmup(session);
        return;
      }
      if (plan.Started != null || PlaylistWarmupWork is { IsCompleted: false }) return;
      var presentation = PlaylistPresentation(session, plan.Item, plan.Key, false, out _);
      plan.Started = playback;
      PlaylistWarmupWork = _service.TryWarmPlaylistAsync(plan.Item, presentation, playback, options.CacheLimitBytes,
        left - TimeSpan.FromSeconds(5), session.Lifetime.Token);
    }
    catch (Exception) { CancelPlaylistWarmup(session); }
  }
}
