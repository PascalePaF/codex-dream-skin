using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  private sealed record PreviewRequest(WallpaperCard Card, long Revision, WallpaperMediaMode Mode, ImageSource? Cover, MediaPlayer? SharedPlayer)
  {
    internal bool Matches(WallpaperCard? other, WallpaperMediaMode mode) =>
      ReferenceEquals(Card, other) && Revision == Card.ThumbnailRevision && Mode == mode;
  }
  private PreviewRequest? _requestedPreview;
  private bool _previewHidden;
  private bool _releasedWhileCovered;
  private long? _coveredSince;
  private readonly DispatcherTimer _previewSizeDelay = new() { Interval = TimeSpan.FromMilliseconds(200) };

  private SharedWallpaperVideo? CompatiblePreviewVideo(WallpaperCard card)
  {
    var video = _viewModel.VideoForPreview(card);
    if (video != null && video.DecodedSize != video.Size)
    {
      var view = _expandedPreview ? ExpandedPreviewHost : SmallPreviewHost;
      var dpi = VisualTreeHelper.GetDpi(view);
      var visible = _expandedPreview ? _previewSurface.CanvasRegion : Rect.Empty;
      var viewport = new System.Drawing.Size(
        (int)Math.Ceiling(view.ActualWidth * dpi.DpiScaleX / (visible.IsEmpty ? 1 : visible.Width)),
        (int)Math.Ceiling(view.ActualHeight * dpi.DpiScaleY / (visible.IsEmpty ? 1 : visible.Height)));
      var borders = video.ReadBorders?.Invoke() ?? default;
      var needed = _previewSurface.LowGpuPlayback
        ? WallpaperPlaybackSizing.Choose(video.Size, viewport, _viewModel.DraftPresentation, lowGpu: true, borders: borders)
        : WallpaperPlaybackSizing.Required(video.Size, viewport, _viewModel.DraftPresentation, borders);
      if (needed.Width > video.DecodedSize.Width || needed.Height > video.DecodedSize.Height) return null;
    }
    // A preview with an established independent timeline keeps its current frame and speed.
    return video is not null && (!ReferenceEquals(_requestedPreview?.Card, card) || _previewSurface.CanFollowClock(video)) ? video : null;
  }

  private void InitializePreviewResources()
  {
    _previewSurface.UsePreviewPlaybackViewport(_viewModel.CacheDirectory);
    _previewSurface.FramingChanged += OnFramingChanged;
    UpdateCompactViewport();
    SmallPreviewHost.SizeChanged += (_, _) => SchedulePreviewSize();
    _previewSizeDelay.Tick += (_, _) => { _previewSizeDelay.Stop(); UpdatePreview(); };
    Activated += (_, _) => UpdatePreviewPlayback();
    Deactivated += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(UpdatePreviewPlayback));
  }

  private void SchedulePreviewSize()
  {
    if (_disposed || _expandedPreview || _previewHidden || _requestedPreview is null) return;
    var bounds = CompactPreviewBounds();
    if (_previewSurface.CompactImageBounds == bounds) return;
    _previewSizeDelay.Stop();
    _previewSizeDelay.Start();
  }

  private System.Drawing.Size CompactPreviewBounds()
  {
    var presentation = _viewModel.DraftPresentation;
    if (_expandedPreview || presentation.Fit is WallpaperFitMode.Center or WallpaperFitMode.Tile) return System.Drawing.Size.Empty;
    var dpi = VisualTreeHelper.GetDpi(SmallPreviewHost);
    var zoom = Math.Max(1, presentation.ZoomPercent / 100d);
    // A narrow cutout needs more samples. Keep the thumbnail budget bounded
    // even when the original has been reduced to a tenth on both axes.
    if (presentation.HasManualCrop)
      zoom *= Math.Min(2.5, 100d / (100 - Math.Max(presentation.CropLeftPercent + presentation.CropRightPercent,
        presentation.CropTopPercent + presentation.CropBottomPercent)));
    // Round up. Minor layout shifts and slider adjustments can reuse the same decoded image.
    int Bucket(double pixels) => Math.Clamp((int)Math.Ceiling(pixels * zoom / 256) * 256, 256, 4096);
    return new(Bucket((SmallPreviewHost.ActualWidth > 0 ? SmallPreviewHost.ActualWidth : 480) * dpi.DpiScaleX),
      Bucket((SmallPreviewHost.ActualHeight > 0 ? SmallPreviewHost.ActualHeight : 270) * dpi.DpiScaleY));
  }

  private void ReleaseManagerPreview(bool retainStill = false)
  {
    _previewSizeDelay.Stop();
    _previewRequest++;
    _previewCancellation?.Cancel();
    _previewCancellation = null;
    if (retainStill && _requestedPreview is { } request && request.Matches(_viewModel.SelectedWallpaper, _viewModel.DraftPresentation.MediaMode))
    {
      // Retain the card's identity, never its borrowed decoder. A still is
      // immediately paintable but does not satisfy a request for ready media.
      _requestedPreview = request with { Cover = null, SharedPlayer = null };
      _previewSurface.SuspendToStill(request.Card.Thumbnail);
    }
    else
    {
      _requestedPreview = null;
      _previewSurface.CloseMedia();
    }
    ShowPlaybackDetails(null);
  }

  private WallpaperPlaybackDiagnostics? _shownPlayback;
  private void ShowPlaybackDetails(WallpaperPlaybackDiagnostics? info)
  {
    if (_shownPlayback == info) return;
    _shownPlayback = info;
    var (title, detail) = DescribePlayback(info);
    foreach (var label in new[] { PlaybackDetail, ExpandedPlaybackDetail })
    {
      label.Text = title;
      label.ToolTip = detail;
      label.Visibility = title.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
  }

  internal static (string Title, string Detail) DescribePlayback(WallpaperPlaybackDiagnostics? info)
  {
    if (info is null || info.DecodedSize.IsEmpty) return ("", "");
    static string Pixels(System.Drawing.Size size) => $"{size.Width} × {size.Height}";
    var target = info.IsShared ? "壁纸" : "预览";
    var current = (info.IsProxy ? "节能 " : "原片 ") + Pixels(info.DecodedSize);
    var note = info.IsPreparing ? "正在准备 " + Pixels(info.TargetSize) : info.Reason;
    var title = target + " · " + current;
    if (!string.IsNullOrWhiteSpace(note)) title += " · " + note;
    return (title, $"原始尺寸 {Pixels(info.SourceSize)}\n{title}" + (info.IsShared ? "\n与正在应用的壁纸共用播放器" : "\n此处仅表示预览的解码尺寸"));
  }

  private bool PreviewCovered()
  {
    if (IsActive || _editorWindow?.IsActive == true || !IsVisible || PresentationSource.FromVisual(this) is not HwndSource source) return false;
    var view = _expandedPreview ? ExpandedPreviewHost : SmallPreviewHost;
    if (!view.IsVisible || view.ActualWidth <= 0 || view.ActualHeight <= 0) return false;
    var tl = view.PointToScreen(new System.Windows.Point());
    var br = view.PointToScreen(new System.Windows.Point(view.ActualWidth, view.ActualHeight));
    return AutomaticPausePolicy.ForegroundCovers(source.Handle, System.Drawing.Rectangle.FromLTRB(
      (int)Math.Floor(tl.X), (int)Math.Floor(tl.Y), (int)Math.Ceiling(br.X), (int)Math.Ceiling(br.Y)));
  }

  private void UpdatePreviewPlayback()
  {
    if (_disposed || _previewHidden || _viewModel.IsSettingsPage) return;
    var covered = PreviewCovered();
    if (!covered)
    {
      _coveredSince = null;
      if (_releasedWhileCovered) { _releasedWhileCovered = false; UpdatePreview(); }
    }
    else if (_releasedWhileCovered) return;
    else if (_previewSurface.HasVideo)
    {
      _coveredSince ??= Environment.TickCount64;
      if (Environment.TickCount64 - _coveredSince >= 8000)
      {
        _releasedWhileCovered = true;
        ReleaseManagerPreview(retainStill: true);
        return;
      }
    }
    if (IsVisible && _requestedPreview is { } request && !ReferenceEquals(request.SharedPlayer, CompatiblePreviewVideo(request.Card)?.Player))
      UpdatePreview();
    ShowPlaybackDetails(_previewSurface.IsReady ? _previewSurface.PlaybackDiagnostics : null);
    // A failed preview can still display its cover. Don't try to play that
    // cover on every timer tick and overwrite a more useful Apply error.
    if (!_previewSurface.IsReady || _previewSurface.LastFailure is not null) return;
    try
    {
      if (!IsVisible || WindowState == WindowState.Minimized || _viewModel.IsSettingsPage || covered) _previewSurface.Pause();
      else _previewSurface.Play();
    }
    catch (Exception error) { _viewModel.ReportError(error); }
  }
}
