using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

// A committed wallpaper can spend minutes fully covered. Its predecessor
// remains available for late decode failures. Neither needs a running decoder
// during a long hold. Retain a full decoded frame and the validated leases.
internal sealed partial class WallpaperPreviewSurface
{
  internal sealed class PreviewUsers { internal int Count; }
  private DispatcherTimer? _standbyTimer;
  private CancellationTokenSource? _wake;
  private bool _standbyAttempted;
  internal Task WakeCompleted { get; private set; } = Task.CompletedTask;
  internal bool StandbyScheduled => _standbyTimer != null;

  internal void ScheduleStandby(bool fallback)
  {
    if (_disposed || _standbyAttempted || _standbyTimer != null || _wake != null ||
        _content is not { Player: not null, Playing: false, Failure: null, ValidatedVideoPath: not null }) return;
    _standbyTimer = new DispatcherTimer(DispatcherPriority.Background)
      { Interval = TimeSpan.FromSeconds(fallback ? 12 : 45) };
    _standbyTimer.Tick += HoldElapsed;
    _standbyTimer.Start();
  }

  private void HoldElapsed(object? sender, EventArgs args)
  {
    if (!ReferenceEquals(sender, _standbyTimer)) return;
    StopStandbyTimer();
    _standbyAttempted = true;
    TryReleasePausedDecoder();
  }

  private void StopStandbyTimer()
  {
    _standbyAttempted = false;
    if (_standbyTimer == null) return;
    _standbyTimer.Stop();
    _standbyTimer.Tick -= HoldElapsed;
    _standbyTimer = null;
  }

  private void CancelStandby()
  {
    StopStandbyTimer();
    var wake = _wake;
    _wake = null;
    wake?.Cancel();
  }

  internal bool TryReleasePausedDecoder()
  {
    VerifyAccess();
    if (_content is not { Playing: false, Failure: null, Disposed: false, Player: { } player,
        Drawing: Media.VideoDrawing drawing, ValidatedVideoPath: { } path } video ||
        video.Users.Count != 0 || _wake != null || _loading != null || _resolutionChange != null) return false;
    var size = video.DecodedSize;
    // Do not downsample a large paused image. Keep the current player if
    // making an exact snapshot would require more than one UHD-sized buffer.
    if (size.Width < 1 || size.Height < 1 || (long)size.Width * size.Height > 4096L * 2160) return false;
    FileStream? lease = null;
    try
    {
      if (!player.NaturalDuration.HasTimeSpan || player.NaturalDuration.TimeSpan <= TimeSpan.Zero) return false;
      SettingsStore.EnsureNoReparsePoints(path);
      if (video.OriginalLease == null)
      {
        if (video.CachePath != path) return false;
        lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      }
      var position = player.Position;
      var visual = new Media.DrawingVisual();
      using (var dc = visual.RenderOpen())
      {
        dc.PushTransform(new Media.ScaleTransform((double)size.Width / video.SourceSize.Width,
          (double)size.Height / video.SourceSize.Height));
        dc.DrawDrawing(drawing);
        dc.Pop();
      }
      var frame = new Imaging.RenderTargetBitmap(size.Width, size.Height, 96, 96, Media.PixelFormats.Pbgra32);
      frame.Render(visual);
      if (!HasVideoPixels(frame)) return false;
      frame.Freeze();
      var frozen = new Media.ImageDrawing(frame, drawing.Rect);
      // Keep the wrapper mutable so MediaContent.Dispose can detach the frozen bitmap.
      StopStandbyTimer();
      StopBorderProbe();
      video.OriginalLease ??= lease;
      lease = null;
      video.RestorePosition = position;
      video.Dormant = true;
      video.Player = null;
      video.Drawing = frozen;
      _visual.SetSource(frozen, video.SourceSize);
      _visual.Borders = video.Borders.GetValueOrDefault();
      drawing.Player = null;
      ClosePlayer(player);
      return true;
    }
    catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or
      UnauthorizedAccessException or NotSupportedException or System.Runtime.InteropServices.COMException or
      System.Security.SecurityException)
    {
      // Holding the existing decoder is preferable to clearing the wallpaper.
      return false;
    }
    finally { lease?.Dispose(); }
  }

  private void Wake(MediaContent held)
  {
    var wake = _wake = new CancellationTokenSource();
    WakeCompleted = ResumeDecoderAsync(held, wake);
  }

  private async Task ResumeDecoderAsync(MediaContent held, CancellationTokenSource wake)
  {
    var token = wake.Token;
    MediaContent? next = null;
    try
    {
      var copy = held.PlaybackLease is { } lease && !held.ProxyFailed &&
        (!held.SourceHasAudio || CanUseMutedAudio(held))
        ? new WallpaperPlaybackProxy.Cached(lease, held.SourceSize, held.DecodedSize, held.Timing, held.SourceHasAudio)
        : null;
      // Validate first-frame progress with a muted candidate. Neither a late
      // completion nor a failed proxy can replace the still with a black frame.
      for (;;)
      {
        token.ThrowIfCancellationRequested();
        var path = copy?.Lease.Name ?? held.ValidatedVideoPath!;
        next = new MediaContent { HighMemoryDecode = held.HighMemoryDecode, ProxyFailed = held.ProxyFailed,
          ProxyReason = held.ProxyReason, Borders = held.Borders };
        try
        {
          SettingsStore.EnsureNoReparsePoints(path);
          await OpenVideoAsync(next, path, copy, token);
          if (next.SourceSize != held.SourceSize) throw new InvalidDataException("视频恢复后的尺寸发生变化。");
          var player = next.Player!;
          if (held.RestorePosition is { } at && at > TimeSpan.Zero && player.NaturalDuration.HasTimeSpan &&
              at < player.NaturalDuration.TimeSpan) player.Position = at;
          await ConfirmPlaybackAsync(next, token);
          token.ThrowIfCancellationRequested();
          if (next.Failure != null) throw next.Failure;
          if (copy != null && held.SourceHasAudio && !CanUseMutedAudio(held))
          {
            next.Dispose(); next = null; copy = null;
            continue;
          }
          break;
        }
        catch (Exception error) when (copy != null && error is not OperationCanceledException and not OutOfMemoryException)
        {
          next?.Dispose(); next = null; copy = null;
          held.ProxyFailed = true;
          held.ProxyReason = "恢复时无法播放副本，已回到原片";
        }
      }
      if (_disposed || held.Disposed || !ReferenceEquals(held, _content) || !ReferenceEquals(_wake, wake)) return;
      next.CachePath = held.CachePath;
      held.CachePath = null;
      next.ValidatedVideoPath = held.ValidatedVideoPath;
      next.OriginalLease = held.OriginalLease;
      held.OriginalLease = null;
      if (copy != null) { next.PlaybackLease = held.PlaybackLease; held.PlaybackLease = null; }
      var active = _content = next;
      next = null;
      _wake = null;
      try
      {
        _visual.SetSource(active.Drawing, active.SourceSize);
        _visual.Borders = active.Borders.GetValueOrDefault();
        Play();
        NotifyFramingChanged();
      }
      catch (Exception error) when (error is not OutOfMemoryException)
      { Fail(active, new WallpaperVideoException("无法显示恢复后的视频。", error)); }
      finally { held.Dispose(); }
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      if (!token.IsCancellationRequested && ReferenceEquals(_wake, wake) && ReferenceEquals(_content, held))
        Fail(held, new WallpaperVideoException("视频无法从暂停位置恢复。", error));
    }
    finally
    {
      if (ReferenceEquals(_wake, wake)) _wake = null;
      next?.Dispose();
      wake.Dispose();
    }
  }
}
