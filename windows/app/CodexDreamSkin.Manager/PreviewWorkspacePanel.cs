using Wpf = System.Windows;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// The first child is the interactive artboard. Its following siblings are the
// controls below it. Give the artboard only the space its source can fill.
public sealed class PreviewWorkspacePanel : System.Windows.Controls.Panel
{
  private System.Drawing.Size _referencePixels;

  internal System.Drawing.Size ReferencePixels
  {
    get => _referencePixels;
    set
    {
      if (value == _referencePixels) return;
      _referencePixels = value;
      InvalidateMeasure();
    }
  }

  protected override Wpf.Size MeasureOverride(Wpf.Size availableSize)
  {
    if (InternalChildren.Count == 0) return default;
    double controlsHeight = 0, controlsWidth = 0;
    for (var i = 1; i < InternalChildren.Count; i++)
    {
      var child = InternalChildren[i];
      child.Measure(new Wpf.Size(availableSize.Width, double.PositiveInfinity));
      controlsHeight += child.DesiredSize.Height;
      controlsWidth = Math.Max(controlsWidth, child.DesiredSize.Width);
    }
    var width = double.IsFinite(availableSize.Width) ? availableSize.Width : Math.Max(controlsWidth, _referencePixels.Width);
    var height = double.IsFinite(availableSize.Height) ? Math.Max(0, availableSize.Height - controlsHeight) : _referencePixels.Height;
    var frame = ArtboardSize(new Wpf.Size(width, height));
    InternalChildren[0].Measure(frame);
    return new Wpf.Size(width, frame.Height + controlsHeight);
  }

  protected override Wpf.Size ArrangeOverride(Wpf.Size finalSize)
  {
    if (InternalChildren.Count == 0) return finalSize;
    var availableHeight = finalSize.Height;
    for (var i = 1; i < InternalChildren.Count; i++) availableHeight -= InternalChildren[i].DesiredSize.Height;
    var frame = ArtboardSize(new Wpf.Size(finalSize.Width, Math.Max(0, availableHeight)));
    InternalChildren[0].Arrange(new Wpf.Rect((finalSize.Width - frame.Width) / 2, 0, frame.Width, frame.Height));
    var top = frame.Height;
    for (var i = 1; i < InternalChildren.Count; i++)
    {
      var child = InternalChildren[i];
      child.Arrange(new Wpf.Rect(0, top, finalSize.Width, child.DesiredSize.Height));
      top += child.DesiredSize.Height;
    }
    return finalSize;
  }

  private Wpf.Size ArtboardSize(Wpf.Size available)
  {
    if (_referencePixels.Width <= 0 || _referencePixels.Height <= 0) return available;
    var dpi = Media.VisualTreeHelper.GetDpi(this);
    var scale = Math.Min(available.Width * dpi.DpiScaleX / _referencePixels.Width,
      available.Height * dpi.DpiScaleY / _referencePixels.Height);
    return new Wpf.Size(_referencePixels.Width * scale / dpi.DpiScaleX, _referencePixels.Height * scale / dpi.DpiScaleY);
  }
}
