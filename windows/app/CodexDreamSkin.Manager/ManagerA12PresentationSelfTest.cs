using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using DrawingColor = System.Drawing.Color;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Pure policy/storage and offscreen rendering. The separate RunNative entry
// only creates private fixture windows; regular self-test never creates HWNDs.
internal static partial class ManagerA12PresentationSelfTest
{
  internal static void Run()
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "STA is required.");
    var directory = Path.Combine(Path.GetTempPath(), "codex-a12-presentation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var report = new List<string>();
    try
    {
      BoundsAndStorage(directory);
      report.Add("PASS real 0..100 reveal / exact alpha 255..0 / all display modes / old A11 full-record migration / malformed records retained");
      RunColorChecks(directory, report);
      report.Add("PASS no desktop HWND, client inspection, user media or persistent user settings");
      report.Add("Artifacts: " + directory);
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally { File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a12-presentation-self-test.log"), report); }
  }

  private static void BoundsAndStorage(string directory)
  {
    Require(Enum.GetValues<WallpaperDisplayMode>().Length == 5 && WallpaperPresentation.Default.DisplayMode == WallpaperDisplayMode.Original,
      "A11 settings do not default to the unmodified display mode.");
    for (var reveal = 0; reveal <= 100; reveal++)
    {
      var expected = (byte)Math.Round(255 * (1 - reveal / 100d));
      Require(WallpaperPresentation.WindowAlphaForReveal(reveal) == expected &&
        NativeWallpaperHost.AlphaForReveal(reveal) == expected, "Reveal was silently clamped before reaching native alpha.");
      foreach (var mode in Enum.GetValues<WallpaperDisplayMode>())
      {
        var value = WallpaperPresentation.Default with { RevealPercent = reveal, DisplayMode = mode };
        using var json = JsonDocument.Parse(WallpaperPresentationStorage.Serialize(value));
        Require(WallpaperPresentationStorage.Read(json.RootElement) == value, "Display mode/reveal did not round trip.");
      }
    }
    Require(NativeWallpaperHost.AlphaForReveal(99) == 3 && NativeWallpaperHost.AlphaForReveal(100) == 0, "100% does not mean alpha zero.");
    Reject(() => (WallpaperPresentation.Default with { RevealPercent = -1 }).Validate());
    Reject(() => (WallpaperPresentation.Default with { RevealPercent = 101 }).Validate());
    Reject(() => (WallpaperPresentation.Default with { DisplayMode = (WallpaperDisplayMode)5 }).Validate());
    Reject(() => (WallpaperPresentation.Default with { DisplayMode = (WallpaperDisplayMode)(-1) }).Validate());
    foreach (var raw in new[] { "\"unknown\"", "\"original\"", "\"0\"", "5", "null" })
    {
      using var json = JsonDocument.Parse("{\"schemaVersion\":1,\"displayMode\":" + raw + "}");
      Require(WallpaperPresentationStorage.Read(json.RootElement).DisplayMode == WallpaperDisplayMode.Original,
        "Invalid legacy/global mode was accepted.");
    }

    var key = Path.Combine(directory, "private-image.png");
    var legacy = JsonNode.Parse(WallpaperPresentationStorage.Serialize(WallpaperPresentation.Default with { Exposure = 1.3 }))!.AsObject();
    legacy.Remove("displayMode");
    var file = Path.Combine(directory, "a11-profiles.json");
    var document = new JsonObject { ["schemaVersion"] = 1, ["profiles"] = new JsonArray(
      new JsonObject { ["key"] = key, ["presentation"] = legacy }) };
    File.WriteAllText(file, document.ToJsonString());
    var oldBytes = File.ReadAllBytes(file);
    var store = new WallpaperPresentationProfiles(file); var values = store.Load();
    Require(values[key].DisplayMode == WallpaperDisplayMode.Original && values[key].Exposure == 1.3 &&
      File.ReadAllBytes(file).SequenceEqual(oldBytes), "Reading an A11 record modified it or lost its options.");
    values[key] = values[key] with { RevealPercent = 100, DisplayMode = WallpaperDisplayMode.LightWallpaperPriority };
    store.Save(values);
    Require(new WallpaperPresentationProfiles(file).Load()[key] == values[key], "A migrated record did not persist the new mode.");
    foreach (var raw in new[] { "\"unknown\"", "\"original\"", "\"0\"", "5", "null" })
    {
      var invalid = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
      invalid["profiles"]![0]!["presentation"]!["displayMode"] = JsonNode.Parse(raw);
      var invalidPath = Path.Combine(directory, "invalid-" + Guid.NewGuid().ToString("N") + ".json");
      File.WriteAllText(invalidPath, invalid.ToJsonString()); var bytes = File.ReadAllBytes(invalidPath);
      var broken = new WallpaperPresentationProfiles(invalidPath);
      Reject(() => broken.Load()); Reject(() => broken.Save(values));
      Require(File.ReadAllBytes(invalidPath).SequenceEqual(bytes), "An invalid explicit mode was silently replaced.");
    }
    var missingOldField = JsonNode.Parse(document.ToJsonString())!.AsObject();
    missingOldField["profiles"]![0]!["presentation"]!.AsObject().Remove("gamma");
    var missingPath = Path.Combine(directory, "missing-old-field.json"); File.WriteAllText(missingPath, missingOldField.ToJsonString());
    Reject(() => new WallpaperPresentationProfiles(missingPath).Load());
  }

  // Also usable by an isolated shader-only runner, without any native window.
  internal static void RunColorChecks(string directory, List<string> report)
  {
    var original = WallpaperPresentation.Default;
    var visual = new Controls.Border();
    WallpaperImageEffects.ApplyTo(visual, original);
    Require(visual.Effect is null, "Original neutral does not strictly bypass the shader.");
    foreach (var advanced in new[] { false, true })
    {
      var code = WallpaperImageEffects.CompileMappedShader(advanced);
      Require(code.Length is > 16 and <= 65536 && code[0] == 0 && code[1] == 2 && code[2] == 255 && code[3] == 255,
        "The display map did not compile as PS 2.0.");
    }
    var checks = 0;
    foreach (var source in new[] { DrawingColor.FromArgb(255, 32, 91, 203), DrawingColor.FromArgb(255, 180, 210, 240),
      DrawingColor.FromArgb(147, 120, 180, 65), DrawingColor.FromArgb(73, 230, 62, 118), DrawingColor.FromArgb(0, 33, 77, 120) })
    {
      visual.Background = Brush(source);
      var baseline = Pixel(Render(visual, 24, 24), 12, 12);
      int Straight(byte channel) => baseline[3] == 0 ? 0 : (int)Math.Clamp(Math.Round(channel * 255d / baseline[3]), 0, 255);
      var effective = DrawingColor.FromArgb(baseline[3], Straight(baseline[2]), Straight(baseline[1]), Straight(baseline[0]));
      foreach (var mode in Enum.GetValues<WallpaperDisplayMode>())
        foreach (var reveal in new[] { 0, 1, 60, 99, 100 })
          foreach (var advanced in new[] { false, true })
          {
            var value = original with { RevealPercent = reveal, DisplayMode = mode,
              Exposure = advanced ? .4 : 0, Highlights = advanced ? -25 : 0, Shadows = advanced ? 18 : 0,
              Vibrance = advanced ? 22 : 0, Gamma = advanced ? 1.2 : 1 };
            WallpaperImageEffects.ApplyTo(visual, value);
            var actual = Pixel(Render(visual, 24, 24), 12, 12);
            var expected = WallpaperImageEffects.TransformPixel(effective, value);
            Require(actual[3] == baseline[3] && Near(actual[2], expected.R * expected.A / 255d, 3) &&
              Near(actual[1], expected.G * expected.A / 255d, 3) && Near(actual[0], expected.B * expected.A / 255d, 3),
              $"Display CPU/shader mismatch: {mode}, reveal {reveal}, advanced {advanced}, alpha {source.A}.");
            checks++;
          }
      WallpaperImageEffects.ApplyTo(visual, original);
      Require(visual.Effect is null && Pixel(Render(visual, 24, 24), 12, 12).SequenceEqual(baseline),
        "Returning to Original changed old neutral pixels.");
    }
    report.Add($"PASS both mapped PS 2.0 variants, {checks} actual CPU/WPF pixel comparisons including alpha, all modes and 0/1/60/99/100 boundaries");
    Compositing(directory, report);
  }

  private static void Compositing(string directory, List<string> report)
  {
    foreach (var dark in new[] { true, false })
    {
      var source = dark ? DrawingColor.FromArgb(96, 128, 150) : DrawingColor.FromArgb(170, 196, 222);
      var original = WallpaperPresentation.Default with { RevealPercent = 60 };
      var priority = original with { DisplayMode = dark ? WallpaperDisplayMode.DarkWallpaperPriority : WallpaperDisplayMode.LightWallpaperPriority };
      var baseline = Composition(source, original, dark);
      var corrected = Composition(source, priority, dark);
      var before = Pixel(baseline, 8, 8); var after = Pixel(corrected, 8, 8);
      Require(Error(after, source) <= 6 && Error(before, source) > 30,
        "Wallpaper-priority compensation did not correct the representative uniform background.");
      Save(corrected, Path.Combine(directory, dark ? "dark-wallpaper-priority.png" : "light-wallpaper-priority.png"));
      var busySource = DrawingColor.FromArgb(210, 210, 210);
      var reading = original with { DisplayMode = dark ? WallpaperDisplayMode.DarkReadingPriority : WallpaperDisplayMode.LightReadingPriority };
      var ordinary = Composition(busySource, original, dark);
      var readable = Composition(busySource, reading, dark);
      var beforeContrast = Contrast(Pixel(ordinary, 8, 8), Pixel(ordinary, 30, 75));
      var afterContrast = Contrast(Pixel(readable, 8, 8), Pixel(readable, 30, 75));
      Require(afterContrast > beforeContrast + .15, "Reading priority did not improve the representative glyph/background contrast.");
      Save(ordinary, Path.Combine(directory, dark ? "dark-reading-before.png" : "light-reading-before.png"));
      Save(readable, Path.Combine(directory, dark ? "dark-reading-after.png" : "light-reading-after.png"));
      report.Add($"{(dark ? "Dark" : "Light")} synthetic client at 60% reveal: reading contrast {beforeContrast:0.000} -> {afterContrast:0.000}; corrected background RGB error {Error(after, source)}");
    }
    var clipped = Composition(DrawingColor.FromArgb(16, 32, 48), WallpaperPresentation.Default with
      { RevealPercent = 60, DisplayMode = WallpaperDisplayMode.LightWallpaperPriority }, dark: false);
    Require(Error(Pixel(clipped, 8, 8), DrawingColor.FromArgb(16, 32, 48)) > 100,
      "The fixture lost its counterexample: dark colors under a white client cannot be fully recovered after clipping.");
    var lightBase = WallpaperPresentation.Default with { RevealPercent = 60 };
    var originalGray = Composition(DrawingColor.FromArgb(80, 80, 80), lightBase, dark: false);
    var whiteWash = Composition(DrawingColor.FromArgb(176, 176, 176), lightBase, dark: false);
    var optimalGray = Composition(DrawingColor.FromArgb(80, 80, 80),
      lightBase with { DisplayMode = WallpaperDisplayMode.LightReadingPriority }, dark: false);
    double GlyphContrast(Imaging.BitmapSource image) => Contrast(Pixel(image, 8, 8), Pixel(image, 30, 75));
    Require(GlyphContrast(whiteWash) < GlyphContrast(originalGray) - .5 && GlyphContrast(optimalGray) >= GlyphContrast(originalGray),
      "Light reading lost the counterexample showing that a white overlay also washes out translucent black text.");
    var zero = Composition(DrawingColor.FromArgb(42, 110, 186), WallpaperPresentation.Default with { RevealPercent = 100 }, dark: true);
    Require(Pixel(zero, 8, 8).SequenceEqual(Pixel(zero, 30, 75)),
      "At 100% the synthetic client text was secretly retained.");
    report.Add("PASS actual WPF foreground/underlay compositing; gamut-clipping and white-wash counterexamples retained; 100% removes synthetic text too");
  }

  private static Imaging.RenderTargetBitmap Composition(DrawingColor source, WallpaperPresentation value, bool dark)
  {
    var root = new Controls.Grid();
    var wallpaper = new Controls.Border { Background = Brush(source) }; WallpaperImageEffects.ApplyTo(wallpaper, value);
    var client = new Controls.Canvas { Background = Brush(dark ? DrawingColor.FromArgb(32, 32, 32) : DrawingColor.White),
      Opacity = WallpaperPresentation.WindowAlphaForReveal(value.RevealPercent) / 255d };
    var ink = dark ? DrawingColor.White : DrawingColor.Black;
    var text = new Controls.TextBlock { Text = "Aa 0123 · 阅读", Foreground = Brush(ink), FontSize = 25 };
    Controls.Canvas.SetLeft(text, 16); Controls.Canvas.SetTop(text, 24); client.Children.Add(text);
    var marker = new Controls.Border { Width = 64, Height = 12, Background = Brush(ink) };
    Controls.Canvas.SetLeft(marker, 16); Controls.Canvas.SetTop(marker, 70); client.Children.Add(marker);
    root.Children.Add(wallpaper); root.Children.Add(client);
    return Render(root, 240, 110);
  }
  private static Media.SolidColorBrush Brush(DrawingColor value) => new(Media.Color.FromArgb(value.A, value.R, value.G, value.B));
  private static Imaging.RenderTargetBitmap Render(Wpf.FrameworkElement visual, int width, int height)
  {
    visual.Measure(new Wpf.Size(width, height)); visual.Arrange(new Wpf.Rect(0, 0, width, height)); visual.UpdateLayout();
    var bitmap = new Imaging.RenderTargetBitmap(width, height, 96, 96, Media.PixelFormats.Pbgra32);
    bitmap.Render(visual); bitmap.Freeze(); return bitmap;
  }
  private static byte[] Pixel(Imaging.BitmapSource bitmap, int x, int y)
  { var result = new byte[4]; bitmap.CopyPixels(new Wpf.Int32Rect(x, y, 1, 1), result, 4, 0); return result; }
  private static void Save(Imaging.BitmapSource bitmap, string path)
  {
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); encoder.Save(output);
  }
  private static int Error(byte[] pixel, DrawingColor expected) =>
    Math.Abs(pixel[2] - expected.R) + Math.Abs(pixel[1] - expected.G) + Math.Abs(pixel[0] - expected.B);
  private static bool Near(double first, double second, double tolerance) => Math.Abs(first - second) <= tolerance;
  private static double Contrast(byte[] a, byte[] b)
  {
    var x = Luminance(a); var y = Luminance(b); return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    static double Luminance(byte[] pixel) => .2126 * Linear(pixel[2]) + .7152 * Linear(pixel[1]) + .0722 * Linear(pixel[0]);
    static double Linear(byte value) { var s = value / 255d; return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4); }
  }
  private static void Reject(Action action)
  {
    try { action(); }
    catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or JsonException) { return; }
    throw new InvalidOperationException("Invalid A12 presentation data was accepted.");
  }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
