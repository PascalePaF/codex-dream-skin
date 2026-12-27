using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Insets in a small, normalized sample of the media. The sample is discarded
// immediately. Neither the official window nor any UI overlays are drawn here.
internal readonly record struct WallpaperBorders(int Left, int Right, int Top, int Bottom)
{
  internal const int Side = 128;
  internal WallpaperBorders(int x, int y) : this(x, x, y, y) { }
  internal int X => Math.Min(Left, Right);
  internal int Y => Math.Min(Top, Bottom);

  internal static bool Enabled(WallpaperFitMode mode) =>
    mode is WallpaperFitMode.SmartFill or WallpaperFitMode.MirrorFit;

  internal Rectangle Artwork(Size source, WallpaperFitMode mode)
  {
    if (this == default || !Enabled(mode) || source.Width < 1 || source.Height < 1)
      return new Rectangle(Point.Empty, source);
    static int Inset(int length, int border) =>
      Math.Clamp((int)Math.Round(length * (double)border / Side), 0, (length - 1) / 2);
    var x = Inset(source.Width, Left);
    var y = Inset(source.Height, Top);
    return new Rectangle(x, y, source.Width - x - Inset(source.Width, Right),
      source.Height - y - Inset(source.Height, Bottom));
  }

  internal static WallpaperBorders? Sample(Media.Drawing drawing, Size source)
  {
    try
    {
      var visual = new Media.DrawingVisual();
      using (var dc = visual.RenderOpen())
      {
        dc.PushTransform(new Media.ScaleTransform((double)Side / source.Width, (double)Side / source.Height));
        dc.DrawDrawing(drawing);
        dc.Pop();
      }
      var bitmap = new Imaging.RenderTargetBitmap(Side, Side, 96, 96, Media.PixelFormats.Pbgra32);
      bitmap.Render(visual);
      var pixels = new byte[Side * Side * 4];
      bitmap.CopyPixels(pixels, Side * 4, 0);
      return Detect(pixels);
    }
    catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException or
      System.Runtime.InteropServices.COMException)
    {
      // Some decoders cannot expose their drawing to software rendering.
      return null;
    }
  }

  internal static WallpaperBorders? Detect(ReadOnlySpan<byte> pixels)
  {
    if (pixels.Length != Side * Side * 4) return null;
    Span<Line> rows = stackalloc Line[Side];
    Span<Line> columns = stackalloc Line[Side];
    rows.Clear();
    columns.Clear();
    int visible = 0;
    for (int y = 0, i = 0; y < Side; y++)
      for (int x = 0; x < Side; x++, i += 4)
      {
        // Pbgra32 already attenuates the colour of transparent padding.
        var peak = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
        rows[y].Add(peak);
        columns[x].Add(peak);
        if (peak >= Line.Signal) visible++;
      }
    // An opening fade or a not-yet-decoded frame provides no evidence.
    if (visible < Side * Side / 64) return null;
    return new WallpaperBorders(Edge(columns, 0, 1), Edge(columns, Side - 1, -1),
      Edge(rows, 0, 1), Edge(rows, Side - 1, -1));
  }

  private struct Line
  {
    internal const int Signal = 36;
    internal int Lit, Faint, Sum;
    private int _max, _squares;

    internal void Add(int light)
    {
      if (light >= Signal) Lit++;
      if (light > 18) Faint++;
      Sum += light;
      _squares += light * light;
      _max = Math.Max(_max, light);
    }

    // Permit a little codec noise around video black. A dark but textured
    // picture, even a single bright mark, must interrupt the strip.
    internal readonly bool Padding => _max <= 30 && Sum <= 18 * Side &&
      _squares * Side - Sum * Sum <= 25 * Side * Side;
  }

  private static int Edge(ReadOnlySpan<Line> lines, int index, int step)
  {
    const int limit = 55;
    var width = 0;
    var low = int.MaxValue;
    var high = 0;
    while (width <= limit && lines[index].Padding)
    {
      // The final padding line can already contain some filtered colour.
      if (width > 0)
      {
        low = Math.Min(low, lines[index - step].Sum);
        high = Math.Max(high, lines[index - step].Sum);
      }
      width++;
      index += step;
    }
    if (width < 2 || width > limit || high - low > 6 * Side) return 0;

    // Look for a broad, abrupt and sustained transition into the picture.
    // A shadow, vignette, isolated light or subtitle is insufficient evidence.
    var first = lines[index];
    var next = lines[index + step];
    var filtered = first.Faint >= Side / 4 && first.Sum * 2 < next.Sum;
    if ((!filtered && first.Lit < Side / 4) || next.Lit < Side / 4) return 0;
    for (var i = 2; i < 10; i++)
      if (lines[index + step * i].Lit < Side / 8) return 0;

    // A downsampled boundary may have one mixed line. Keep a sharp boundary
    // exact instead of discarding a full extra 1/128 of every source edge.
    return filtered && width < limit ? width + 1 : width;
  }
}
