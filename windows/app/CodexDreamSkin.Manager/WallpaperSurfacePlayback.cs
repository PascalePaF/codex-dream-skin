using System.Diagnostics;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

internal sealed partial class WallpaperPreviewSurface
{
  private Size _playbackViewport;
  private Size _requestedDecode;
  private CancellationTokenSource? _resolutionChange;
  private bool _lowGpuPlayback;
  private bool _adaptivePlayback;
  private string? _previewPlaybackCache;
  internal bool LowGpuPlayback => _lowGpuPlayback;

  internal void SetLowGpuPlayback(bool enabled) => SetPlaybackPolicy(enabled, false);
  internal void SetPlaybackPolicy(bool enabled, bool adaptive)
  {
    if (_lowGpuPlayback == enabled && _adaptivePlayback == adaptive) return;
    _lowGpuPlayback = enabled;
    _adaptivePlayback = adaptive;
    UpdatePlaybackResolution();
  }

  internal void UsePreviewPlaybackViewport(string sharedCache)
  {
    _previewPlaybackCache = Path.GetFullPath(sharedCache);
    UpdatePreviewViewport();
  }

  protected override void OnRenderSizeChanged(System.Windows.SizeChangedInfo sizeInfo)
  {
    base.OnRenderSizeChanged(sizeInfo);
    UpdatePreviewViewport();
  }

  protected override void OnDpiChanged(System.Windows.DpiScale oldDpi, System.Windows.DpiScale newDpi)
  {
    base.OnDpiChanged(oldDpi, newDpi);
    UpdatePreviewViewport();
  }

  private void UpdatePreviewViewport()
  {
    if (_previewPlaybackCache is null || !(ActualWidth > 0 && ActualHeight > 0)) return;
    var dpi = Media.VisualTreeHelper.GetDpi(this);
    // The expanded canvas sizes its host to the visible fraction of the full preview.
    var region = CanvasRegion;
    if (!region.IsEmpty && (region.Width <= 0 || region.Height <= 0)) return;
    static int Pixels(double value) => (int)Math.Clamp(Math.Ceiling(value), 1, 32768);
    SetPlaybackViewport(new Size(Pixels(ActualWidth * dpi.DpiScaleX / (region.IsEmpty ? 1 : region.Width)),
      Pixels(ActualHeight * dpi.DpiScaleY / (region.IsEmpty ? 1 : region.Height))));
  }

  internal void SetPlaybackViewport(Size physicalSize)
  {
    if (_playbackViewport == physicalSize) return;
    _playbackViewport = physicalSize;
    UpdatePlaybackResolution();
  }

  private bool CanUseMutedAudio => WallpaperPlaybackSizing.AllowMutedAudio(Presentation, _lowGpuPlayback);
  internal bool PlaybackCanBeSilenced => Presentation.IsMuted || _content is { Player: not null, SourceHasAudio: false };

  internal WallpaperPlaybackDiagnostics? PlaybackDiagnostics
  {
    get
    {
      if (_content?.BorrowedVideo is { } shared)
        return shared.PlaybackDiagnostics is { } info ? info with { IsShared = true } : null;
      if (_content is not { Player: not null } video) return null;
      var target = _requestedDecode.IsEmpty ? video.DecodedSize : _requestedDecode;
      var preparing = _resolutionChange != null;
      var reason = video.ProxyReason;
      if (!preparing && !video.IsProxy && reason.Length == 0)
      {
        reason = Presentation.Fit switch
        {
          WallpaperFitMode.Center => "原始大小使用原片",
          WallpaperFitMode.Tile => "平铺使用原片",
          _ when !CanProxyContainer(video) => "仅 MP4 支持播放副本",
          _ when video.SourceHasAudio && !Presentation.IsMuted => "保留原片音轨",
          _ when video.SourceHasAudio && !_lowGpuPlayback => _adaptivePlayback ? "" : "静音并开启低 GPU 可降低解码尺寸",
          _ => "当前尺寸无需缩小",
        };
      }
      return new(video.SourceSize, video.DecodedSize, target, video.IsProxy, preparing, video.SourceHasAudio, false, reason);
    }
  }

  private static bool CanProxyContainer(MediaContent video) =>
    string.Equals(Path.GetExtension(video.ValidatedVideoPath), ".mp4", StringComparison.OrdinalIgnoreCase);

  private void CancelResolutionChange()
  {
    _requestedDecode = Size.Empty;
    var change = _resolutionChange;
    _resolutionChange = null;
    change?.Cancel();
  }

  private void UpdatePlaybackResolution()
  {
    var video = _content;
    if (_disposed || _playbackViewport.IsEmpty || video?.Player == null || video.ValidatedVideoPath == null ||
        !video.Playing || !video.AudioAllowed || video.Disposed || video.Failure != null) return;
    var wanted = video.ProxyFailed || !CanProxyContainer(video) || (video.SourceHasAudio && !CanUseMutedAudio) ? video.SourceSize :
      WallpaperPlaybackSizing.Choose(video.SourceSize, _playbackViewport, Presentation, _lowGpuPlayback);
    if (wanted == _requestedDecode) return;
    CancelResolutionChange();
    _requestedDecode = wanted;
    if (!video.ProxyFailed) video.ProxyReason = "";
    if (wanted == video.DecodedSize) return;
    var change = _resolutionChange = new CancellationTokenSource();
    _ = ChangeResolutionAsync(video, wanted, change);
  }

  private async Task ChangeResolutionAsync(MediaContent video, Size wanted, CancellationTokenSource change)
  {
    var token = change.Token;
    Media.MediaPlayer? candidate = null;
    FileStream? candidateLease = null;
    try
    {
      bool original = wanted == video.SourceSize;
      bool recovering = original && video.ProxyFailed;
      var path = video.ValidatedVideoPath!;
      // A size-only promotion can wait for a monitor crossing to settle.
      // Never delay unmute, native-size modes or recovery from a failed copy.
      if (original && _adaptivePlayback && !recovering && !video.SourceHasAudio &&
          Presentation.Fit is not (WallpaperFitMode.Center or WallpaperFitMode.Tile))
        await Task.Delay(1800, token);
      if (!original)
      {
        // A drag across monitor boundaries should not create a separate job at each resize.
        await Task.Delay(_adaptivePlayback ? 1800 : 500, token);
        var copy = await WallpaperPlaybackProxy.PrepareAsync(_previewPlaybackCache ?? _cacheRoot, path, video.SourceSize,
          wanted, CanUseMutedAudio, token);
        candidateLease = copy.Lease;
        token.ThrowIfCancellationRequested();
        video.SourceHasAudio |= copy.SourceHasAudio;
        if (candidateLease == null)
        {
          video.ProxyReason = copy.Reason;
          if (video.DecodedSize.Width < wanted.Width || video.DecodedSize.Height < wanted.Height)
          {
            // Keep full detail when the revised window needs a larger proxy that could not be created.
            video.ProxyFailed = true;
            UpdatePlaybackResolution();
          }
          return;
        }
        if (video.SourceHasAudio && !CanUseMutedAudio) { UpdatePlaybackResolution(); return; }
        path = candidateLease.Name;
      }
      token.ThrowIfCancellationRequested();
      if (!ReferenceEquals(_content, video) || video.Player == null || video.Disposed) return;
      var active = video.Player;
      var next = candidate = new Media.MediaPlayer();
      var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Exception? failed = null;
      next.MediaOpened += (_, _) => opened.TrySetResult(true);
      next.MediaFailed += (_, e) =>
      {
        failed = new InvalidOperationException("视频播放失败。", e.ErrorException);
        opened.TrySetException(failed);
        if (!video.Disposed && ReferenceEquals(video.Player, next))
        {
          if (original) Fail(video, failed);
          else
          {
            video.ProxyFailed = true;
            video.ProxyReason = "播放副本解码失败，已恢复原片";
            CancelResolutionChange();
            UpdatePlaybackResolution();
          }
        }
      };
      next.MediaEnded += (_, _) =>
      {
        bool warming = ReferenceEquals(candidate, next) && !token.IsCancellationRequested;
        if (video.Disposed || !video.Playing || (!ReferenceEquals(video.Player, next) && !warming)) return;
        try
        {
          next.Position = TimeSpan.Zero;
          next.Play();
          if (ReferenceEquals(video.Player, next)) UpdatePlaybackResolution();
        }
        catch (Exception error) { Fail(video, error); }
      };
      ConfigurePlayer(next, Presentation, allowAudio: false);
      next.Open(new Uri(path, UriKind.Absolute));
      await opened.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
      if (new Size(next.NaturalVideoWidth, next.NaturalVideoHeight) != wanted ||
          (!original && next.HasAudio) || (original && video.SourceHasAudio && !next.HasAudio) ||
          !next.NaturalDuration.HasTimeSpan || !active.NaturalDuration.HasTimeSpan ||
          Math.Abs((next.NaturalDuration.TimeSpan - active.NaturalDuration.TimeSpan).TotalMilliseconds) > 100)
        throw new InvalidDataException("播放副本的尺寸、音轨或时长与原片不符。");

      // Keep the existing picture and sound until the new decoder is producing real
      // frames at the same point of the loop. The second player stays muted until handover.
      next.ScrubbingEnabled = true;
      await SynchronizeAsync(next, () => active, () => failed, recovering, token);
      token.ThrowIfCancellationRequested();
      if (!ReferenceEquals(_content, video) || !ReferenceEquals(video.Player, active) || !video.Playing ||
          video.Disposed || video.Drawing is not Media.VideoDrawing drawing) return;
      next.ScrubbingEnabled = false;
      ConfigurePlayer(next, Presentation, allowAudio: false);
      drawing.Player = next; // The drawing keeps its original coordinate system and all user adjustments.
      var previousLease = video.PlaybackLease;
      video.PlaybackLease = candidateLease;
      candidateLease = null;
      video.Player = next;
      video.DecodedSize = wanted;
      if (original) video.SourceHasAudio |= next.HasAudio;
      candidate = null;
      ClosePlayer(active);
      previousLease?.Dispose();
      ConfigurePlayer(next, Presentation, video.AudioAllowed, _allowAudio && original);
      if (original && !video.ProxyFailed)
      {
        _requestedDecode = Size.Empty;
        UpdatePlaybackResolution();
      }
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
      ArgumentException or NotSupportedException or TimeoutException or System.Runtime.InteropServices.COMException or
      System.Security.SecurityException)
    {
      if (token.IsCancellationRequested || !ReferenceEquals(_content, video) || video.Disposed) return;
      if (wanted == video.SourceSize)
      {
        // If only a promotion failed the currently working decoder can keep playing.
        // An actual failure of that decoder must still reach the host's rollback path.
        if (video.ProxyFailed) Fail(video, error);
        else
        {
          video.ProxyReason = "原片暂未恢复，保留当前静音画面";
          _requestedDecode = Size.Empty;
        }
      }
      else
      {
        video.ProxyFailed = true;
        video.ProxyReason = "播放副本未通过播放校验，已恢复原片";
        if (video.DecodedSize != video.SourceSize) UpdatePlaybackResolution();
      }
    }
    finally
    {
      if (candidate != null) ClosePlayer(candidate);
      candidateLease?.Dispose();
      if (ReferenceEquals(_resolutionChange, change)) _resolutionChange = null;
      change.Dispose();
    }
  }

  // Reapplying a mute change in the desktop host creates a new candidate surface.
  // Match the old clock while the old surface remains visible and the new one muted.
  internal async Task FollowPreviousPlaybackAsync(SharedWallpaperVideo previous, CancellationToken token)
  {
    if (_content is not { Player: { } next, AudioAllowed: false, Playing: true } video ||
        !string.Equals(previous.SourcePath, SourcePath, StringComparison.OrdinalIgnoreCase) ||
        video.SourceSize != previous.Size || !next.NaturalDuration.HasTimeSpan ||
        !previous.CurrentPlayer.NaturalDuration.HasTimeSpan ||
        (next.NaturalDuration.TimeSpan - previous.CurrentPlayer.NaturalDuration.TimeSpan).Duration() > TimeSpan.FromMilliseconds(100))
      return;
    // The managed theme path may be reused for a different video. Compare the
    // private copies only for a mute handover. A direct original is pinned by
    // both read leases throughout this transaction.
    if (previous.CopyPath is { } prior && video.CachePath is { } current)
    {
      if (!await Task.Run(() => SameVideo(prior, current, token), token)) return;
    }
    else if (previous.CopyPath != video.CachePath) return;
    token.ThrowIfCancellationRequested();
    if (video.Failure != null) throw video.Failure;
    next.ScrubbingEnabled = true;
    await SynchronizeAsync(next, () => previous.CurrentPlayer, () => video.Failure, false, token);
    next.ScrubbingEnabled = false;
    ConfigurePlayer(next, Presentation, allowAudio: false);
  }

  private static bool SameVideo(string prior, string current, CancellationToken token)
  {
    SettingsStore.EnsureNoReparsePoints(prior);
    SettingsStore.EnsureNoReparsePoints(current);
    using var left = File.OpenRead(prior);
    using var right = File.OpenRead(current);
    if (left.Length != right.Length || left.Length is <= 0 or > WallpaperVideoEncoder.MaximumBytes) return false;
    var a = new byte[65536];
    var b = new byte[65536];
    int count;
    while ((count = left.Read(a)) > 0)
    {
      token.ThrowIfCancellationRequested();
      right.ReadExactly(b.AsSpan(0, count));
      if (!a.AsSpan(0, count).SequenceEqual(b.AsSpan(0, count))) return false;
    }
    return true;
  }

  private async Task SynchronizeAsync(Media.MediaPlayer next, Func<Media.MediaPlayer> active,
    Func<Exception?> failure, bool recovering, CancellationToken token)
  {
    next.Position = active().Position;
    next.Play();
    var started = Stopwatch.StartNew();
    var preceding = next.Position;
    var lastAdjustment = TimeSpan.Zero;
    var duration = next.NaturalDuration.TimeSpan;
    int advancing = 0;
    bool synchronized = false;
    while (started.Elapsed < TimeSpan.FromSeconds(5))
    {
      await Task.Delay(35, token);
      if (failure() is { } error) throw error;
      var now = next.Position;
      var advance = now - preceding;
      if (advance < -duration / 2) advance += duration;
      if (advance.TotalMilliseconds is > 1 and < 400) advancing++;
      preceding = now;
      // The shortest signed distance across the loop boundary, positive when the new clock lags.
      var lag = active().Position - now;
      if (lag > duration / 2) lag -= duration;
      else if (lag < -duration / 2) lag += duration;
      if (advancing >= 2 && (recovering || lag.Duration() <= TimeSpan.FromMilliseconds(90)))
      { synchronized = true; break; }
      // MP4 seeking may land on an earlier keyframe. Repeated seeks can keep
      // landing on the same keyframe forever. Let the muted standby catch up or
      // slow down; only the requested rate ever becomes audible or visible.
      if (!recovering && advancing >= 2 && started.Elapsed - lastAdjustment >= TimeSpan.FromMilliseconds(180) &&
          lag.Duration() > TimeSpan.FromMilliseconds(90))
      {
        var adjustment = Math.CopySign(Math.Clamp(lag.Duration().TotalSeconds * 2, .3, 2), lag.TotalSeconds);
        var rate = Math.Clamp(active().SpeedRatio + adjustment, .15, 4);
        if (Math.Abs(next.SpeedRatio - rate) > .08) next.SpeedRatio = rate;
        lastAdjustment = started.Elapsed;
      }
    }
    if (!synchronized)
    {
      var mismatch = new InvalidDataException("播放副本尚未与原片同步。");
      mismatch.Data["source-ms"] = (int)active().Position.TotalMilliseconds;
      mismatch.Data["standby-ms"] = (int)next.Position.TotalMilliseconds;
      throw mismatch;
    }
  }

  private static void ClosePlayer(Media.MediaPlayer player)
  {
    try { player.Close(); }
    catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
  }
}
