using Wpf = System.Windows;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal readonly record struct WallpaperSample(Media.Color Primary, Media.Color? Secondary, double Lightness)
{
  internal static readonly Media.Color Neutral = Media.Color.FromRgb(102, 202, 190);

  // Single-color callers have no supporting hue. Keep their original tone.
  public static implicit operator WallpaperSample(Media.Color color) =>
    new(color, null, Luma(color.R, color.G, color.B));

  internal static double Luma(byte r, byte g, byte b) => (.2126 * r + .7152 * g + .0722 * b) / 255;

  internal static double HueDistance(double a, double b)
  {
    double diff = Math.Abs(a - b) % 360;
    return Math.Min(diff, 360 - diff);
  }
}

// A movie can open on a black frame. Use the existing status refresh to
// sample the active surface again without a new timer or a second decoder.
// A very dark still (or a permanently black movie) gets a stable fallback.
internal sealed class WallpaperFrameProbe
{
  private long _generation = -1, _started, _next;
  internal bool CanSample(long generation, long now) => generation != _generation || now >= _next;

  internal bool WaitForPicture(long generation, long now, bool video, WallpaperSample sample)
  {
    if (!video || sample.Lightness >= .012) return false;
    if (_generation != generation) { _generation = generation; _started = now; }
    if (now - _started >= 30000) return false;
    _next = now + 2000;
    return true;
  }
}

internal static class WallpaperSwatch
{
  internal static Media.Color AccentFor(Media.Visual media) => SampleFor(media).Primary;

  // A tiny color swatch from our own ready media, once per attachment. No
  // second player, full-frame bitmap, desktop capture, history or file writes.
  internal static WallpaperSample SampleFor(Media.Visual media)
  {
    const int edge = 32;
    var drawing = new Media.DrawingVisual();
    using (var dc = drawing.RenderOpen())
      dc.DrawRectangle(new Media.VisualBrush(media) { AutoLayoutContent = false, Stretch = Media.Stretch.Fill }, null,
        new Wpf.Rect(0, 0, edge, edge));
    var bitmap = new Imaging.RenderTargetBitmap(edge, edge, 96, 96, Media.PixelFormats.Pbgra32);
    bitmap.Render(drawing);
    var pixels = new byte[edge * edge * 4];
    bitmap.CopyPixels(pixels, edge * 4, 0);
    return SamplePixels(pixels);
  }

  private struct HueBand
  {
    internal int Count;
    internal double Weight;
    private double _red, _green, _blue;

    internal void Add(Color color, double weight)
    {
      Count++;
      Weight += weight;
      _red += color.R * weight;
      _green += color.G * weight;
      _blue += color.B * weight;
    }

    internal readonly Color Average => Color.FromArgb((int)Math.Round(_red / Weight),
      (int)Math.Round(_green / Weight), (int)Math.Round(_blue / Weight));
  }

  internal static WallpaperSample SamplePixels(ReadOnlySpan<byte> pixels)
  {
    const int count = 24;
    Span<HueBand> bands = stackalloc HueBand[count];
    bands.Clear();
    double luma = 0;
    int area = 0;
    for (int i = 0; i + 3 < pixels.Length; i += 4)
    {
      int alpha = pixels[i + 3];
      if (alpha < 200) continue;
      int Channel(byte p) => Math.Min(255, (255 * p + alpha / 2) / alpha);
      var c = Color.FromArgb(Channel(pixels[i + 2]), Channel(pixels[i + 1]), Channel(pixels[i]));
      area++;
      luma += WallpaperSample.Luma(c.R, c.G, c.B);

      // Count neutral shadows and highlights in the scene tone. They have
      // no stable hue, even when a near-white pixel has high HSL saturation.
      int chroma = Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));
      if (chroma < 16 || c.GetBrightness() is < .06f or > .94f) continue;
      int bin = (int)(c.GetHue() / 15 + .5) % count;
      double score = .45 + .55 * chroma / 255;
      // Overlapping bands let a hue straddle a bin boundary, including red at 0°.
      bands[bin].Add(c, score);
      bands[(bin + 1) % count].Add(c, score * .75);
      bands[(bin + count - 1) % count].Add(c, score * .75);
    }

    // Reject small, highly saturated glints before selecting either role.
    double tone = area == 0 ? .5 : Math.Clamp(luma / area, 0, 1);
    var primary = Pick(bands, area * .04, null);
    var secondary = primary.HasValue ? Pick(bands, area * .06, primary) : null;
    return new(primary ?? WallpaperSample.Neutral, secondary, tone);
  }

  private static Media.Color? Pick(ReadOnlySpan<HueBand> bands, double minArea, Media.Color? primary)
  {
    double best = 0;
    Media.Color? result = null;
    foreach (var band in bands)
    {
      if (band.Weight <= best || band.Count < minArea) continue;
      var c = band.Average;
      if (primary is { } p && WallpaperSample.HueDistance(c.GetHue(), Color.FromArgb(p.R, p.G, p.B).GetHue()) < 45)
        continue;
      best = band.Weight;
      result = Media.Color.FromRgb(c.R, c.G, c.B);
    }
    return result;
  }
}
