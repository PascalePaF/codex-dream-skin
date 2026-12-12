using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace CodexDreamSkin.Manager;

// WPF Border rounds its own paint, but ClipToBounds leaves child images square.
// Clip once per size change, without an opacity mask or an extra render surface.
public sealed class ArtworkFrame : Border
{
  protected override void OnRenderSizeChanged(SizeChangedInfo change)
  {
    base.OnRenderSizeChanged(change);
    var clip = new RectangleGeometry(new Rect(change.NewSize), CornerRadius.TopLeft, CornerRadius.TopLeft);
    clip.Freeze();
    Clip = clip;
  }
}

public sealed class ArtworkCaption : IValueConverter
{
  public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
  {
    if (value is not WallpaperItem item) return string.Empty;
    if (item.ProjectType is not null) return item.TypeLabel;
    if (item.Kind != WallpaperKind.Scene) return $"{item.TypeLabel}  ·  {item.SizeLabel}";
    var source = item.WallpaperEngineReference;
    var kind = source?.RenderedVideoPath is not null ? "静态与动态" : "场景静态图";
    return source is { RenderedWidth: > 0, RenderedHeight: > 0 }
      ? $"{kind}  ·  {source.RenderedWidth} × {source.RenderedHeight}"
      : "场景封面  ·  待生成";
  }

  public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
    System.Windows.Data.Binding.DoNothing;
}
