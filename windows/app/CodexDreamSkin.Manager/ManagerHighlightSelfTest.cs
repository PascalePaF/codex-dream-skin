using Wpf = System.Windows;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Rgb = System.Drawing.Color;

namespace CodexDreamSkin.Manager;

// Fixed, non-personal scenes. The top row of every image is the same strip
// of gray levels. Analyze and render that very image with the production
// wallpaper surface, including the shader, and measure the strip in situ.
internal static class ManagerHighlightSelfTest
{
  private static readonly int[] Steps = [0, 16, 32, 48, 64, 96, 112, 128, 144, 160, 180, 200, 224, 232, 240, 248, 252, 254, 255];
  private const int Stripe = 8, Height = 96;
  private static int Width => Steps.Length * Stripe;

  internal static void Run(List<string> report)
  {
    CheckScene(report, "dark", 38, 38, 0, true);
    CheckScene(report, "mid", 104, 104, 0, true);
    CheckScene(report, "bright", 215, 215, 0, false);
    CheckScene(report, "backlit", 58, 242, 0, true);
    CheckScene(report, "manual-minus", 104, 215, -.4, true);
    CheckScene(report, "manual-plus", 58, 242, .5, true);
    var image = Scene(38, 38);
    var mapping = WallpaperPresentation.Default with { DisplayMode = WallpaperDisplayMode.DarkWallpaperPriority };
    Require(WallpaperColorPresets.Build(mapping, WallpaperColorPreset.Auto, image).Brightness == 0, "compensated background");
    // Probe saturated highlights and every input level, including 254.
    for (int value = 0; value <= 140; value += 10)
    {
      var edit = WallpaperColorPresets.Build(WallpaperPresentation.Default, WallpaperColorPreset.Auto, Scene(value, value));
      int previous = -1;
      for (int channel = 0; channel < 256; channel++)
      {
        var gray = WallpaperImageEffects.TransformPixel(Rgb.FromArgb(channel, channel, channel), edit).R;
        Require(gray >= previous && (channel == 255 ? gray == 255 : gray < 255), "ordered gray ramp");
        previous = gray;
        var color = WallpaperImageEffects.TransformPixel(Rgb.FromArgb(channel, 254, 195), edit);
        Require(color.G < 255 && color.B < 255 && (channel == 255 || color.R < 255), "color clipping");
      }
    }
    report.Add("PASS A38 neutral/colored CPU ramps, 15 histograms x 256 levels, no new clipped channels");
  }

  private static Imaging.BitmapSource Scene(int baseLevel, int right)
  {
    var pixels = new byte[Width * Height * 4];
    for (int y = 0; y < Height; y++)
      for (int x = 0; x < Width; x++)
      {
        int offset = (y * Width + x) * 4;
        var tone = y < Stripe ? Steps[x / Stripe] : x >= Width * 3 / 4 ? right : baseLevel;
        pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = (byte)tone;
        pixels[offset + 3] = 255;
      }
    return Imaging.BitmapSource.Create(Width, Height, 96, 96, Media.PixelFormats.Bgra32, null, pixels, Width * 4);
  }

  private static void CheckScene(List<string> report, string name, int left, int right, double exposure, bool lift)
  {
    var source = Scene(left, right);
    var before = WallpaperPresentation.Default with { Exposure = exposure };
    var after = WallpaperColorPresets.Build(before, WallpaperColorPreset.Auto, source);
    Require(after.Exposure == exposure && (lift ? after.Brightness > 0 : after.Brightness == 0) &&
      WallpaperColorPresets.Build(after, WallpaperColorPreset.Auto, source) == after, name + " recipe");
    using var surface = new WallpaperPreviewSurface();
    Require(surface.TrySetStaticPreview(source), name + " source");
    int[] Render(WallpaperPresentation edit)
    {
      surface.SetPresentation(edit);
      surface.Measure(new Wpf.Size(Width, Height));
      surface.Arrange(new Wpf.Rect(0, 0, Width, Height));
      surface.UpdateLayout();
      var target = new Imaging.RenderTargetBitmap(Width, Height, 96, 96, Media.PixelFormats.Pbgra32);
      target.Render(surface);
      var data = new byte[Width * 4];
      target.CopyPixels(new Wpf.Int32Rect(0, Stripe / 2, Width, 1), data, Width * 4, 0);
      return Steps.Select((_, i) => (int)data[(i * Stripe + Stripe / 2) * 4 + 2]).ToArray();
    }
    var raw = Render(before);
    var graded = Render(after);
    int newlyClipped = 0, maxError = 0;
    for (var i = 0; i < Steps.Length; i++)
    {
      if (raw[i] != 255 && graded[i] == 255) newlyClipped++;
      var input = Rgb.FromArgb(Steps[i], Steps[i], Steps[i]);
      maxError = Math.Max(maxError, Math.Abs(WallpaperImageEffects.TransformPixel(input, after).R - graded[i]));
      maxError = Math.Max(maxError, Math.Abs(WallpaperImageEffects.TransformPixel(input, before).R - raw[i]));
    }
    int mid = Array.IndexOf(Steps, 96), start = Array.IndexOf(Steps, 224);
    string High(int[] values) => string.Join("/", values.Skip(start));
    report.Add(FormattableString.Invariant($"A38 WPF {name} EV {before.Exposure}->{after.Exposure} B {after.Brightness} mid {raw[mid]}->{graded[mid]} high {High(raw)}->{High(graded)} pre-white {raw.Count(v => v == 255)} new-white {newlyClipped} max-error {maxError}"));
    Require(maxError <= 3 && newlyClipped == 0, name + " shader vs reference or new white");
    Require(lift ? graded[mid] > raw[mid] : graded[mid] <= raw[mid], name + " midtones");
    if (exposure == 0)
      Require(graded[^1] == 255 && graded.Skip(start).Zip(graded.Skip(start + 1), (a, b) => a < b).All(v => v),
        name + " highlight separation");
  }

  private static void Require(bool valid, string label)
  {
    if (!valid) throw new InvalidOperationException("Automatic brightness check failed: " + label);
  }
}
