namespace CodexDreamSkin.Manager;

// Manual insets are always percentages of the uncropped original. The source
// rectangle is shared by stills, video and decoder sizing, even for a proxy.
internal static class WallpaperFraming
{
  internal static bool HasManualCrop(WallpaperPresentation presentation) => presentation.HasManualCrop;

  internal static Rectangle Artwork(Size source, WallpaperPresentation presentation, WallpaperBorders borders = default)
  {
    if (!HasManualCrop(presentation)) return borders.Artwork(source, presentation.Fit);
    if (source.Width < 1 || source.Height < 1) return Rectangle.Empty;
    presentation.Validate();
    static int Inset(int extent, double percent) =>
      (int)Math.Round(extent * (percent / 100d), MidpointRounding.AwayFromZero);
    // Opposing rounded cuts can touch on a two-pixel input.
    var x = Math.Min(source.Width - 1, Inset(source.Width, presentation.CropLeftPercent));
    var y = Math.Min(source.Height - 1, Inset(source.Height, presentation.CropTopPercent));
    return Rectangle.FromLTRB(x, y, Math.Max(x + 1, source.Width - Inset(source.Width, presentation.CropRightPercent)),
      Math.Max(y + 1, source.Height - Inset(source.Height, presentation.CropBottomPercent)));
  }

  internal static (string Caption, string Details) Describe(Size source, WallpaperPresentation presentation,
    WallpaperBorders? measured)
  {
    var manual = HasManualCrop(presentation);
    if (source.Width < 1 || source.Height < 1 || (!manual && !WallpaperBorders.Enabled(presentation.Fit))) return ("", "");
    const string edit = "高级 → 适配与裁切";
    if (!manual && measured is null) return ("正在识别黑边", "等待有效画面，检测期间保留原画幅。");
    var area = Artwork(source, presentation, measured.GetValueOrDefault());
    if (!manual && area.Size == source) return ("未检出稳定黑边", $"已保留完整原图，可在{edit}中手动调整。");
    var caption = manual ? "手动裁切" : "自动去边";
    return ($"{caption} · {area.Width} × {area.Height}",
      $"素材 {source.Width} × {source.Height} 像素 · 适配窗口前\n" +
      $"左 {area.Left}　右 {source.Width - area.Right}　上 {area.Top}　下 {source.Height - area.Bottom} 像素\n" +
      (manual ? $"手动值优先。在{edit}中重置可取消手动裁切。" : $"在{edit}中可微调四边。"));
  }
}

internal sealed partial class WallpaperPreviewSurface
{
  internal event EventHandler? FramingChanged;
  internal WallpaperBorders? MeasuredBorders => _content?.Borders;
  private void NotifyFramingChanged() => FramingChanged?.Invoke(this, EventArgs.Empty);
}

public partial class ManagerWindow
{
  private Size ClientViewport => _viewModel.PlaybackViewport is { Width: > 0 and <= 32768,
    Height: > 0 and <= 32768 } size ? size : Size.Empty;

  private void UpdateCompactViewport()
  {
    if (_expandedPreview || _disposed) return;
    CompactPreviewAspect.ReferencePixels = ClientViewport;
    _previewSurface.ReferencePixelSize = ClientViewport;
  }

  private void OnFramingChanged(object? sender, EventArgs args)
  {
    if (_disposed) return;
    var (caption, details) = WallpaperFraming.Describe(
      _previewSurface.IsReady ? _previewSurface.SourcePixelSize : Size.Empty,
      _previewSurface.Presentation, _previewSurface.MeasuredBorders);
    if (FramingHint.Text == caption && Equals(FramingHint.ToolTip, details)) return;
    foreach (var label in new[] { FramingHint, ExpandedFramingHint })
    {
      label.Text = caption;
      label.ToolTip = details;
      label.Visibility = caption.Length > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    }
  }
}
