using System.Diagnostics;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// Only a pinned and verified proxy carries both times. WPF can report only
// whole seconds, so 29.99998 s and 30.038 s can appear a full second apart.
// Check each decoder against its own file without relaxing the tolerance.
internal readonly record struct PlaybackTimeline(TimeSpan Source, TimeSpan Copy)
{
  private static bool Matches(TimeSpan reported, TimeSpan verified) =>
    reported > TimeSpan.Zero && ((reported - verified).Duration() <= TimeSpan.FromMilliseconds(100) ||
    (reported.Ticks % TimeSpan.TicksPerSecond == 0 &&
     reported.Ticks == verified.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond));

  internal bool MatchesCopy(TimeSpan reported) => Copy > TimeSpan.Zero && Matches(reported, Copy);

  internal bool CanSwitch(TimeSpan reported, PlaybackTimeline active, TimeSpan playing, out TimeSpan loop)
  {
    loop = Source != default ? Source : active.Source;
    if (loop == default) return (reported - playing).Duration() <= TimeSpan.FromMilliseconds(100);
    if (active.Source != default && active.Source != loop) return false;
    var incoming = Copy != default ? Copy : loop;
    var outgoing = active.Copy != default ? active.Copy : loop;
    loop = incoming < outgoing ? incoming : outgoing;
    return Matches(reported, incoming) && Matches(playing, outgoing);
  }
}

internal sealed partial class WallpaperPreviewSurface
{

  // Compare elapsed time, not just timestamp deltas. At 3x, for example,
  // a gap of 150 ms is 50 ms on screen. Never skip over 10% of a short loop.
  private static TimeSpan LoopTolerance(TimeSpan duration, double rate, int milliseconds) =>
    TimeSpan.FromMilliseconds(Math.Min(duration.TotalMilliseconds / 10, milliseconds * Math.Max(1, rate)));

  // Seeking or repeatedly changing speed can cost more than a lap on a
  // short accelerated clip. Start both decoders on the same real loop
  // event. Keep the old picture until the muted replacement is advancing.
  private static async Task<bool> TryMeetOnLoopAsync(Media.MediaPlayer next, Func<Media.MediaPlayer> active,
    TimeSpan duration, Func<Exception?> failure, CancellationToken token)
  {
    var current = active();
    var rate = current.SpeedRatio;
    if (rate <= 1.1 || duration.TotalSeconds / rate > 3) return false;
    if (next.SpeedRatio != rate) next.SpeedRatio = rate;
    if (next.Position > TimeSpan.Zero) next.Stop();
    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void OnLoop(object? sender, EventArgs args)
    {
      if (token.IsCancellationRequested || start.Task.IsCompleted) return;
      try { next.Play(); start.TrySetResult(); }
      catch (Exception error) { start.TrySetException(error); }
    }
    current.MediaEnded += OnLoop;
    try
    {
      var timeout = TimeSpan.FromMilliseconds(2000 + duration.TotalMilliseconds / rate);
      try { await start.Task.WaitAsync(timeout, token); }
      catch (TimeoutException) { return false; }
    }
    finally { current.MediaEnded -= OnLoop; }

    // WPF can briefly report zero or a timestamp past the clip length while
    // restarting. Require successive valid samples on the new decoder.
    var timer = Stopwatch.StartNew();
    var previous = next.Position;
    var moving = 0;
    while (timer.Elapsed.TotalSeconds < 3)
    {
      await Task.Delay(28, token);
      if (failure() is { } error) throw error;
      if (!ReferenceEquals(active(), current) || current.SpeedRatio != rate) return false;
      var now = next.Position;
      var step = (now - previous).TotalMilliseconds;
      previous = now;
      if (step < 0) moving = 0;
      if (now > duration * .85 || step is not (> 1 and < 400)) continue;
      if (++moving >= 3 && timer.ElapsedMilliseconds >= 125) return true;
    }
    return false;
  }

  // Keep the visible player and the candidate at their requested speed.
  // Near the loop boundary some decoders never report MediaEnded after a
  // seek. Join on the next lap instead. All waits are cancellable.
  private static async Task SynchronizeAsync(Media.MediaPlayer next, Func<Media.MediaPlayer> active,
    Func<Exception?> failure, TimeSpan verified, bool recovering, CancellationToken token)
  {
    var duration = verified > TimeSpan.Zero ? verified : next.NaturalDuration.TimeSpan;
    if (!recovering && await TryMeetOnLoopAsync(next, active, duration, failure, token)) return;
    var timer = Stopwatch.StartNew();
    var lead = TimeSpan.FromMilliseconds(80 * active().SpeedRatio);
    var tolerance = LoopTolerance(duration, active().SpeedRatio, 90);
    for (var attempt = 0; attempt < 5 && timer.Elapsed.TotalSeconds < 8; attempt++)
    {
      token.ThrowIfCancellationRequested();
      if (failure() is { } failed) throw failed;
      var clock = active();
      var rate = clock.SpeedRatio;
      var start = clock.Position;
      var tail = duration - start;
      if (!recovering && start > TimeSpan.Zero && tail <= TimeSpan.FromMilliseconds(Math.Min(1050, rate * 3100)))
      {
        var until = timer.Elapsed + TimeSpan.FromMilliseconds(250 + Math.Max(0, tail.TotalMilliseconds) / Math.Max(.25, rate));
        while (timer.Elapsed < until && active().Position >= start)
          await Task.Delay(15, token);
      }
      if (attempt > 0) next.Stop();
      if (next.SpeedRatio != rate) next.SpeedRatio = rate;
      var position = active().Position + lead;
      next.Position = position < TimeSpan.Zero || position >= duration ? TimeSpan.Zero : position;
      next.Play();
      var requested = timer.Elapsed;
      var lastMove = requested;
      var previous = next.Position;
      var advancing = 0;
      while (timer.Elapsed - requested < TimeSpan.FromSeconds(1.8))
      {
        await Task.Delay(28, token);
        if (failure() is { } error) throw error;
        var now = next.Position;
        var movement = now - previous;
        previous = now;
        if (movement < -duration / 2) movement += duration;
        var lag = active().Position - now;
        if (lag > duration / 2) lag -= duration;
        else if (lag < -duration / 2) lag += duration;
        if (movement.TotalMilliseconds is not (> 1 and < 400))
        {
          if (timer.Elapsed - lastMove > TimeSpan.FromMilliseconds(650)) break;
          continue;
        }
        lastMove = timer.Elapsed;
        if (++advancing < 2 || timer.Elapsed - requested < TimeSpan.FromMilliseconds(105)) continue;
        if (recovering || lag.Duration() <= tolerance) return;
        if (timer.Elapsed - requested < TimeSpan.FromMilliseconds(230)) continue;
        // Correct for the latency measured on this decoder without changing
        // the playback rate. Do not transfer an image that has stopped moving.
        lead = TimeSpan.FromMilliseconds(Math.Clamp(lead.TotalMilliseconds + lag.TotalMilliseconds, -800, 950));
        break;
      }
    }
    throw new InvalidDataException("播放副本尚未与原片同步。");
  }
}
