using Wpf = System.Windows;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal static class WallpaperSwatch
{
  // A tiny color swatch from our own ready media, once per attachment. No
  // second player, full-frame bitmap, desktop capture, history or file writes.
  internal static Media.Color AccentFor(Media.Visual media)
  {
    const int edge = 16;
    var drawing = new Media.DrawingVisual();
    using (var dc = drawing.RenderOpen())
      dc.DrawRectangle(new Media.VisualBrush(media) { AutoLayoutContent = false, Stretch = Media.Stretch.Fill }, null,
        new Wpf.Rect(0, 0, edge, edge));
    var bitmap = new Imaging.RenderTargetBitmap(edge, edge, 96, 96, Media.PixelFormats.Pbgra32);
    bitmap.Render(drawing);
    var pixels = new byte[edge * edge * 4];
    bitmap.CopyPixels(pixels, edge * 4, 0);
    return Swatch(pixels);
  }

  private static Media.Color Swatch(ReadOnlySpan<byte> pixels)
  {
    Span<double> weight = stackalloc double[12];
    Span<double> red = stackalloc double[12], green = stackalloc double[12], blue = stackalloc double[12];
    weight.Clear(); red.Clear(); green.Clear(); blue.Clear();
    var best = 0;
    for (int i = 0; i + 3 < pixels.Length; i += 4)
    {
      if (pixels[i + 3] < 200) continue;
      var c = Color.FromArgb(pixels[i + 2], pixels[i + 1], pixels[i]);
      double brightness = c.GetBrightness(), saturation = c.GetSaturation();
      if (brightness is < .08 or > .93 || saturation < .14) continue;
      var bin = (int)((c.GetHue() + 15) / 30) % 12;
      var score = saturation * (.5 + Math.Min(brightness, 1 - brightness));
      weight[bin] += score;
      red[bin] += score * c.R; green[bin] += score * c.G; blue[bin] += score * c.B;
      if (weight[bin] > weight[best]) best = bin;
    }
    if (weight[best] <= 0) return Media.Color.FromRgb(102, 202, 190);
    var low = Math.Min(red[best], Math.Min(green[best], blue[best]));
    var high = Math.Max(red[best], Math.Max(green[best], blue[best]));
    byte Channel(double sum) => (byte)Math.Clamp(Math.Round(84 + 154 * (sum - low) / Math.Max(.001, high - low)), 0, 255);
    return Media.Color.FromRgb(Channel(red[best]), Channel(green[best]), Channel(blue[best]));
  }
}
