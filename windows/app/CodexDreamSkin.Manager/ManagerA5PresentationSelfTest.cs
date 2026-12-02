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
      Enum.GetValues<WallpaperFitMode>().Length == 5, "Existing fit identifiers changed.");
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

  private static void Preferences()
  {
    foreach (var mode in Enum.GetValues<WallpaperFitMode>())
    {
      using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { schemaVersion = 1, fit = mode.ToString() }));
      Require(WallpaperPresentation.ReadStoredFit(json.RootElement) == mode, "A valid persisted mode was lost on restart.");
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
    using var pattern = new Bitmap(4, 2, PixelFormat.Format32bppArgb);
    var colors = new[] { Color.Red, Color.Lime, Color.Blue, Color.White, Color.Yellow, Color.Cyan, Color.Magenta, Color.Black };
    var drawing = new WpfMedia.DrawingGroup();
    using (var context = drawing.Open())
    {
      for (var y = 0; y < 2; y++)
        for (var x = 0; x < 4; x++)
        {
          var color = colors[y * 4 + x];
          pattern.SetPixel(x, y, color);
          context.DrawRectangle(new WpfMedia.SolidColorBrush(WpfMedia.Color.FromArgb(color.A, color.R, color.G, color.B)),
            null, new System.Windows.Rect(x, y, 1, 1));
        }
    }
    var target = new Size(12, 10);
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
            var expected = pattern.GetPixel(x % 4, y % 2);
            Close(imagePixels[y * target.Width + x], expected, "Image tiles do not repeat at original pixel size.");
            Close(videoPixels[y * target.Width + x], expected, "Video brush tiles do not repeat at original pixel size.");
          }
      }
      if (mode == WallpaperFitMode.Center)
      {
        Close(imagePixels[0], Color.Black, "Centered image must leave uncovered bounds black.");
        Close(videoPixels[0], Color.Black, "Centered video must leave uncovered bounds black.");
        for (var y = 0; y < 2; y++)
          for (var x = 0; x < 4; x++)
          {
            Close(imagePixels[(y + 4) * 12 + x + 4], pattern.GetPixel(x, y), "Centered image pixels were scaled.");
            Close(videoPixels[(y + 4) * 12 + x + 4], pattern.GetPixel(x, y), "Centered video pixels were scaled.");
          }
      }
      if (mode == WallpaperFitMode.Fit)
      {
        Close(imagePixels[0], Color.Black, "Fit did not retain its upper margin.");
        Close(videoPixels[0], Color.Black, "Video Fit did not retain its upper margin.");
      }
    }
    Require(imageFingerprints.Count == 5 && videoBrushFingerprints.Count == 5,
      "Two fit options render identically rather than implementing separate modes.");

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
