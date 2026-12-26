using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal sealed partial class WallpaperPreviewSurface
{
  private DispatcherTimer? _borderProbe;

  private void StopBorderProbe()
  {
    _borderProbe?.Stop();
    _borderProbe = null;
  }

  private void UpdateBorders()
  {
    if (!WallpaperBorders.Enabled(Presentation.Fit)) { StopBorderProbe(); return; }
    if (_borderProbe != null || _content is not { Drawing: { } drawing, RestoreStill: false, Failure: null } content ||
        content.Borders.HasValue || (HasVideo && !content.Playing)) return;

    var result = content.BorrowedVideo?.ReadBorders?.Invoke();
    if (!result.HasValue)
    {
      var sample = WallpaperBorders.Sample(content.BorrowedDrawing ?? drawing, content.SourceSize);
      content.BorderSamples++;
      if (!HasVideo) result = sample.GetValueOrDefault();
      else if (sample is { } current)
      {
        // Avoid cropping a transient fade or a title card. A movie must show
        // the same bands twice. Stop immediately when no borders are present.
        if (current == default || (content.PreviousSample is { } previous &&
            Math.Abs(previous.X - current.X) <= 1 && Math.Abs(previous.Y - current.Y) <= 1))
          result = current;
        content.PreviousSample = current;
      }
    }
    if (!result.HasValue && content.BorderSamples < 4)
    {
      // The timer never runs per frame. Pause, source replacement and closing
      // the surface all disarm it, and no retry seeks or restarts the player.
      _borderProbe = new DispatcherTimer(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(350 * content.BorderSamples) };
      _borderProbe.Tick += (sender, _) =>
      {
        if (!ReferenceEquals(sender, _borderProbe)) return;
        StopBorderProbe();
        UpdateBorders();
      };
      _borderProbe.Start();
      return;
    }
    _visual.Borders = result.GetValueOrDefault();
    content.Borders = _visual.Borders;
    _visual.InvalidateVisual();
    UpdatePlaybackResolution();
  }
}

// Insets in a small, normalized sample of the media. The sample is discarded
// immediately. Neither the official window nor any UI overlays are drawn here.
internal readonly record struct WallpaperBorders(int X, int Y)
{
  internal const int Side = 128;
  internal static bool Enabled(WallpaperFitMode mode) =>
    mode is WallpaperFitMode.SmartFill or WallpaperFitMode.MirrorFit;

  internal Rectangle Artwork(Size source, WallpaperFitMode mode)
  {
    if (this == default || !Enabled(mode) || source.Width < 1 || source.Height < 1)
      return new Rectangle(Point.Empty, source);
    static int Inset(int length, int border) =>
      Math.Clamp((int)Math.Round(length * (double)border / Side), 0, (length - 1) / 2);
    var x = Inset(source.Width, X);
    var y = Inset(source.Height, Y);
    return new Rectangle(x, y, source.Width - 2 * x, source.Height - 2 * y);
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
    Span<int> rows = stackalloc int[Side];
    Span<int> columns = stackalloc int[Side];
    rows.Clear();
    columns.Clear();
    int visible = 0;
    for (int y = 0, i = 0; y < Side; y++)
      for (int x = 0; x < Side; x++, i += 4)
      {
        // Allow near-black codec noise and premultiplied transparent padding.
        if (pixels[i] <= 18 && pixels[i + 1] <= 18 && pixels[i + 2] <= 18) continue;
        rows[y]++;
        columns[x]++;
        visible++;
      }
    // An opening fade or a not-yet-decoded frame provides no evidence.
    if (visible < Side * Side / 64) return null;
    return new WallpaperBorders(Pair(columns), Pair(rows));
  }

  private static int Pair(ReadOnlySpan<int> lines)
  {
    int start = 0, end = Side - 1;
    while (start < Side && lines[start] <= 1) start++;
    while (end >= 0 && lines[end] <= 1) end--;
    var opposite = Side - 1 - end;
    var larger = Math.Max(start, opposite);
    // Only remove paired, similarly sized bands with a clear step into artwork.
    // A vignette, a dark single edge, or sparse highlights should retain Fill.
    if (Math.Min(start, opposite) < 2 || larger > 55 || Math.Abs(start - opposite) > 2 ||
        Math.Max(lines[start], lines[start + 1]) < Side / 10 ||
        Math.Max(lines[end], lines[end - 1]) < Side / 10) return 0;
    return larger + 1; // tolerate one filtered sample at the transition
  }
}
