namespace CodexDreamSkin.Manager;

internal sealed record WallpaperAdaptiveStatus(bool Reduced, string Reason, bool HasGpuReading, WallpaperPlaybackDiagnostics? Video)
{
  internal bool IsPlaying { get; init; }
  internal Size Viewport { get; init; }
  internal bool Adaptive { get; init; }
}

// Deliberately has no timer, power subscription or PDH query. The host supplies
// physical window bounds on its normal tracking pass. The shared resource
// sampler supplies each measured GPU interval once, never once per window tick.
internal sealed class WallpaperAdaptivePlayback
{
  private const long ReadingLifetime = 10_000;
  private long _lastGpu = -1;
  private int _highSamples, _lowSamples;
  private bool _gpuPressure;
  private long _pendingSince = -1, _nextChange;
  private string? _pending;
  private bool _initial = true;

  internal bool Reduced { get; private set; }
  internal string Reason { get; private set; } = "等待动态壁纸";
  internal bool HasGpuReading(long now) => _lastGpu >= 0 && now >= _lastGpu && now - _lastGpu <= ReadingLifetime;

  internal void ObserveGpu(double? percentage, long now)
  {
    if (percentage is not (>= 0 and <= 100) || !HasGpuReading(now))
    {
      _gpuPressure = false;
      _highSamples = _lowSamples = 0;
      _lastGpu = -1;
      if (percentage is not (>= 0 and <= 100)) return;
    }
    // The live card reports every three seconds, background every six. Ignore duplicate UI
    // notifications and never promote a single spike into persistent load.
    if (_lastGpu >= 0 && now - _lastGpu < 2000) return;
    _lastGpu = now;
    _highSamples = percentage >= 20 ? Math.Min(3, _highSamples + 1) : 0;
    _lowSamples = percentage <= 12 ? Math.Min(5, _lowSamples + 1) : 0;
    if (_highSamples == 3) _gpuPressure = true;
    if (_lowSamples == 5) _gpuPressure = false;
  }

  internal void Restart(bool keepReduced)
  {
    ObserveGpu(null, 0);
    _initial = true;
    Reduced = keepReduced;
    _pending = null;
    _nextChange = 0;
    Reason = "等待动态壁纸";
  }

  internal void Hold(string reason)
  {
    _pending = null;
    Reason = reason;
  }

  internal void Update(long now, Size viewport, WallpaperPresentation presentation, WallpaperPlaybackDiagnostics video,
    AutomaticPauseEnvironment environment, string? paused = null)
  {
    if ((paused ?? AutomaticPausePolicy.Evaluate(presentation, environment)) is { } pause)
    { Hold("已暂停 · " + pause); return; }
    if (viewport.IsEmpty || video.SourceSize.IsEmpty) { Hold("等待窗口尺寸"); return; }
    if (presentation.Fit is WallpaperFitMode.Center or WallpaperFitMode.Tile ||
        (video.SourceHasAudio && !presentation.IsMuted))
    {
      Reduced = false;
      Hold(presentation.Fit == WallpaperFitMode.Center ? "原始大小" :
        presentation.Fit == WallpaperFitMode.Tile ? "平铺" : "保留原片音轨");
      return;
    }

    // Large HEVC surfaces can keep over a GiB resident even when the GPU
    // counter is quiet. Keep the same rendition across focus changes.
    if (video.HighMemoryDecode)
    {
      Reduced = true;
      Hold("高分辨率 HEVC · 节省内存");
      return;
    }
    var demand = WallpaperPlaybackSizing.Required(video.SourceSize, viewport, presentation, video.Borders);
    var edge = Math.Max(demand.Width, demand.Height);
    // At the 1280px boundary do not jump between sizes while dragging the
    // client or crossing monitors. Use the projected wallpaper, including zoom.
    var small = edge <= (Reduced ? 1440 : WallpaperPlaybackSizing.LowGpuLongEdge);
    var gpu = HasGpuReading(now) && _gpuPressure;
    var reason = environment.OnBattery ? "电池供电" :
      environment.OtherApplicationFullscreen ? "同屏全屏应用" :
      gpu ? "GPU 持续偏高" : small ? "小窗口" : !environment.ClientForeground ? "客户端后台" : "客户端前台";
    var reduce = environment.OnBattery || environment.OtherApplicationFullscreen || gpu || small || !environment.ClientForeground;
    var start = _initial;
    _initial = false;
    if (reduce == Reduced) { Hold(reason); return; }
    if (_pending != reason) { _pending = reason; _pendingSince = now; }
    var urgent = environment.OnBattery || environment.OtherApplicationFullscreen || gpu;
    var settle = !reduce ? 15_000 : urgent ? 0 : small ? 3_000 : 10_000;
    // Avoid creating an intermediate high-resolution copy at startup on a
    // small display. A transient switch to the manager is still debounced.
    if (start && (small || !reduce)) settle = 0;
    if (now - _pendingSince < settle) { Reason = reason + " · 等待稳定"; return; }
    if (!urgent && now < _nextChange) { Reason = reason + " · 保持当前档位"; return; }
    Reduced = reduce;
    _nextChange = now + (gpu ? 90_000 : 30_000);
    Hold(reason);
  }
}
