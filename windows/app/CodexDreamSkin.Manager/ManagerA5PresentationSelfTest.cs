using System.Drawing.Imaging;
using System.Text.Json;
using WpfMedia = System.Windows.Media;
using WpfImaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Pure layout, private image fixtures, and off-screen GDI/WPF rendering.
// No Form, real client, media-player process, or wallpaper window is created.
internal static class ManagerA5PresentationSelfTest
{
  public static void Run()
  {
    if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
      throw new InvalidOperationException("Presentation self-tests require an STA thread.");
    Geometry();
    FullWindow();
    EmbeddedBorders();
    ManagerA36BorderSelfTest.Run();
    Preferences();
    Rendering();
    var root = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    var fixture = Path.Combine(root, "codex-a5-presentation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(fixture);
    try { OriginalImages(fixture); }
    finally
    {
      var full = Path.GetFullPath(fixture);
      if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(full).StartsWith("codex-a5-presentation-", StringComparison.Ordinal) ||
          (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
        throw new IOException("Unexpected presentation fixture directory.");
      foreach (var path in Directory.EnumerateFiles(full))
      {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
          throw new IOException("Unexpected redirected presentation fixture.");
        File.Delete(path);
      }
      Directory.Delete(full);
    }
  }

  private static void Geometry()
  {
    Require((int)WallpaperFitMode.Fill == 0 && (int)WallpaperFitMode.Fit == 1 &&
      (int)WallpaperFitMode.Stretch == 2 && (int)WallpaperFitMode.Center == 3 && (int)WallpaperFitMode.Tile == 4 &&
      (int)WallpaperFitMode.SmartFill == 5 && (int)WallpaperFitMode.MirrorFit == 6 &&
      Enum.GetValues<WallpaperFitMode>().Length == 7, "Existing fit identifiers changed.");
    var source = new Size(400, 800);
    var target = new Size(1000, 500);
    Require(Layout(WallpaperFitMode.Fill) == new RectangleF(0, -750, 1000, 2000), "Fill must cover with proportional cropping.");
    Require(Layout(WallpaperFitMode.Fit) == new RectangleF(375, 0, 250, 500), "Fit must show the complete aspect ratio.");
    Require(Layout(WallpaperFitMode.Stretch) == new RectangleF(0, 0, 1000, 500), "Stretch must independently fill both axes.");
    Require(Layout(WallpaperFitMode.Center) == new RectangleF(300, -150, 400, 800), "Center must retain original pixel size.");
    Require(Layout(WallpaperFitMode.Tile) == new RectangleF(0, 0, 400, 800), "Tile must repeat original-size tiles from the top-left.");
    Require(NativeWallpaperHost.PresentationRectangle(new(5, 3), new(8, 8), WallpaperFitMode.Center) ==
      new RectangleF(1, 2, 5, 3), "Center must stay aligned to physical pixels at odd sizes.");
    foreach (var mode in Enum.GetValues<WallpaperFitMode>())
    {
      new WallpaperPresentation(25, mode).Validate();
      Require(NativeWallpaperHost.PresentationRectangle(Size.Empty, target, mode).IsEmpty,
        "An empty source produced drawable geometry.");
    }
    Throws<ArgumentOutOfRangeException>(() => new WallpaperPresentation(25, (WallpaperFitMode)99).Validate());
    Throws<ArgumentOutOfRangeException>(() => NativeWallpaperHost.PresentationRectangle(source, target, (WallpaperFitMode)99));
    NativeWallpaperHost.ValidateSourceSize(new Size(16384, 3051));
    foreach (var invalid in new[] { new Size(0, 1), new Size(1, -1), new Size(16385, 1), new Size(16384, 3052) })
      Throws<InvalidDataException>(() => NativeWallpaperHost.ValidateSourceSize(invalid));
    return;
    RectangleF Layout(WallpaperFitMode mode) => NativeWallpaperHost.PresentationRectangle(source, target, mode);
  }

  private static void FullWindow()
  {
    foreach (var source in new[] { new Size(1080, 1920), new Size(3440, 1440), new Size(731, 731) })
    foreach (var window in new[] { new Size(1921, 1081), new Size(801, 1203), new Size(479, 269) })
    foreach (var mode in new[] { WallpaperFitMode.Fill, WallpaperFitMode.SmartFill })
    foreach (var zoom in new[] { 25d, 100, 142.5, 300 })
    foreach (var offset in new[] { -100d, 0, 100 })
    {
      var p = new WallpaperPresentation(35, mode)
        { ZoomPercent = zoom, OffsetXPercent = offset, OffsetYPercent = -offset };
      var frame = NativeWallpaperHost.PresentationRectangle(source, window, p);
      Require(frame.Left <= 0 && frame.Top <= 0 && frame.Right >= window.Width && frame.Bottom >= window.Height,
        $"A shifted {mode} frame uncovered the window at {zoom}%.");
      Require(Math.Abs(frame.Width / frame.Height - (double)source.Width / source.Height) < .00001,
        "Cover distorted the artwork.");
    }
    var draft = WallpaperPresentation.Default with { ZoomPercent = 25, OffsetXPercent = 60 };
    Require(NativeWallpaperHost.PresentationRectangle(new(400, 400), new(200, 200),
      draft with { Fit = WallpaperFitMode.Fit }) == new RectangleF(195, 75, 50, 50),
      "Fill limits leaked into Fit.");
    var smart = draft with { Fit = WallpaperFitMode.SmartFill };
    var borders = new WallpaperBorders(32, 0);
    Require(WallpaperPlaybackSizing.Required(new Size(3840, 2160), new Size(1280, 720), smart, borders) ==
      new Size(2560, 1440), "Playback sizing ignored pixels discarded with the side bars.");
  }

  private static void EmbeddedBorders()
  {
    const int side = WallpaperBorders.Side;
    static byte[] Frame(int left, int right, int top, int bottom)
    {
      var pixels = new byte[side * side * 4];
      for (var y = 0; y < side; y++)
      for (var x = 0; x < side; x++)
      {
        int i = (y * side + x) * 4;
        pixels[i + 3] = 255;
        pixels[i + 1] = x >= left && x < side - right && y >= top && y < side - bottom ? (byte)225 : (byte)8;
      }
      return pixels;
    }
    Require(WallpaperBorders.Detect(new byte[side * side * 4]) is null &&
      WallpaperBorders.Detect(Frame(0, 0, 0, 0)) == new WallpaperBorders(),
      "An empty fade or borderless image was cropped.");
    Require(WallpaperBorders.Detect(Frame(20, 0, 0, 0)) == new WallpaperBorders(20, 0, 0, 0) &&
      WallpaperBorders.Detect(Frame(0, 0, 10, 35)) == new WallpaperBorders(0, 0, 10, 35) &&
      WallpaperBorders.Detect(Frame(19, 20, 12, 12)) == new WallpaperBorders(19, 20, 12, 12),
      "Independent near-black strips lost their individual widths.");
    using var surface = new WallpaperPreviewSurface();
    var image = WpfImaging.BitmapSource.Create(side, side, 96, 96, WpfMedia.PixelFormats.Pbgra32, null,
      Frame(0, 0, 32, 32), side * 4);
    Require(surface.TrySetStaticPreview(image), "Could not load the letterbox fixture.");
    surface.ReferencePixelSize = new Size(1024, 1024);
    int Green(int y) => ManagerA7PresentationSelfTest.RenderPixel(surface, 64, 64, 32, y).G;
    Require(Green(3) < 20, "Default Fill cropped embedded artwork without opting in.");
    foreach (var mode in new[] { WallpaperFitMode.SmartFill, WallpaperFitMode.MirrorFit })
    {
      surface.SetPresentation(new WallpaperPresentation(25, mode));
      Require(Green(3) > 180 && Green(32) > 180 && Green(60) > 180, $"{mode} left a black band.");
      surface.CanvasRegion = new System.Windows.Rect(0, .75, .25, .25);
      Require(Green(32) > 180, "Expanded canvas lost the effective artwork bounds.");
      surface.CanvasRegion = System.Windows.Rect.Empty;
    }
    surface.SetPresentation(WallpaperPresentation.Default);
    Require(Green(3) < 20 && surface.SourcePixelSize == new Size(side, side),
      "Leaving smart framing modified the original source or retained a crop.");
  }

  private static void Preferences()
  {
    foreach (var mode in Enum.GetValues<WallpaperFitMode>())
    {
      using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { schemaVersion = 1, fit = mode.ToString() }));
      Require(WallpaperPresentation.ReadStoredFit(json.RootElement) == mode, "A valid persisted mode was lost on restart.");
      var draft = new WallpaperPresentation(30, mode) { ZoomPercent = 54, OffsetXPercent = -88, OffsetYPercent = 90 };
      using var stored = JsonDocument.Parse(WallpaperPresentationStorage.Serialize(draft));
      Require(WallpaperPresentationStorage.Read(stored.RootElement) == draft, "Layout limits overwrote saved composition.");
    }
    foreach (var invalid in new[]
    {
      "null", "[]", "{}", "{\"schemaVersion\":2,\"fit\":\"Tile\"}",
      "{\"schemaVersion\":1e100,\"fit\":\"Tile\"}", "{\"schemaVersion\":\"1\",\"fit\":\"Fit\"}",
      "{\"schemaVersion\":1,\"fit\":4}", "{\"schemaVersion\":1,\"fit\":\"4\"}",
      "{\"schemaVersion\":1,\"fit\":\"Fit, Tile\"}", "{\"schemaVersion\":1,\"fit\":\"Unknown\"}",
      "{\"schemaVersion\":1,\"fit\":null}", "{\"schemaVersion\":1,\"fit\":true}",
    })
    {
      using var json = JsonDocument.Parse(invalid);
      Require(WallpaperPresentation.ReadStoredFit(json.RootElement) == WallpaperFitMode.Fill,
        "An invalid saved mode did not fall back to Fill.");
    }
  }

  private static void Rendering()
  {
    // Give each sample a solid interior, away from GDI+ interpolation at colour boundaries.
    const int block = 4;
    using var pattern = new Bitmap(4 * block, 2 * block, PixelFormat.Format32bppArgb);
    var colors = new[] { Color.Red, Color.Lime, Color.Blue, Color.White, Color.Yellow, Color.Cyan, Color.Magenta, Color.Black };
    var drawing = new WpfMedia.DrawingGroup();
    using (var context = drawing.Open())
    {
      for (var y = 0; y < 2; y++)
        for (var x = 0; x < 4; x++)
        {
          var color = colors[y * 4 + x];
          for (var dy = 0; dy < block; dy++)
            for (var dx = 0; dx < block; dx++)
              pattern.SetPixel(x * block + dx, y * block + dy, color);
          context.DrawRectangle(new WpfMedia.SolidColorBrush(WpfMedia.Color.FromArgb(color.A, color.R, color.G, color.B)),
            null, new System.Windows.Rect(x * block, y * block, block, block));
        }
    }
    // Include one whole reflection on either side of the fitted image at 2x scale.
    // A narrow margin repeats only the edge row, which also looks like Stretch.
    var target = new Size(pattern.Width * 2, pattern.Height * 6);
    var imageFingerprints = new HashSet<string>();
    var videoBrushFingerprints = new HashSet<string>();
    foreach (var mode in Enum.GetValues<WallpaperFitMode>())
    {
      using var bitmap = new Bitmap(target.Width, target.Height);
      using (var graphics = Graphics.FromImage(bitmap))
        NativeWallpaperHost.DrawPresentedImage(graphics, pattern, target, mode);
      var imagePixels = Pixels(bitmap);
      var videoPixels = RenderBrush(drawing, pattern.Size, target, mode, 1);
      imageFingerprints.Add(string.Join(',', imagePixels.Select(color => color.ToArgb())));
      videoBrushFingerprints.Add(string.Join(',', videoPixels.Select(color => color.ToArgb())));
      if (mode == WallpaperFitMode.Tile)
      {
        for (var y = 0; y < target.Height; y++)
          for (var x = 0; x < target.Width; x++)
          {
            var expected = pattern.GetPixel(x % pattern.Width, y % pattern.Height);
            Close(imagePixels[y * target.Width + x], expected, "Image tiles do not repeat at original pixel size.");
            Close(videoPixels[y * target.Width + x], expected, "Video brush tiles do not repeat at original pixel size.");
          }
      }
      if (mode == WallpaperFitMode.Center)
      {
        Close(imagePixels[0], Color.Black, "Centered image must leave uncovered bounds black.");
        Close(videoPixels[0], Color.Black, "Centered video must leave uncovered bounds black.");
        for (var y = 0; y < pattern.Height; y++)
          for (var x = 0; x < pattern.Width; x++)
          {
            var index = (y + (target.Height - pattern.Height) / 2) * target.Width + x + (target.Width - pattern.Width) / 2;
            Close(imagePixels[index], pattern.GetPixel(x, y), "Centered image pixels were scaled.");
            Close(videoPixels[index], pattern.GetPixel(x, y), "Centered video pixels were scaled.");
          }
      }
      if (mode == WallpaperFitMode.MirrorFit)
      {
        foreach (var rendered in new[] { imagePixels, videoPixels })
        {
          var expected = new[] { Color.Yellow, Color.Red, Color.Red, Color.Yellow, Color.Yellow, Color.Red };
          for (var row = 0; row < expected.Length; row++)
          {
            var index = (row * 2 * block + block) * target.Width + block;
            Close(rendered[index], expected[row], $"Incorrect reflection at block {row}.");
          }
        }
      }
      if (mode == WallpaperFitMode.Fit)
      {
        Close(imagePixels[0], Color.Black, "Fit did not retain its upper margin.");
        Close(videoPixels[0], Color.Black, "Video Fit did not retain its upper margin.");
      }
    }
    // Only SmartFill and Fill coincide on an unpadded source.
    Require(imageFingerprints.Count == 6 && videoBrushFingerprints.Count == 6,
      $"Expected six distinct layouts. Image: {imageFingerprints.Count}, video: {videoBrushFingerprints.Count}.");

    foreach (var scale in new[] { 1.25, 1.5, 2d, 3d })
    {
      foreach (var mode in new[] { WallpaperFitMode.Center, WallpaperFitMode.Tile })
      {
        var normal = RenderBrush(drawing, pattern.Size, new Size(24, 18), mode, 1);
        var scaled = RenderBrush(drawing, pattern.Size, new Size(24, 18), mode, scale);
        for (var index = 0; index < normal.Length; index++)
          Close(scaled[index], normal[index], "Display DPI changed original-size video geometry.");
      }
    }
    var resized = NativeWallpaperHost.CreatePresentationBrush(drawing, pattern.Size, new Size(24, 16), WallpaperFitMode.Stretch);
    Require(resized.Viewport == new System.Windows.Rect(0, 0, 24, 16), "Resizing left stale video geometry.");
  }

  private static void OriginalImages(string fixture)
  {
    var path = Path.Combine(fixture, "original.png");
    using (var original = new Bitmap(2048, 1536))
    {
      using (var graphics = Graphics.FromImage(original)) graphics.Clear(Color.CornflowerBlue);
      original.Save(path, ImageFormat.Png);
    }
    using (var decoded = Task.Run(() => NativeWallpaperHost.LoadOriginalImage(path)).GetAwaiter().GetResult())
    {
      Require(decoded.Size == new Size(2048, 1536), "Full-size media was replaced by a window thumbnail.");
      Require(NativeWallpaperHost.PresentationRectangle(decoded.Size, new Size(128, 72), WallpaperFitMode.Center).Size ==
        new SizeF(2048, 1536), "Center lost the original dimensions for a large image.");
      using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    var oriented = Path.Combine(fixture, "oriented.jpg");
    var metadata = new WpfImaging.BitmapMetadata("jpg");
    metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
    var pixels = Enumerable.Repeat((byte)255, 40 * 20 * 4).ToArray();
    var source = WpfImaging.BitmapSource.Create(40, 20, 96, 96, WpfMedia.PixelFormats.Bgra32, null, pixels, 40 * 4);
    var encoder = new WpfImaging.JpegBitmapEncoder();
    encoder.Frames.Add(WpfImaging.BitmapFrame.Create(source, null, metadata, null));
    using (var output = File.Create(oriented)) encoder.Save(output);
    using (var decoded = NativeWallpaperHost.LoadOriginalImage(oriented))
      Require(decoded.Size == new Size(20, 40), "EXIF orientation was lost by original-size decoding.");

    var overDimension = Path.Combine(fixture, "over-dimension.png");
    var alteredHeader = File.ReadAllBytes(path);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(alteredHeader.AsSpan(16, 4), 20000);
    uint crc = uint.MaxValue;
    foreach (var value in alteredHeader.AsSpan(12, 17))
    {
      crc ^= value;
      for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
    }
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(alteredHeader.AsSpan(29, 4), ~crc);
    File.WriteAllBytes(overDimension, alteredHeader);
    Throws<InvalidDataException>(() => { using var ignored = NativeWallpaperHost.LoadOriginalImage(overDimension); });

    var oversized = Path.Combine(fixture, "too-large.png");
    using (var file = File.Create(oversized)) file.SetLength(RenderedSceneFiles.MaximumBytes + 1);
    Throws<InvalidDataException>(() => { using var ignored = NativeWallpaperHost.LoadOriginalImage(oversized); });
    var malformed = Path.Combine(fixture, "broken.png");
    File.WriteAllText(malformed, "not image data");
    var failed = false;
    try { using var ignored = NativeWallpaperHost.LoadOriginalImage(malformed); }
    catch (Exception exception) when (exception is NotSupportedException or IOException or ArgumentException) { failed = true; }
    Require(failed, "Invalid image data was reported as a usable wallpaper.");
  }

  private static Color[] RenderBrush(WpfMedia.Drawing drawing, Size source, Size target, WallpaperFitMode mode, double scale)
  {
    var visual = new WpfMedia.DrawingVisual();
    using (var context = visual.RenderOpen())
    {
      var rectangle = new System.Windows.Rect(0, 0, target.Width / scale, target.Height / scale);
      context.DrawRectangle(WpfMedia.Brushes.Black, null, rectangle);
      context.DrawRectangle(NativeWallpaperHost.CreatePresentationBrush(drawing, source, target, mode, scale, scale), null, rectangle);
    }
    var bitmap = new WpfImaging.RenderTargetBitmap(target.Width, target.Height, 96 * scale, 96 * scale, WpfMedia.PixelFormats.Pbgra32);
    bitmap.Render(visual);
    var bytes = new byte[target.Width * target.Height * 4];
    bitmap.CopyPixels(bytes, target.Width * 4, 0);
    return Enumerable.Range(0, target.Width * target.Height)
      .Select(index => Color.FromArgb(bytes[index * 4 + 3], bytes[index * 4 + 2], bytes[index * 4 + 1], bytes[index * 4])).ToArray();
  }

  private static Color[] Pixels(Bitmap image) => Enumerable.Range(0, image.Width * image.Height)
    .Select(index => image.GetPixel(index % image.Width, index / image.Width)).ToArray();

  private static void Close(Color actual, Color expected, string message)
  {
    Require(Math.Abs(actual.A - expected.A) <= 3 && Math.Abs(actual.R - expected.R) <= 3 &&
      Math.Abs(actual.G - expected.G) <= 3 && Math.Abs(actual.B - expected.B) <= 3,
      message + $" Expected {expected}, got {actual}.");
  }

  private static void Throws<TException>(Action action) where TException : Exception
  {
    try { action(); }
    catch (TException) { return; }
    throw new InvalidOperationException("Expected " + typeof(TException).Name + " for invalid presentation input.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}
