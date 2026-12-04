using System.Drawing;

namespace CodexDreamSkin.Manager;

// All coordinates are physical client pixels. ImageBounds is the full wallpaper surface,
// while VisibleBounds and SourceCrop are the pair of integer rectangles accepted by DWM.
internal readonly record struct PreviewCanvasLayout(RectangleF ImageBounds, Rectangle VisibleBounds, Rectangle SourceCrop);

internal sealed class PreviewCanvasViewport
{
  internal const double MinimumZoom = 1, MaximumZoom = 8;
  private double _centerX = .5, _centerY = .5;
  private Rectangle _viewport;
  private Size _source;
  private PreviewCanvasLayout _layout;
  internal double Zoom { get; private set; } = MinimumZoom;

  internal void Reset()
  {
    Zoom = MinimumZoom;
    _centerX = _centerY = .5;
    Layout(_viewport, _source);
  }

  internal bool ZoomAt(double factor, PointF anchor)
  {
    if (!double.IsFinite(factor) || factor <= 0 || !float.IsFinite(anchor.X) || !float.IsFinite(anchor.Y)) return false;
    var next = Math.Clamp(Zoom * factor, MinimumZoom, MaximumZoom);
    if (next == Zoom) return false;
    var image = _layout.ImageBounds;
    Zoom = next;
    if (next == MinimumZoom) { Reset(); return true; }
    if (image.Width <= 0 || image.Height <= 0) return true;
    var x = Math.Clamp((double)anchor.X, _viewport.Left, _viewport.Right);
    var y = Math.Clamp((double)anchor.Y, _viewport.Top, _viewport.Bottom);
    var scale = FitScale(_viewport, _source) * next;
    _centerX = Math.Clamp((x - image.Left) / image.Width, 0, 1) + (_viewport.Left + _viewport.Width * .5 - x) / (_source.Width * scale);
    _centerY = Math.Clamp((y - image.Top) / image.Height, 0, 1) + (_viewport.Top + _viewport.Height * .5 - y) / (_source.Height * scale);
    Layout(_viewport, _source);
    return true;
  }

  internal bool PanBy(double dx, double dy)
  {
    var image = _layout.ImageBounds;
    if (image.Width <= 0 || image.Height <= 0 || !double.IsFinite(dx) || !double.IsFinite(dy)) return false;
    _centerX -= dx / image.Width;
    _centerY -= dy / image.Height;
    return Layout(_viewport, _source).ImageBounds != image;
  }

  internal PreviewCanvasLayout Layout(Rectangle viewport, Size source)
  {
    _viewport = viewport; _source = source;
    if (viewport.Width < 1 || viewport.Height < 1 || source.Width < 1 || source.Height < 1) return _layout = default;
    var scale = FitScale(viewport, source) * Zoom;
    var horizontal = PlaceAxis(viewport.Left, viewport.Width, source.Width, scale, ref _centerX);
    var vertical = PlaceAxis(viewport.Top, viewport.Height, source.Height, scale, ref _centerY);
    return _layout = new PreviewCanvasLayout(
      new RectangleF(horizontal.ImageStart, vertical.ImageStart, horizontal.ImageLength, vertical.ImageLength),
      new Rectangle(horizontal.DestinationStart, vertical.DestinationStart, horizontal.DestinationLength, vertical.DestinationLength),
      new Rectangle(horizontal.SourceStart, vertical.SourceStart, horizontal.SourceLength, vertical.SourceLength));
  }

  private static double FitScale(Rectangle viewport, Size source) =>
    Math.Min(viewport.Width / (double)source.Width, viewport.Height / (double)source.Height);

  private readonly record struct Axis(float ImageStart, float ImageLength, int DestinationStart, int DestinationLength, int SourceStart, int SourceLength);

  private static Axis PlaceAxis(int origin, int viewport, int source, double scale, ref double center)
  {
    var extent = Math.Max(1, Math.Round(source * scale));
    if (extent <= viewport)
    {
      center = .5;
      var length = (int)extent;
      var start = origin + (viewport - length) / 2;
      return new Axis(start, length, start, length, 0, source);
    }
    // DWM takes whole source pixels. Derive the wallpaper transform back from the
    // same final rectangles so that both layers agree even at a fractional zoom/DPI.
    var span = Math.Clamp((int)Math.Round(viewport / extent * source), 1, source);
    var half = span / (2d * source);
    center = Math.Clamp(center, half, 1 - half);
    var first = Math.Clamp((int)Math.Round(center * source - span * .5), 0, source - span);
    var actualScale = viewport / (double)span;
    return new Axis((float)(origin - first * actualScale), (float)(source * actualScale), origin, viewport, first, span);
  }
}
