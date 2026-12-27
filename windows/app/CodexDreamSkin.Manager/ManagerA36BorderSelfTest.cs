using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal static class ManagerA36BorderSelfTest
{
  private const int Side = WallpaperBorders.Side;

  internal static void Run()
  {
    Padding();
    PreserveArt();
    Movie();
    Cancellation();
  }

  // Private synthetic Pbgra32 data. A negative value denotes transparency.
  private static byte[] Frame(Func<int, int, int> light)
  {
    var pixels = new byte[Side * Side * 4];
    for (int y = 0, i = 0; y < Side; y++)
    for (int x = 0; x < Side; x++, i += 4)
    {
      int value = light(x, y);
      if (value < 0) continue;
      pixels[i] = pixels[i + 1] = pixels[i + 2] = (byte)value;
      pixels[i + 3] = 255;
    }
    return pixels;
  }

  private static void Padding()
  {
    foreach (var edges in new WallpaperBorders[]
    {
      new(21, 0, 0, 0), new(0, 17, 0, 0), new(0, 0, 9, 0), new(0, 0, 0, 25),
      new(13, 27, 8, 23), new(52, 50, 0, 0), new(0, 0, 50, 53),
    })
    {
      var pixels = Frame((x, y) => x < edges.Left || x >= Side - edges.Right ||
        y < edges.Top || y >= Side - edges.Bottom ? 13 + (3 * x + 5 * y) % 7 : 110 + (x + y) % 100);
      Require(WallpaperBorders.Detect(pixels) == edges, $"Lost noisy video black on {edges}.");
      var size = new Size(2048, 1152);
      foreach (var mode in Enum.GetValues<WallpaperFitMode>())
      {
        var expected = mode is WallpaperFitMode.SmartFill or WallpaperFitMode.MirrorFit
          ? Rectangle.FromLTRB(16 * edges.Left, 9 * edges.Top, 2048 - 16 * edges.Right, 1152 - 9 * edges.Bottom)
          : new Rectangle(Point.Empty, size);
        Require(edges.Artwork(size, mode) == expected, $"Wrong normalized bounds for {edges} in {mode}.");
      }
    }
    Require(WallpaperBorders.Detect(Frame((x, _) => x < 13 ? -1 : 175)) == new WallpaperBorders(13, 0, 0, 0) &&
      WallpaperBorders.Detect(Frame((_, y) => y < 14 ? 0 : y == 14 ? 25 : 180)) == new WallpaperBorders(0, 0, 15, 0),
      "Transparent padding or a filtered transition survived.");

    var asymmetric = Frame((x, y) => x < 25 || y >= 92 ? 0 : 220);
    var image = Imaging.BitmapSource.Create(Side, Side, 96, 96, Media.PixelFormats.Pbgra32, null, asymmetric, Side * 4);
    using var preview = new WallpaperPreviewSurface();
    Require(preview.TrySetStaticPreview(image), "Could not load the asymmetric fixture.");
    int Pixel(int x, int y) => ManagerA7PresentationSelfTest.RenderPixel(preview, 64, 64, x, y).G;
    foreach (var mode in new[] { WallpaperFitMode.SmartFill, WallpaperFitMode.MirrorFit })
    {
      preview.SetPresentation(new WallpaperPresentation(25, mode));
      Require(Pixel(3, 32) > 170 && Pixel(32, 56) > 170 && Pixel(60, 8) > 170,
        $"{mode} kept a one-sided band in the rendered preview.");
    }
    preview.SetPresentation(WallpaperPresentation.Default);
    Require(Pixel(3, 32) < 20 && Pixel(32, 56) < 20, "The original asymmetric frame was changed.");
  }

  private static void PreserveArt()
  {
    var none = new WallpaperBorders();
    Require(WallpaperBorders.Detect(new byte[5]) == null &&
      WallpaperBorders.Detect(Frame((_, _) => 0)) == null &&
      WallpaperBorders.Detect(Frame((_, _) => 29)) == null,
      "A malformed buffer, black frame or fade cast a vote.");
    Require(WallpaperBorders.Detect(Frame((x, y) => 3 * Math.Min(Math.Min(x, Side - x - 1), Math.Min(y, Side - y - 1)))) == none &&
      WallpaperBorders.Detect(Frame((x, y) => (x * 31 + y * 7) % 47 == 0 ? 170 : 9)) == none &&
      WallpaperBorders.Detect(Frame((x, y) => x < 21 ? (x + y) % 2 * 18 : 150)) == none &&
      WallpaperBorders.Detect(Frame((x, _) => x < 1 || x >= 72 ? 0 : 200)) == none,
      "A vignette, night sky, dark texture or implausible strip was cropped.");
    var subtitled = Frame((x, y) => y < 14 ? 0 : y < 100 ? 180 :
      y is >= 109 and <= 113 && x is >= 20 and < 106 && x % 4 != 0 ? 230 : 0);
    Require(WallpaperBorders.Detect(subtitled) == new WallpaperBorders(0, 0, 14, 0),
      "A bottom subtitle was cropped or suppressed the independent top strip.");
  }

  private static void Movie()
  {
    var black = WallpaperBorders.Detect(Frame((_, _) => 0));
    var full = WallpaperBorders.Detect(Frame((_, _) => 170));
    var padded = WallpaperBorders.Detect(Frame((x, _) => x < 19 ? 0 : 170));
    var expected = new WallpaperBorders(19, 0, 0, 0);
    var late = Simulate(30, 1, t => t == 0 ? full : t < 26 ? black : padded);
    Require(late.Borders == expected && late.Seconds >= 28 && late.Count == WallpaperBorderTimeline.SampleLimit,
      "The first borderless frame or a long black opening concealed stable late padding.");
    var blank = Simulate(0, .25, _ => black);
    Require(blank.Borders == default && blank.Count == WallpaperBorderTimeline.SampleLimit,
      "A clip of unknown duration did not finish conservatively.");
    Require(Simulate(10, 3, t => t < 1.8 ? padded : full).Borders == default &&
      Simulate(10, 1, t => t < 1.8 ? padded : black).Borders == default &&
      Simulate(10, 1, t => t < 1.8 ? new WallpaperBorders(0, 0, 12, 18) : new WallpaperBorders(0, 0, 12, 0)).Borders ==
        new WallpaperBorders(0, 0, 12, 0),
      "Opening-only padding or a changing edge overrode the rest of the movie.");
    Require(Simulate(2, 1, _ => padded, start: 1.8).Borders == expected &&
      Simulate(5, 1, t => t < .8 ? new WallpaperBorders(20, 0, 0, 0) : padded).Borders == expected &&
      Simulate(5, 1, t => t < .8 ? new WallpaperBorders(27, 0, 0, 0) : padded).Borders == default,
      "A loop boundary, slight filter jitter or unstable strip was misclassified.");

    var stalled = new WallpaperBorderTimeline(TimeSpan.FromSeconds(5));
    int renders = 0;
    WallpaperBorders? result = null;
    for (int i = 0; i < 12 && result == null; i++)
      result = stalled.Observe(TimeSpan.Zero, () => { renders++; return padded; });
    Require(result == new WallpaperBorders() && renders == 1, "A stalled frame was counted repeatedly.");
  }

  private static (WallpaperBorders Borders, int Count, double Seconds) Simulate(double duration, double speed,
    Func<double, WallpaperBorders?> sample, double start = 0)
  {
    var timeline = new WallpaperBorderTimeline(TimeSpan.FromSeconds(duration));
    var count = 0;
    double elapsed = 0;
    for (int i = 0; i < 60; i++)
    {
      double position = duration > 0 ? (start + elapsed) % duration : elapsed;
      var result = timeline.Observe(TimeSpan.FromSeconds(position), () => { count++; return sample(elapsed); });
      if (result.HasValue) return (result.Value, count, elapsed);
      elapsed += timeline.Delay(speed).TotalSeconds * speed;
    }
    throw new InvalidOperationException("The video border sampler did not finish.");
  }

  private static void Cancellation()
  {
    var probe = new WallpaperPreviewSurface.BorderProbeState();
    var video = new Media.VideoDrawing();
    var size = new Size(1920, 1080);
    static void Host(WallpaperPreviewSurface.BorderProbeState _, WallpaperBorders __) { }
    static void Preview(WallpaperPreviewSurface.BorderProbeState _, WallpaperBorders __) { }
    probe.Attach(video, size, Host);
    probe.Attach(video, size, Preview);
    Require(probe.Running, "Opting in did not arm a shared sample.");
    probe.Suspend();
    Require(!probe.Running, "A producer pause kept the shared timer running.");
    probe.Resume();
    probe.Detach(Preview);
    Require(probe.Running, "Closing a preview stopped its producer's pending sample.");
    probe.Detach(Host);
    probe.Resume();
    Require(!probe.Running, "The last listener left a timer active.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException("A36 border detection: " + message);
  }
}
