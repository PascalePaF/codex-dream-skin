namespace CodexDreamSkin.Manager;

// One in-memory sample. No paths, identifiers, timestamps, settings or media.
// A switch completes when Apply returns, not on a preferences file write.
internal sealed record PlaylistSwitchTiming(TimeSpan? Restore, TimeSpan Budget, TimeSpan Suspended,
  TimeSpan DispatchDelay, TimeSpan Retry, TimeSpan Check, TimeSpan Apply)
{
  internal TimeSpan Switch => Retry + Check + Apply;

  internal string Summary()
  {
    static string Seconds(TimeSpan time) => $"{time.TotalSeconds:0.###} 秒";
    var restore = Restore is { } duration ? $"升级恢复 {Seconds(duration)}，" : "";
    var retry = Retry > TimeSpan.Zero ? $"，此前尝试和等待 {Seconds(Retry)}" : "";
    return $"上次轮播 · {restore}计时 {Seconds(Budget)}，暂停或等待 {Seconds(Suspended)}，" +
      $"到期后 {Seconds(DispatchDelay)} 触发。切换用时 {Seconds(Switch)}（检查 {Seconds(Check)}，应用 {Seconds(Apply)}{retry}）。";
  }
}

internal sealed partial class ManagerViewModel
{
  internal PlaylistSwitchTiming? LastPlaylistTiming { get; private set; }
  public string PlaylistTimingSummary => LastPlaylistTiming?.Summary() ?? "首次自动切换完成后显示轮播计时和切换用时。";
  internal event Action? PlaylistPollChanged;

  // Keep the normal one-second pause and warm-up checks. A fractional
  // remainder (especially after an upgrade) gets a shorter final wait.
  internal TimeSpan PlaylistPollInterval
  {
    get
    {
      if (_requestedPlayback is null && !IsApplying && !_playlistSwitching &&
          _playback is { WasSuspended: false, CoverKey: null, Retry: null, FailedKeys.Count: 0, DeadlineObserved: false } active &&
          active.Remaining <= TimeSpan.FromSeconds(1))
      {
        var left = active.Remaining - PlaylistClock.GetElapsedTime(active.Stamp);
        return TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(left.TotalMilliseconds), 16, 1000));
      }
      return TimeSpan.FromSeconds(1);
    }
  }

  // A pause and a resume can both happen between two dispatcher ticks. The
  // previous state owns the time up to each explicit transition. For a hold
  // only discovered on the next poll, keep the conservative full-tick pause.
  internal void ObserveManualPlaylistPause()
  {
    if (_disposed || IsApplying || _playlistSwitching || _requestedPlayback is not null ||
        _playback is not { } active || active.CoverKey is not null) return;
    var now = PlaylistClock.GetTimestamp();
    var held = active.WasSuspended;
    if (!held) active.Remaining -= PlaylistClock.GetElapsedTime(active.Stamp, now);
    active.Stamp = now;
    active.WasSuspended = PlaylistHoldReason(active) is not null;
    if (active.WasSuspended) CancelPlaylistWarmup(active);
    if (held != active.WasSuspended && active.Remaining <= TimeSpan.FromSeconds(1)) PlaylistPollChanged?.Invoke();
  }

  private sealed partial class PlaybackSession
  {
    private long _intervalStarted;
    private TimeSpan _budget;
    private TimeSpan? _restore;
    private (long At, TimeSpan Delay)? _deadline;
    internal bool DeadlineObserved => _deadline is not null;

    internal void BeginInterval(string key, long now, TimeSpan? remaining = null, TimeSpan? restore = null)
    {
      Stamp = _intervalStarted = now;
      Remaining = _budget = remaining ?? DurationFor(key);
      WasSuspended = false;
      _restore = restore;
      _deadline = null;
    }

    // Only normal expiry is a timer observation. A decoder fault can force
    // Remaining to zero early. Retries must not move the first observed tick.
    internal void ObserveDeadline(long now)
    {
      if (CurrentKey is not null && Remaining <= TimeSpan.Zero && FailedKeys.Count == 0 &&
          CoverKey is null && Retry is null && RecoveryGeneration is null)
        _deadline ??= (now, -Remaining);
    }

    internal PlaylistSwitchTiming? CompletedSwitch(TimeProvider clock, long attempt, long apply, long complete)
    {
      if (_deadline is not { } due) return null;
      var held = clock.GetElapsedTime(_intervalStarted, due.At) - _budget - due.Delay;
      return new(_restore, _budget, held > TimeSpan.Zero ? held : TimeSpan.Zero, due.Delay,
        clock.GetElapsedTime(due.At, attempt), clock.GetElapsedTime(attempt, apply), clock.GetElapsedTime(apply, complete));
    }
  }
}
