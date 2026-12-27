using Wpf = System.Windows;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal static class ManagerFramingSelfTest
{
  private static void Require(bool ok, string message)
  {
    if (!ok) throw new InvalidOperationException("Framing: " + message);
  }

  internal static void Run()
  {
    var manual = WallpaperPresentation.Default with
    {
      Fit = WallpaperFitMode.SmartFill,
      CropLeftPercent = 20, CropRightPercent = 10, CropTopPercent = 5, CropBottomPercent = 25,
    };
    var source = new Size(200, 100);
    var target = new Size(280, 140);
    var cuts = new Rectangle(40, 5, 140, 70);
    var detected = new WallpaperBorders(12, 9);
    var pixels = new byte[source.Width * source.Height * 4];
    for (int y = 0; y < source.Height; y++)
      for (int x = 0; x < source.Width; x++)
      {
        var offset = (y * source.Width + x) * 4;
        pixels[offset + 3] = 255;
        if (!cuts.Contains(x, y)) continue;
        pixels[offset + (x < 110 ? 1 : 2)] = 228;
        if (y >= 40) pixels[offset] = 211;
      }
    var bitmap = Imaging.BitmapSource.Create(source.Width, source.Height, 96, 96, Media.PixelFormats.Pbgra32,
      null, pixels, source.Width * 4);
    bitmap.Freeze();
    var drawing = new Media.ImageDrawing(bitmap, new Wpf.Rect(0, 0, source.Width, source.Height));
    foreach (var fit in Enum.GetValues<WallpaperFitMode>())
    {
      var draft = manual with { Fit = fit };
      var brush = NativeWallpaperHost.CreatePresentationBrush(drawing, source, target, draft, 2, 2, detected);
      var view = NativeWallpaperHost.PresentationRectangle(cuts.Size, target, draft);
      Require(brush.Viewbox == new Wpf.Rect(40, 5, 140, 70) &&
        brush.Viewport == new Wpf.Rect(view.X / 2d, view.Y / 2d, view.Width / 2d, view.Height / 2d),
        $"The host lost the source-space cutout in {fit} or stacked a second automatic inset.");
    }
    Require(WallpaperPlaybackSizing.Required(source, target, manual, detected) == new Size(400, 200),
      "Decoder sizing ignored removed pixels.");
    var narrow = manual with { CropLeftPercent = 45, CropRightPercent = 45, CropTopPercent = 45, CropBottomPercent = 45 };
    foreach (var size in new[] { new Size(1, 1), new Size(2, 2), new Size(8192, 1536), new Size(1080, 1920) })
    {
      var crop = WallpaperFraming.Artwork(size, narrow);
      Require(crop.Width >= 1 && crop.Height >= 1 && new Rectangle(Point.Empty, size).Contains(crop),
        "Rounding lost the last source pixel.");
      var frame = NativeWallpaperHost.PresentationRectangle(crop.Size, target, narrow);
      Require(frame.Left <= .01 && frame.Top <= .01 && frame.Right >= target.Width - .01 &&
        frame.Bottom >= target.Height - .01, "Smart Fill did not cover a portrait or wide target.");
    }
    using var surface = new WallpaperPreviewSurface { ReferencePixelSize = target };
    int changed = 0;
    surface.FramingChanged += (_, _) => changed++;
    Require(surface.TrySetStaticPreview(bitmap), "Could not load the independent fixture.");
    var baseline = changed;
    surface.SetPresentation(manual);
    Require(changed > baseline && surface.MeasuredBorders is null &&
      WallpaperFraming.Describe(source, manual, detected).Caption.Contains("140 × 70"),
      "A manual edit did not notify the preview or started detection.");
    Color Pixel(int scale, int x, int y) => ManagerA7PresentationSelfTest.RenderPixel(
      surface, target.Width / scale, target.Height / scale, x / scale, y / scale);
    foreach (var (x, y) in new[] { (8, 8), (270, 8), (8, 132), (270, 132) })
    {
      var actual = Pixel(1, x, y);
      var compact = Pixel(2, x, y);
      Require((x < 140 ? actual.G : actual.R) > 210 && (actual.B > 150) == (y > 70) &&
        Math.Abs(compact.R - actual.R) + Math.Abs(compact.G - actual.G) + Math.Abs(compact.B - actual.B) <= 4,
        "Preview and full-size output disagree at a marked corner.");
    }
    surface.CanvasRegion = new Wpf.Rect(.5, .5, .5, .5);
    Require(Pixel(2, 68, 32) is { R: > 200, B: > 170 }, "Pan/zoom did not preserve the applied crop.");
    surface.CanvasRegion = Wpf.Rect.Empty;
    surface.SetPresentation(WallpaperPresentation.Default);
    Require(Pixel(1, 8, 8) is { G: < 12, R: < 12 } && surface.SourcePixelSize == source,
      "Reset failed to restore original pixels.");
    var auto = WallpaperPresentation.Default with { Fit = WallpaperFitMode.SmartFill };
    Require(WallpaperFraming.Describe(source, auto, null).Caption.Contains("正在") &&
      WallpaperFraming.Describe(source, auto, default(WallpaperBorders)).Caption.Contains("未检出") &&
      WallpaperFraming.Describe(source, auto, detected).Caption.Contains("自动") &&
      WallpaperFraming.Describe(source, WallpaperPresentation.Default, detected).Caption == "",
      "A pending, inconclusive, completed or disabled probe was mislabeled.");
    CheckAspect();
  }

  private static void CheckAspect()
  {
    var child = new System.Windows.Controls.Border();
    var panel = new WallpaperAspectFrame { Child = child };
    foreach (var reference in new[] { new Size(1080, 1920), new Size(5120, 1440), Size.Empty })
    {
      panel.ReferencePixels = reference;
      panel.Measure(new Wpf.Size(320, double.PositiveInfinity));
      panel.Arrange(new Wpf.Rect(0, 0, 320, panel.DesiredSize.Height));
      var ratio = reference.IsEmpty ? 16d / 9 : reference.Width / (double)reference.Height;
      Require(child.RenderSize.Height is > 0 and <= 390 &&
        Math.Abs(child.RenderSize.Width / child.RenderSize.Height - ratio) < .001,
        "Compact preview stretched the reference viewport or broke the library aspect ratio.");
    }
  }
}
