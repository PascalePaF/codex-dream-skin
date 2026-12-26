using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms.Integration;
using WpfMedia = System.Windows.Media;
using WpfImaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal interface IWallpaperHost : IDisposable
{
  bool IsActive { get; }
  bool IsPaused { get; }
  bool WaitingForFirstWindow => false;
  int RevealPercent { get; }
  WallpaperFitMode FitMode => WallpaperFitMode.Fill;
  WallpaperPresentation Presentation => new(RevealPercent, FitMode);
  string? AutomaticPauseReason => null;
  string? LastError => null;
  WallpaperVideoFailure? VideoFailure => null;
  long ActiveGeneration => 0;
  long FallbackGeneration => 0;
  Task ApplyAsync(string mediaPath, WallpaperKind kind,
    IReadOnlyCollection<string> officialExecutables, CancellationToken cancellationToken,
    WallpaperPresentation? presentation = null);
  Task ApplyOriginalAsync(WorkshopOriginalStream source, IReadOnlyCollection<string> clients, CancellationToken token,
    WallpaperPresentation? presentation) => ApplyAsync(source.MediaPath, WallpaperKind.Video, clients, token, presentation);
  void SetReveal(int percent);
  void SetLowGpuPlayback(bool enabled) { }
  void SetConversationScroll(bool enabled) { }
  string? ConversationScrollStatus => null;
  void SetPlaybackPolicy(bool lowGpu, bool adaptive) => SetLowGpuPlayback(lowGpu);
  void ObservePlaybackGpu(double? percentage) { }
  WallpaperAdaptiveStatus? PlaybackStatus => null;
  void Pause();
  void Resume();
  void Remove();
}

// The official client owns all input and content. This owns only a separate,
// non-activating media window immediately behind one verified client window.
internal sealed class NativeWallpaperHost : IWallpaperHost
{
  private readonly string _cacheRoot;
  private readonly int _threadId = Environment.CurrentManagedThreadId;
  private readonly System.Windows.Forms.Timer _timer = new() { Interval = 150 };
  private NativeWallpaperTarget? DiagnosticTarget { get; init; }
  private NativeWallpaperTarget? _target;
  private WallpaperWindow? _window;
  private NativeOpacityLease? _lease;
  private NativeWallpaperWindowEvents? _windowEvents;
  private FallbackMedia? _fallback;
  private long _nextGeneration;
  private bool _disposed;
  private bool _paused;
  private bool _suspended;
  private bool _applying;
  private bool _handlingPlaybackFailure;
  private bool _lowGpuPlayback;
  private bool _adaptivePlayback;
  private bool _themedScroll;
  private ConversationScrollIndicator? _scroll;
  public string? ConversationScrollStatus => _scroll?.Status;
  private long _swatchGeneration;
  private WpfMedia.Color _swatch;
  internal WpfMedia.Color? CurrentSwatch()
  {
    if (DiagnosticTarget != null || _applying || ActiveGeneration <= 0 || _window?.Surface is not { } surface) return null;
    if (_swatchGeneration == ActiveGeneration) return _swatch;
    if (!surface.IsVisible || surface.ActualWidth < 1 || surface.ActualHeight < 1) return null;
    _swatch = ConversationScrollVisual.AccentFor(surface);
    _swatchGeneration = ActiveGeneration;
    return _swatch;
  }
  public void SetConversationScroll(bool enabled)
  {
    _themedScroll = enabled;
    if (!enabled) ClearScroll();
  }
  private void ClearScroll()
  {
    var previous = _scroll; _scroll = null;
    try { previous?.Dispose(); } catch (Exception) { /* Decoration cannot block playback or restoration. */ }
  }
  private readonly WallpaperAdaptivePlayback _policy = new();
  private long _nextDecision;
  private bool EffectiveLowGpu => _adaptivePlayback ? _policy.Reduced : _lowGpuPlayback;

  public NativeWallpaperHost(string? cacheRoot = null)
  {
    _cacheRoot = Path.GetFullPath(cacheRoot ?? Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "CodexDreamSkin", "native-wallpaper-cache"));
    _timer.Tick += (_, _) => Synchronize();
  }

  internal static NativeWallpaperHost ForDiagnosticWindow(string cacheRoot, NativeWallpaperTarget target)
  {
    if (target.ProcessId != Environment.ProcessId || !NativeDwmBorder.IsDiagnosticTarget(target))
      throw new InvalidOperationException("诊断只能使用本进程创建并标记的测试窗口。");
    return new NativeWallpaperHost(cacheRoot) { DiagnosticTarget = target };
  }

  private NativeOpacityLease CreateLease(NativeWallpaperTarget target, byte alpha) =>
    DiagnosticTarget?.Same(target) == true ? NativeOpacityLease.CreateForDiagnosticWindow(target, alpha)
      : NativeOpacityLease.Create(target, alpha);

  // A parked wallpaper is still the current selection and must survive an
  // update, even when we returned the target's opacity during a pin.
  public bool IsActive => !_disposed && !_paused && (_lease is not null || _suspended) && _window is not null;
  public bool IsPaused => !_disposed && _paused && _window is not null;
  public bool WaitingForFirstWindow => _target is null &&
    !(DiagnosticTarget?.HasVisibleWindow() ?? NativeWallpaperTarget.HasVisibleClient());
  public int RevealPercent { get; private set; } = 25;
  public WallpaperFitMode FitMode { get; private set; } = WallpaperFitMode.Fill;
  public WallpaperPresentation Presentation { get; private set; } = WallpaperPresentation.Default;
  private string? _automaticPauseReason;
  // A WinEvent can still be queued when a playlist tick runs. Check the
  // actual window as well as the parked state until the underlay is back.
  internal const string PinReason = "窗口置顶";
  public string? AutomaticPauseReason => !_paused && _target is { IsPinned: true } ? PinReason :
    _suspended || (!_paused && _target is not null && !_target.HasVisibleWindow()) ? "窗口不可见" : _automaticPauseReason;
  public string? LastError { get; private set; }
  public WallpaperVideoFailure? VideoFailure { get; private set; }
  public long ActiveGeneration { get; private set; }
  public long FallbackGeneration => _fallback?.Generation ?? 0;
  internal IntPtr TargetHandle => _target?.Handle ?? IntPtr.Zero;
  internal WallpaperDisplaySession? DisplaySession { get; init; }
  internal IntPtr UnderlayHandle => _window?.Handle ?? IntPtr.Zero;
  internal int? TargetProcessId => _target?.ProcessId;
  internal SharedWallpaperVideo? SharePlayingVideo() => IsActive && !_suspended ? _window?.SharePlayingVideo() : null;
  internal bool TargetBorderSuppressed => _lease?.BorderSuppressed == true;
  internal bool UnderlayBorderSuppressed => _window?.BorderSuppressed == true;

  public static bool TryRunGuard(string[] args, out int exitCode) =>
    NativeOpacityLease.TryRunGuard(args, out exitCode);

  internal static byte AlphaForReveal(int percent) =>
    WallpaperPresentation.WindowAlphaForReveal(percent);

  public Task ApplyAsync(string mediaPath, WallpaperKind kind,
    IReadOnlyCollection<string> officialExecutables, CancellationToken cancellationToken,
    WallpaperPresentation? presentation = null) => ApplyCoreAsync(mediaPath, kind, officialExecutables, cancellationToken, presentation, null);
  public Task ApplyOriginalAsync(WorkshopOriginalStream source, IReadOnlyCollection<string> clients, CancellationToken token,
    WallpaperPresentation? presentation) => ApplyCoreAsync(source.MediaPath, WallpaperKind.Video, clients, token, presentation, source);

  private async Task ApplyCoreAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> officialExecutables,
    CancellationToken cancellationToken, WallpaperPresentation? presentation, WorkshopOriginalStream? original)
  {
    CheckThread();
    var requested = presentation ?? Presentation;
    requested.Validate();
    if (_applying) throw new InvalidOperationException("壁纸正在切换，请稍后重试。");
    if (kind == WallpaperKind.Scene)
      throw new InvalidOperationException("整窗壁纸暂不播放 Wallpaper Engine 场景，请使用场景预览图。");
    if (kind is not (WallpaperKind.Image or WallpaperKind.Video))
      throw new InvalidOperationException("壁纸媒体类型无效。");

    var path = Path.GetFullPath(mediaPath);
    if (!File.Exists(path)) throw new WallpaperItemException("壁纸文件不存在。");
    var limit = original is not null ? WorkshopOriginalStream.MaximumBytes :
      kind == WallpaperKind.Video ? WallpaperOriginalVideoStore.MaximumBytes : RenderedSceneFiles.MaximumBytes;
    var length = WallpaperItemException.Read(() => new FileInfo(path).Length);
    if (length < 1 || length > limit)
      throw new WallpaperItemException(kind == WallpaperKind.Video
        ? "整窗视频壁纸不能超过 128 MB。" : "整窗图片壁纸不能超过 64 MB。");

    var target = DiagnosticTarget ?? NativeWallpaperTarget.Find(officialExecutables);
    var rectangle = target.GetClientBounds(requireVisible: true);
    WallpaperWindow? candidate = null;
    NativeOpacityLease? candidateLease = null;
    var reuseLease = _lease is not null && _target?.Same(target) == true;
    _applying = true;
    try
    {
      candidate = new WallpaperWindow(rectangle.Size, requested);
      candidate.SetPlaybackPolicy(EffectiveLowGpu, _adaptivePlayback);
      candidate.PlaybackFailed += OnPlaybackFailed;
      try { await candidate.PrepareAsync(path, kind, _cacheRoot, cancellationToken, original); }
      catch (IOException error) when (!File.Exists(path) && error is FileNotFoundException or DirectoryNotFoundException)
      {
        cancellationToken.ThrowIfCancellationRequested();
        throw new WallpaperItemException("准备期间壁纸文件已移走。", error);
      }
      if (kind == WallpaperKind.Video && requested.IsMuted != Presentation.IsMuted && _target?.Same(target) == true &&
          SharePlayingVideo() is { } previous)
        await candidate.FollowPreviousPlaybackAsync(previous, cancellationToken);
      cancellationToken.ThrowIfCancellationRequested();
      ObjectDisposedException.ThrowIf(_disposed, this);
      candidate.ThrowIfFailed();
      target.GetClientBounds(requireVisible: true);
      // Never promote a wallpaper into the always-on-top band. Retain the
      // prepared media and enter the ordinary automatic hold instead.
      var pinned = target.IsPinned;
      if (pinned) reuseLease = false;
      else if (reuseLease && _lease is not null && _target?.Same(target) == true && _lease.IsManaged)
      {
        candidateLease = _lease;
      }
      else
      {
        reuseLease = false;
        // If a newer external operation changed this same window, release
        // our old lease before capturing a new baseline. It must never restore
        // over the freshly acquired lease after the new media is committed.
        if (_lease is not null && _target?.Same(target) == true)
        {
          _lease.Dispose();
          _lease = null;
        }
        // The independent recovery process may take time to start. Keep the
        // manager's UI thread available so Pause/Remove can cancel this apply.
        candidateLease = await Task.Run(() =>
          CreateLease(target, AlphaForReveal(requested.RevealPercent)), cancellationToken);
      }
      cancellationToken.ThrowIfCancellationRequested();
      ObjectDisposedException.ThrowIf(_disposed, this);
      // A late decoder failure or visibility recovery may have installed a
      // new lease while guard startup was awaiting. Reuse that live baseline
      // instead of letting its later disposal undo this candidate's opacity.
      if (!pinned && _target?.Same(target) == true && _lease?.IsManaged == true &&
          !ReferenceEquals(candidateLease, _lease))
      {
        candidateLease?.Dispose();
        candidateLease = _lease;
        reuseLease = true;
      }
      var automaticReason = EvaluateAutomaticPause(requested, target, candidate);
      candidate.SetPlaybackPolicy(EffectiveLowGpu, _adaptivePlayback);
      if (!pinned)
      {
        candidate.PositionBehind(target);
        candidateLease!.SetAlpha(AlphaForReveal(requested.RevealPercent));
      }
      if (!pinned && automaticReason is null) candidate.Play();
      else candidate.Pause(); // Freeze the prepared frame; keep its window/opacity.
      candidate.ThrowIfFailed();

      var previousWindow = _window;
      var previousTarget = _target;
      var previousLease = _lease;
      var previousGeneration = ActiveGeneration;
      var previousPresentation = Presentation;
      var olderFallback = _fallback;
      _target = target;
      ClearScroll();
      _window = candidate;
      _lease = candidateLease;
      ActiveGeneration = ++_nextGeneration;
      RevealPercent = requested.RevealPercent;
      FitMode = requested.Fit;
      Presentation = requested;
      RestartPolicy();
      candidate = null;
      candidateLease = null;
      _paused = false;
      _suspended = pinned;
      _automaticPauseReason = automaticReason;
      LastError = null;
      VideoFailure = null;
      _fallback = null;
      // A fully decoded still has no asynchronous decoder that could fail after commit.
      if (kind == WallpaperKind.Video && previousWindow is not null && previousTarget is not null && previousWindow.LastFailure is null)
      {
        previousWindow.Pause();
        previousWindow.Hide();
        _fallback = new FallbackMedia(previousWindow, previousTarget, previousGeneration, previousPresentation);
      }
      else previousWindow?.Dispose();
      if (previousLease is not null && !ReferenceEquals(previousLease, _lease)) previousLease.Dispose();
      olderFallback?.Window.Dispose();
      StartTracking(target);
    }
    catch
    {
      candidate?.Dispose();
      if (!reuseLease) candidateLease?.Dispose();
      else if (candidateLease?.IsManaged == true)
        candidateLease.SetAlpha(AlphaForReveal(RevealPercent));
      throw;
    }
    finally { _applying = false; }
  }

  public void SetLowGpuPlayback(bool enabled) => SetPlaybackPolicy(enabled, false);

  public void SetPlaybackPolicy(bool lowGpu, bool adaptive)
  {
    CheckThread();
    if (_lowGpuPlayback == lowGpu && _adaptivePlayback == adaptive) return;
    RestartPolicy();
    _lowGpuPlayback = lowGpu;
    _adaptivePlayback = adaptive;
    _window?.SetPlaybackPolicy(EffectiveLowGpu, adaptive);
    _fallback?.Window.SetPlaybackPolicy(EffectiveLowGpu, adaptive);
  }

  private void RestartPolicy()
  {
    _policy.Restart(EffectiveLowGpu && _window?.HasVideo == true);
    _nextDecision = 0;
  }

  public void ObservePlaybackGpu(double? percentage)
  {
    CheckThread();
    if (!_adaptivePlayback) return;
    // Do not mistake the short GPU burst of our own transcode for continuous
    // playback pressure, or carry an idle reading over to another wallpaper.
    var current = _window?.IsPlaying == true ? _window.PlaybackDiagnostics : null;
    if (current?.IsPreparing == true && percentage != null) return;
    _policy.ObserveGpu(current == null ? null : percentage, Environment.TickCount64);
  }

  public WallpaperAdaptiveStatus PlaybackStatus
  {
    get
    {
      var reason = _paused ? "手动暂停" : _suspended && _target?.IsPinned == true ? "窗口置顶，取消置顶后自动恢复" :
        _suspended ? "窗口不可见，已暂停" :
        _automaticPauseReason != null ? "自动暂停 · " + _automaticPauseReason :
        _window is { HasVideo: true, IsPlaying: false } ? "壁纸不可见，已暂停" :
        _adaptivePlayback ? _policy.Reason : "";
      return new(EffectiveLowGpu, reason, _policy.HasGpuReading(Environment.TickCount64), _window?.PlaybackDiagnostics)
      {
        Viewport = _window?.Bounds.Size ?? Size.Empty,
        Adaptive = _adaptivePlayback,
        IsPlaying = IsActive && !_suspended && _automaticPauseReason == null && _window is { HasVideo: true, IsPlaying: true }
      };
    }
  }

  public void SetReveal(int percent)
  {
    CheckThread();
    if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
    var next = Presentation with { RevealPercent = percent };
    _window?.SetPresentation(next);
    try { if (IsActive) _lease?.SetAlpha(AlphaForReveal(percent)); }
    catch { _window?.SetPresentation(Presentation); throw; }
    RevealPercent = percent;
    Presentation = next;
  }

  public void Pause()
  {
    CheckThread();
    if (VideoFailure is { PausedByFailure: true } fault) VideoFailure = fault with { PausedByFailure = false };
    StopTracking();
    _lease?.Dispose();
    _lease = null;
    _window?.Pause();
    _window?.Hide();
    _paused = _window is not null;
    _policy.Hold("手动暂停");
    _suspended = false;
    _automaticPauseReason = null;
  }

  public void Resume()
  {
    CheckThread();
    if (_window is null || _target is null)
      throw new InvalidOperationException("请先选择一张壁纸。");
    if (IsActive) return;
    _target.GetClientBounds(requireVisible: true);
    if (_target.IsPinned)
    {
      _paused = false;
      _suspended = true;
      LastError = null;
      StartTracking(_target);
      return;
    }
    var automaticReason = EvaluateAutomaticPause(Presentation, _target, _window);
    NativeOpacityLease? lease = null;
    try
    {
      lease = CreateLease(_target, AlphaForReveal(RevealPercent));
      _window.PositionBehind(_target);
      lease.SetAlpha(AlphaForReveal(RevealPercent));
      if (automaticReason is null) _window.Play();
      else _window.Pause();
      _lease = lease;
      lease = null;
      _paused = false;
      _suspended = false;
      _automaticPauseReason = automaticReason;
      LastError = null;
      StartTracking(_target);
    }
    catch
    {
      _window.Hide();
      lease?.Dispose();
      throw;
    }
  }

  public void Remove()
  {
    CheckThread();
    StopTracking();
    _lease?.Dispose();
    _lease = null;
    _window?.Dispose();
    _window = null;
    RestartPolicy();
    _fallback?.Window.Dispose();
    _fallback = null;
    ActiveGeneration = 0;
    _target = null;
    _paused = false;
    _suspended = false;
    _automaticPauseReason = null;
    LastError = null;
    VideoFailure = null;
  }

  public void Dispose()
  {
    if (_disposed) return;
    Remove();
    _timer.Dispose();
    _disposed = true;
  }

  private void StartTracking(NativeWallpaperTarget target)
  {
    if (_windowEvents?.Watches(target) != true)
    {
      _windowEvents?.Dispose();
      // A restored window can report its new bounds before minimize-end.
      // Ignore ordinary move/caret traffic while the underlay is visible.
      _windowEvents = new NativeWallpaperWindowEvents(target, Synchronize, () => _suspended);
    }
    _timer.Start();
  }

  private void StopTracking()
  {
    _timer.Stop();
    ClearScroll();
    _windowEvents?.Dispose();
    _windowEvents = null;
  }

  private void SuspendForVisibility()
  {
    if (_suspended || _window is null) return;
    ClearScroll();
    _window.Park();
    _window.Pause();
    _policy.Hold("窗口不可见，已暂停");
    _suspended = true;
  }

  private void Synchronize()
  {
    if (_disposed || _paused || _target is null || _window is null) return;
    try
    {
      if (!_target.IsAlive()) { Remove(); return; }
      if (_target.IsPinned)
      {
        // Return the original opacity while the underlay cannot safely be
        // placed. Never touch the target's z-order or create a guard per tick.
        _lease?.Dispose();
        _lease = null;
        SuspendForVisibility();
        return;
      }
      if (!_target.HasVisibleWindow())
      {
        // The client can be restored before the next paint. Keep its alpha
        // and recovery guard intact while the underlay and video are parked.
        SuspendForVisibility();
        return;
      }
      if (_suspended && _lease is null)
      {
        // A prior pin or rollback can lack a lease. A normal minimize and
        // restore still reuses the original guard.
        NativeOpacityLease? resumed = null;
        try
        {
          resumed = CreateLease(_target, AlphaForReveal(RevealPercent));
          if (!_window.TryPositionBehind(_target)) return;
          resumed.SetAlpha(AlphaForReveal(RevealPercent));
          _lease = resumed;
          resumed = null;
        }
        finally { resumed?.Dispose(); }
      }
      if (_lease is null || !_lease.IsManaged)
      {
        LastError = "客户端的窗口透明设置发生变化，整窗壁纸已暂停。";
        Pause();
        return;
      }
      if (!_window.TryPositionBehind(_target)) { SuspendForVisibility(); return; }
      _suspended = false;
      if (_themedScroll && DiagnosticTarget is null && RevealPercent is > 0 and < 100 && _window.Surface is { } surface)
      {
        try { (_scroll ??= new()).Tick(_target.Handle, _window.Bounds, surface, AlphaForReveal(RevealPercent), CurrentSwatch()); }
        catch (Exception) { ClearScroll(); }
      }
      else ClearScroll();
      // Keep adapting while the manager is in the tray. Reuse the native
      // tracking pass and, when enabled, the per-wallpaper power/window check.
      var now = Environment.TickCount64;
      AutomaticPauseEnvironment? environment = null;
      if (_adaptivePlayback && _window.HasVideo && now >= _nextDecision)
      {
        _nextDecision = now + 1000;
        environment = AutomaticPausePolicy.Capture(_target.Handle, _target.ProcessId);
      }
      var automaticReason = EvaluateAutomaticPause(Presentation, _target, _window, environment);
      var shouldResumeMedia = _automaticPauseReason is null ||
        AutomaticPausePolicy.MayAutomaticallyResume(_paused, _automaticPauseReason, automaticReason);
      _automaticPauseReason = automaticReason;
      if (automaticReason is not null || (_window.HasVideo && _window.PlaybackCanBeSilenced &&
          (RevealPercent == 0 || AutomaticPausePolicy.ForegroundCovers(_target.Handle, _window.Bounds))))
        _window.Pause();
      else if (shouldResumeMedia && !_window.IsPlaying) _window.Play();
      if (environment is { } conditions && _window.PlaybackDiagnostics is { } video)
      {
        _policy.Update(now, _window.Bounds.Size, Presentation, video, conditions,
          automaticReason ?? (!_window.IsPlaying ? "壁纸不可见" : null));
        _window.SetPlaybackPolicy(_policy.Reduced, true);
      }
    }
    catch (Exception exception)
    {
      LastError = exception.Message;
      try { Pause(); } catch { _window?.Hide(); }
    }
  }

  private void CheckThread()
  {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (Environment.CurrentManagedThreadId != _threadId ||
        Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
      throw new InvalidOperationException("整窗壁纸操作必须在管理器界面线程执行。");
  }

  private string? EvaluateAutomaticPause(WallpaperPresentation presentation, NativeWallpaperTarget target, WallpaperWindow window,
    AutomaticPauseEnvironment? captured = null)
  {
    if (window.HasVideo && window.PlaybackCanBeSilenced && DisplaySession?.PauseReason is { } reason) return reason;
    return !presentation.PauseOnBattery && !presentation.PauseWhenFullscreen ? null :
      AutomaticPausePolicy.Evaluate(presentation, captured ?? AutomaticPausePolicy.Capture(target.Handle, target.ProcessId));
  }

  private sealed record FallbackMedia(WallpaperWindow Window, NativeWallpaperTarget Target, long Generation,
    WallpaperPresentation Presentation);

  private void OnPlaybackFailed(object? sender, string message)
  {
    if (_disposed || sender is not WallpaperWindow failed) return;
    if (_fallback?.Window == failed)
    {
      _fallback = null;
      failed.Dispose();
      return;
    }
    // Candidates also subscribe before Prepare. Their failure is latched in
    // the window and will fail the awaiting transaction, without touching us.
    if (_window != failed || _handlingPlaybackFailure) return;
    _handlingPlaybackFailure = true;
    var failedGeneration = ActiveGeneration;
    var wasPaused = _paused;
    var video = failed.HasVideo;
    if (video && DiagnosticTarget == null && failed.LastFailure is { } cause)
      WallpaperVideoException.Record("playback", failed.PlaybackDiagnostics?.IsProxy == true, cause);
    var fallback = _fallback;
    _fallback = null;
    try
    {
      if (fallback is null) throw new InvalidOperationException(message);
      fallback.Window.ThrowIfFailed();
      if (!fallback.Target.IsAlive()) throw new InvalidOperationException("上一张壁纸对应的窗口已经关闭。");

      var automaticReason = _paused ? null : EvaluateAutomaticPause(fallback.Presentation, fallback.Target, fallback.Window);
      var pinned = fallback.Target.IsPinned;
      var shouldDisplay = !_paused && !pinned && fallback.Target.IsVisible();
      var sameTarget = _target?.Same(fallback.Target) == true;
      if (!sameTarget || _paused || pinned)
      {
        _lease?.Dispose();
        _lease = null;
      }
      if (shouldDisplay)
      {
        var lease = _lease ?? CreateLease(fallback.Target, AlphaForReveal(fallback.Presentation.RevealPercent));
        try
        {
          fallback.Window.PositionBehind(fallback.Target);
          lease.SetAlpha(AlphaForReveal(fallback.Presentation.RevealPercent));
          if (automaticReason is null) fallback.Window.Play();
          else fallback.Window.Pause();
          fallback.Window.ThrowIfFailed();
          _lease = lease;
        }
        catch
        {
          if (!ReferenceEquals(lease, _lease)) lease.Dispose();
          throw;
        }
      }
      else
      {
        fallback.Window.Pause();
        fallback.Window.Hide();
        // If the old and new media share a minimized client, restore the
        // fallback's reveal setting on the guard that is still protecting it.
        _lease?.SetAlpha(AlphaForReveal(fallback.Presentation.RevealPercent));
      }

      ClearScroll();
      _window = fallback.Window;
      _target = fallback.Target;
      ActiveGeneration = fallback.Generation;
      RevealPercent = fallback.Presentation.RevealPercent;
      FitMode = fallback.Presentation.Fit;
      Presentation = fallback.Presentation;
      RestartPolicy();
      _automaticPauseReason = automaticReason;
      _suspended = !_paused && !shouldDisplay;
      failed.Dispose();
      LastError = "视频播放失败，已恢复上一张壁纸。" + message;
      if (video) VideoFailure = new(failedGeneration, false);
      if (!_paused) StartTracking(fallback.Target);
    }
    catch (Exception exception)
    {
      // If adoption already committed, Pause still owns the fallback.
      if (fallback?.Window != _window) fallback?.Window.Dispose();
      LastError = "视频播放失败，壁纸已暂停。" + exception.Message;
      try
      {
        Pause();
        // An unusable fallback and a missing one both need a replacement.
        // Never grant automatic resume when the user had paused manually.
        if (video) VideoFailure = new(failedGeneration, !wasPaused);
      }
      catch (Exception restoreError) { LastError += " " + restoreError.Message; }
    }
    finally { _handlingPlaybackFailure = false; }
  }

  private sealed class WallpaperWindow : Form
  {
    private ElementHost? _mediaHost;
    private WallpaperPreviewSurface? _surface;
    internal WallpaperPreviewSurface? Surface => _surface;
    private bool _disposing;
    private bool _cloaked;
    private Size _regionSize;
    private bool _regionMaximized;
    private WallpaperPresentation _presentation;
    private bool _lowGpuPlayback;
    private bool _adaptivePlayback;
    public event EventHandler<string>? PlaybackFailed;
    public Exception? LastFailure { get; private set; }
    internal bool BorderSuppressed { get; private set; }

    public WallpaperWindow(Size size, WallpaperPresentation presentation)
    {
      _presentation = presentation;
      FormBorderStyle = FormBorderStyle.None;
      ShowInTaskbar = false;
      StartPosition = FormStartPosition.Manual;
      AutoScaleMode = AutoScaleMode.None;
      ClientSize = size;
      Enabled = false;
      BackColor = Color.Black;
      // ElementHost supplies the full-client WPF surface and its composition buffer.
      // An extra full-window WinForms back buffer only paints underneath that child.
    }

    protected override bool ShowWithoutActivation => true;
    protected override void OnHandleCreated(EventArgs args)
    {
      base.OnHandleCreated(args);
      _cloaked = false;
      // This is our own disposable window; no other application's original
      // DWM state is involved and the client-aligned bounds stay unchanged.
      BorderSuppressed = NativeDwmBorder.TrySuppress(Handle);
    }
    protected override CreateParams CreateParams
    {
      get
      {
        var value = base.CreateParams;
        value.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020;
        value.Style |= 0x08000000;
        return value;
      }
    }

    protected override void WndProc(ref Message message)
    {
      if (message.Msg == 0x84) { message.Result = new IntPtr(-1); return; }
      if (message.Msg == 0x21) { message.Result = new IntPtr(3); return; }
      base.WndProc(ref message);
    }

    public async Task PrepareAsync(string path, WallpaperKind kind, string cacheRoot, CancellationToken token, WorkshopOriginalStream? original = null)
    {
      _ = Handle;
      _surface = new WallpaperPreviewSurface(cacheRoot) { IsHitTestVisible = false };
      _surface.SetPlaybackPolicy(_lowGpuPlayback, _adaptivePlayback);
      _surface.SetPlaybackViewport(ClientSize);
      _surface.SetPresentation(_presentation);
      _surface.MediaFailed += (_, message) => RecordFailure(_surface.LastFailure ?? new WallpaperVideoException(message));
      _mediaHost = new ElementHost
        { Dock = DockStyle.Fill, Child = _surface, Enabled = false, BackColor = Color.Black };
      Controls.Add(_mediaHost);
      _ = _mediaHost.Handle;
      await _surface.LoadAsync(path, kind, token, original, confirmPlayback: true);
    }

    public void SetPresentation(WallpaperPresentation presentation)
    {
      _surface?.SetPresentation(presentation);
      _presentation = presentation;
    }

    public Task FollowPreviousPlaybackAsync(SharedWallpaperVideo previous, CancellationToken token) =>
      _surface?.FollowPreviousPlaybackAsync(previous, token) ?? Task.CompletedTask;

    public void ThrowIfFailed()
    {
      if (LastFailure is not null) throw new WallpaperVideoException("视频播放失败，原壁纸保持不变。", LastFailure);
      _surface?.ThrowIfFailed();
    }

    // Kept as a single failure entry point for asynchronous decoder errors and
    // the existing private native smoke's deterministic late-failure injection.
    private void RecordFailure(Exception exception)
    {
      if (_disposing) return;
      LastFailure ??= exception;
      PlaybackFailed?.Invoke(this, LastFailure.Message);
    }

    internal void Park()
    {
      if (_cloaked || !Visible) return;
      // DWMWA_CLOAK hides our window but retains its composed surface. The
      // picture or paused video frame is ready before the window reappears.
      if (SetCloak(true)) _cloaked = true;
      else Hide();
    }

    private bool SetCloak(bool cloak)
    {
      uint value = cloak ? 1u : 0u;
      return NativeWallpaperWindows.DwmSetWindowAttribute(Handle, 13, ref value, sizeof(uint)) == 0;
    }

    public void PositionBehind(NativeWallpaperTarget target)
    {
      if (TryPositionBehind(target)) return;
      if (target.IsPinned) throw new WallpaperConnectionPendingException("窗口置顶，取消置顶后可继续播放。");
      if (!target.IsVisible()) throw new WallpaperConnectionPendingException("ChatGPT 窗口已关闭、最小化或隐藏，壁纸没有应用。");
      throw new InvalidOperationException("ChatGPT 窗口正在改变显示范围，壁纸没有应用。");
    }

    internal bool TryPositionBehind(NativeWallpaperTarget target)
    {
      if (!target.IsAlive() || !target.HasVisibleWindow() || !target.TryGetClientBounds(out var rectangle)) return false;
      if (target.IsPinned) return false;
      if (!Visible)
      {
        if (!NativeWallpaperWindows.SetWindowPos(Handle, target.Handle,
            rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height, 0x0010 | 0x0200))
          throw new InvalidOperationException("无法定位壁纸窗口。");
        Show();
      }
      if (!Visible || Bounds != rectangle || NativeWallpaperWindows.GetWindow(Handle, 3) != target.Handle)
      {
        if (!NativeWallpaperWindows.SetWindowPos(Handle, target.Handle,
            rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height, 0x0010 | 0x0200 | 0x0040))
          throw new InvalidOperationException("无法将壁纸放到客户端窗口后方。");
      }
      var maximized = NativeWallpaperWindows.IsZoomed(target.Handle);
      _surface?.SetPlaybackViewport(rectangle.Size);
      if (_regionSize != rectangle.Size || _regionMaximized != maximized)
      {
        var previous = Region;
        Region = maximized ? null : RoundedRegion(rectangle.Size,
          Math.Clamp((int)Math.Round(NativeWallpaperWindows.GetDpiForWindow(target.Handle) / 96d * 8), 4, 24));
        previous?.Dispose();
        _regionSize = rectangle.Size;
        _regionMaximized = maximized;
      }
      if (_cloaked)
      {
        if (!target.HasVisibleWindow()) return false;
        if (!SetCloak(false)) throw new InvalidOperationException("无法恢复壁纸窗口的显示。");
        _cloaked = false;
      }
      return true;
    }

    public bool IsPlaying => _surface?.IsPlaying == true;
    public WallpaperPlaybackDiagnostics? PlaybackDiagnostics => _surface?.PlaybackDiagnostics;
    public void SetPlaybackPolicy(bool lowGpu, bool adaptive)
    {
      _lowGpuPlayback = lowGpu;
      _adaptivePlayback = adaptive;
      _surface?.SetPlaybackPolicy(lowGpu, adaptive);
    }
    public bool HasVideo => _surface?.HasVideo == true;
    public bool PlaybackCanBeSilenced => _surface?.PlaybackCanBeSilenced == true;
    public SharedWallpaperVideo? SharePlayingVideo() => _surface?.SharePlayingVideo();
    public void Play() { ThrowIfFailed(); _surface?.Play(); }
    public void Pause() => _surface?.Pause();

    protected override void Dispose(bool disposing)
    {
      if (disposing && !_disposing)
      {
        _disposing = true;
        _surface?.Dispose();
        if (_mediaHost is not null) { _mediaHost.Child = null; _mediaHost.Dispose(); _mediaHost = null; }
        _surface = null;
      }
      base.Dispose(disposing);
    }

    private static Region RoundedRegion(Size size, int radius)
    {
      var diameter = Math.Max(1, Math.Min(radius * 2, Math.Min(size.Width, size.Height)));
      using var path = new GraphicsPath();
      path.AddArc(0, 0, diameter, diameter, 180, 90);
      path.AddArc(size.Width - diameter, 0, diameter, diameter, 270, 90);
      path.AddArc(size.Width - diameter, size.Height - diameter, diameter, diameter, 0, 90);
      path.AddArc(0, size.Height - diameter, diameter, diameter, 90, 90);
      path.CloseFigure();
      return new Region(path);
    }
  }
  internal static Bitmap LoadOriginalImage(string path)
  {
    var decoded = WallpaperImageSource.Read(path);
    var pixels = new WpfImaging.FormatConvertedBitmap(decoded.Pixels, WpfMedia.PixelFormats.Pbgra32, null, 0);
    var bitmap = new Bitmap(pixels.PixelWidth, pixels.PixelHeight, PixelFormat.Format32bppPArgb);
    try
    {
      bitmap.SetResolution(96, 96);
      var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
      try { pixels.CopyPixels(System.Windows.Int32Rect.Empty, data.Scan0, checked(data.Stride * bitmap.Height), data.Stride); }
      finally { bitmap.UnlockBits(data); }
      return bitmap;
    }
    catch { bitmap.Dispose(); throw; }
  }

  internal static void ValidateSourceSize(Size size)
  {
    if (size.Width is < 1 or > 16384 || size.Height is < 1 or > 16384 ||
        (long)size.Width * size.Height > 50_000_000)
      throw new InvalidDataException("壁纸画面尺寸无效或超过 16384 像素 / 5000 万像素限制。");
  }

  internal static void DrawPresentedImage(Graphics graphics, Image image, Size target, WallpaperFitMode mode)
  {
    var destination = PresentationRectangle(image.Size, target, mode);
    if (destination.IsEmpty) return;
    var state = graphics.Save();
    try
    {
      graphics.PageUnit = GraphicsUnit.Pixel;
      graphics.SetClip(new Rectangle(Point.Empty, target), CombineMode.Intersect);
      graphics.Clear(Color.Black);
      if (mode is WallpaperFitMode.Tile or WallpaperFitMode.MirrorFit)
      {
        using var brush = new TextureBrush(image, mode == WallpaperFitMode.Tile ? WrapMode.Tile : WrapMode.TileFlipXY);
        brush.TranslateTransform(destination.X, destination.Y);
        brush.ScaleTransform(destination.Width / image.Width, destination.Height / image.Height);
        graphics.FillRectangle(brush, new Rectangle(Point.Empty, target));
      }
      else
      {
        graphics.InterpolationMode = mode == WallpaperFitMode.Center
          ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        graphics.DrawImage(image, new[]
        {
          new PointF(destination.Left, destination.Top), new PointF(destination.Right, destination.Top),
          new PointF(destination.Left, destination.Bottom),
        }, new RectangleF(0, 0, image.Width, image.Height), GraphicsUnit.Pixel, attributes);
      }
    }
    finally { graphics.Restore(state); }
  }

  internal static WpfMedia.DrawingBrush CreatePresentationBrush(WpfMedia.Drawing drawing, Size source,
    Size target, WallpaperFitMode mode, double dpiScaleX = 1, double dpiScaleY = 1)
    => CreatePresentationBrush(drawing, source, target, new WallpaperPresentation(25, mode), dpiScaleX, dpiScaleY);

  internal static WpfMedia.DrawingBrush CreatePresentationBrush(WpfMedia.Drawing drawing, Size source,
    Size target, WallpaperPresentation presentation, double dpiScaleX = 1, double dpiScaleY = 1,
    WallpaperBorders borders = default)
  {
    if (!double.IsFinite(dpiScaleX) || !double.IsFinite(dpiScaleY) || dpiScaleX <= 0 || dpiScaleY <= 0)
      throw new ArgumentOutOfRangeException(nameof(dpiScaleX));
    var artwork = borders.Artwork(source, presentation.Fit);
    var destination = PresentationRectangle(artwork.Size, target, presentation);
    if (destination.IsEmpty) throw new ArgumentException("壁纸与窗口尺寸必须大于零。");
    return new WpfMedia.DrawingBrush(drawing)
    {
      ViewboxUnits = WpfMedia.BrushMappingMode.Absolute,
      Viewbox = new System.Windows.Rect(artwork.X, artwork.Y, artwork.Width, artwork.Height),
      ViewportUnits = WpfMedia.BrushMappingMode.Absolute,
      Viewport = new System.Windows.Rect(destination.X / dpiScaleX, destination.Y / dpiScaleY,
        destination.Width / dpiScaleX, destination.Height / dpiScaleY),
      Stretch = WpfMedia.Stretch.Fill,
      TileMode = presentation.Fit switch
      {
        WallpaperFitMode.Tile => WpfMedia.TileMode.Tile,
        WallpaperFitMode.MirrorFit => WpfMedia.TileMode.FlipXY,
        _ => WpfMedia.TileMode.None,
      },
      AlignmentX = WpfMedia.AlignmentX.Left,
      AlignmentY = WpfMedia.AlignmentY.Top,
    };
  }

  internal static RectangleF CoverRectangle(Size source, Size target)
    => PresentationRectangle(source, target, WallpaperFitMode.Fill);

  internal static RectangleF PresentationRectangle(Size source, Size target, WallpaperPresentation presentation)
  {
    presentation.Validate();
    var original = PresentationRectangle(source, target, presentation.Fit);
    if (original.IsEmpty) return original;
    var scale = presentation.ZoomPercent / 100d;
    if (presentation.Fit is WallpaperFitMode.Fill or WallpaperFitMode.SmartFill)
    {
      // Clamp only the rendered frame. Switching back to Fit or resizing the
      // window must recover the user's exact saved zoom and target-relative pan.
      scale = Math.Max(1, scale);
      var width = Math.Max(target.Width, (float)(original.Width * scale));
      var height = Math.Max(target.Height, (float)(original.Height * scale));
      static float Origin(int extent, float length, double offset) =>
        Math.Clamp((float)((extent - length) / 2d + extent * offset / 100), extent - length, 0);
      return new RectangleF(Origin(target.Width, width, presentation.OffsetXPercent),
        Origin(target.Height, height, presentation.OffsetYPercent), width, height);
    }
    var anchorX = presentation.Fit == WallpaperFitMode.Tile ? 0 : target.Width / 2d;
    var anchorY = presentation.Fit == WallpaperFitMode.Tile ? 0 : target.Height / 2d;
    return new RectangleF((float)(anchorX + (original.X - anchorX) * scale + target.Width * presentation.OffsetXPercent / 100),
      (float)(anchorY + (original.Y - anchorY) * scale + target.Height * presentation.OffsetYPercent / 100),
      (float)(original.Width * scale), (float)(original.Height * scale));
  }

  internal static RectangleF PresentationRectangle(Size source, Size target, WallpaperFitMode mode)
  {
    if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
    if (source.Width < 1 || source.Height < 1 || target.Width < 1 || target.Height < 1)
      return RectangleF.Empty;
    if (mode == WallpaperFitMode.Stretch) return new RectangleF(PointF.Empty, target);
    if (mode == WallpaperFitMode.Center)
      return new RectangleF(MathF.Floor((target.Width - source.Width) / 2f),
        MathF.Floor((target.Height - source.Height) / 2f), source.Width, source.Height);
    if (mode == WallpaperFitMode.Tile) return new RectangleF(PointF.Empty, source);
    var horizontal = target.Width / (double)source.Width;
    var vertical = target.Height / (double)source.Height;
    var scale = mode is WallpaperFitMode.Fit or WallpaperFitMode.MirrorFit
      ? Math.Min(horizontal, vertical) : Math.Max(horizontal, vertical);
    var width = (float)(source.Width * scale);
    var height = (float)(source.Height * scale);
    return new RectangleF((target.Width - width) / 2, (target.Height - height) / 2, width, height);
  }
}
