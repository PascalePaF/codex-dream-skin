using System.Diagnostics;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

internal sealed partial class WallpaperPreviewSurface
{
  private Size _playbackViewport;
  private Size _requestedDecode;
  private CancellationTokenSource? _resolutionChange;
  private bool _lowGpuPlayback;
  private string? _previewPlaybackCache;
  internal bool LowGpuPlayback => _lowGpuPlayback;

  internal void SetLowGpuPlayback(bool enabled)
  {
    if (_lowGpuPlayback == enabled) return;
    _lowGpuPlayback = enabled;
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

  internal bool PlaybackCanBeSilenced => Presentation.IsMuted || _content?.Player?.HasAudio == false;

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
        !video.Playing || video.Disposed || video.Failure != null) return;
    var wanted = video.ProxyFailed || video.Player.HasAudio ? video.SourceSize :
      WallpaperPlaybackSizing.Choose(video.SourceSize, _playbackViewport, Presentation, _lowGpuPlayback);
    if (wanted == _requestedDecode) return;
    CancelResolutionChange();
    _requestedDecode = wanted;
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
      if (!original)
      {
        // A drag across monitor boundaries should not create a separate job at each resize.
        await Task.Delay(500, token);
        path = await WallpaperPlaybackProxy.GetOrCreateAsync(_previewPlaybackCache ?? _cacheRoot, path, video.SourceSize, wanted, token);
        if (path == null)
        {
          if (video.DecodedSize.Width < wanted.Width || video.DecodedSize.Height < wanted.Height)
          {
            // Keep full detail when the revised window needs a larger proxy that could not be created.
            video.ProxyFailed = true;
            UpdatePlaybackResolution();
          }
          return;
        }
        SettingsStore.EnsureNoReparsePoints(path);
        candidateLease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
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
          !next.NaturalDuration.HasTimeSpan || !active.NaturalDuration.HasTimeSpan ||
          Math.Abs((next.NaturalDuration.TimeSpan - active.NaturalDuration.TimeSpan).TotalMilliseconds) > 100)
        throw new InvalidDataException("播放副本的画面尺寸或时长与原片不符。");

      // Keep the existing picture and sound until the new decoder is producing real
      // frames at the same point of the loop. The second player stays muted until handover.
      next.ScrubbingEnabled = true;
      next.Position = active.Position;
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
        if (failed != null) throw failed;
        var now = next.Position;
        var advance = now - preceding;
        if (advance < -duration / 2) advance += duration;
        if (advance.TotalMilliseconds is > 1 and < 400) advancing++;
        preceding = now;
        // The shortest signed distance across the loop boundary, positive when the new clock lags.
        var lag = active.Position - now;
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
          var rate = Math.Clamp(Presentation.PlaybackSpeed + adjustment, .15, 4);
          if (Math.Abs(next.SpeedRatio - rate) > .08) next.SpeedRatio = rate;
          lastAdjustment = started.Elapsed;
        }
      }
      if (!synchronized)
      {
        var mismatch = new InvalidDataException("播放副本尚未与原片同步。");
        mismatch.Data["source-ms"] = (int)active.Position.TotalMilliseconds;
        mismatch.Data["standby-ms"] = (int)next.Position.TotalMilliseconds;
        throw mismatch;
      }
      token.ThrowIfCancellationRequested();
      if (!ReferenceEquals(_content, video) || !ReferenceEquals(video.Player, active) || !video.Playing ||
          video.Disposed || video.Drawing is not Media.VideoDrawing drawing) return;
      active.IsMuted = true;
      next.ScrubbingEnabled = false;
      ConfigurePlayer(next, Presentation, video.AudioAllowed, _allowAudio);
      drawing.Player = next; // The drawing keeps its original coordinate system and all user adjustments.
      var previousLease = video.PlaybackLease;
      video.PlaybackLease = candidateLease;
      candidateLease = null;
      video.Player = next;
      video.DecodedSize = wanted;
      candidate = null;
      ClosePlayer(active);
      previousLease?.Dispose();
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
        else _requestedDecode = Size.Empty;
      }
      else
      {
        video.ProxyFailed = true;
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

  private static void ClosePlayer(Media.MediaPlayer player)
  {
    try { player.Close(); }
    catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
  }
}
