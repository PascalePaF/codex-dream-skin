using System.Windows.Media;
using System.Windows.Media.Imaging;
using Brushes = System.Windows.Media.Brushes;

namespace CodexDreamSkin.Manager;

// This file is linked into both the manager and Setup. Each executable embeds
// the same two assets under these names; no installed path or download is used.
internal static class BrandResources
{
  public const string Name = "codex dream skin";
  private const string LogoResource = "DreamSkin.Brand.Logo.png";
  private const string IconResource = "DreamSkin.Brand.Icon.ico";
  private static readonly Lazy<byte[]?> LogoBytes = new(() => ReadAsset(LogoResource, 8 * 1024 * 1024));
  private static readonly Lazy<byte[]?> IconBytes = new(() => ReadAsset(IconResource, 2 * 1024 * 1024));
  private static readonly Lazy<ImageSource> LogoImage = new(() => Decode(LogoBytes.Value) ?? FallbackLogo());
  private static readonly Lazy<ImageSource> IconImage = new(() => Decode(IconBytes.Value) ?? Logo);
  private static readonly Lazy<ImageSource> LightCaption = new(() => CreateCaptionLogo(isLight: true));
  private static readonly Lazy<ImageSource> DarkCaption = new(() => CreateCaptionLogo(isLight: false));

  public static ImageSource Logo => LogoImage.Value;
  public static ImageSource WindowIcon => IconImage.Value;
  public static ImageSource CaptionLogo(bool isLight) => (isLight ? LightCaption : DarkCaption).Value;
  public static string Title(string? subtitle = null) => string.IsNullOrWhiteSpace(subtitle)
    ? Name : Name + " · " + subtitle.Trim();

  // The caller owns and disposes this clone. It does not depend on a closed
  // resource stream, and disposing a tray cannot invalidate another window.
  public static System.Drawing.Icon CreateTrayIcon()
  {
    if (IconBytes.Value is not { } bytes) return (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
    using var stream = new MemoryStream(bytes, writable: false);
    using var icon = new System.Drawing.Icon(stream, 32, 32);
    return (System.Drawing.Icon)icon.Clone();
  }

  internal static void ValidateEmbeddedAssets()
  {
    if (LogoBytes.Value is null || IconBytes.Value is null)
      throw new InvalidDataException("The executable is missing the codex dream skin brand assets.");
    if (Decode(LogoBytes.Value) is null || Decode(IconBytes.Value) is null)
      throw new InvalidDataException("The embedded brand images cannot be decoded.");
    using var icon = CreateTrayIcon();
    if (icon.Width < 16 || icon.Height < 16) throw new InvalidDataException("The embedded tray icon is too small.");
  }

  private static byte[]? ReadAsset(string name, int limit)
  {
    using var stream = typeof(BrandResources).Assembly.GetManifestResourceStream(name);
    if (stream is null) return null;
    if (stream.Length is <= 0 || stream.Length > limit) throw new InvalidDataException("Embedded brand asset exceeds its size limit.");
    var bytes = new byte[(int)stream.Length];
    stream.ReadExactly(bytes);
    return bytes;
  }

  private static ImageSource? Decode(byte[]? bytes)
  {
    if (bytes is null) return null;
    using var stream = new MemoryStream(bytes, writable: false);
    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
    if (decoder.Frames.Count == 0) return null;
    var frame = decoder.Frames.OrderByDescending(candidate => candidate.PixelWidth).First();
    if (frame.PixelWidth is < 1 or > 4096 || frame.PixelHeight is < 1 or > 4096 ||
        (long)frame.PixelWidth * frame.PixelHeight > 16_000_000)
      throw new InvalidDataException("Embedded brand image dimensions are invalid.");
    frame.Freeze();
    return frame;
  }

  // Use the same graphite artwork in both palettes. Map the source ink and
  // paper to the two endpoints, retaining the antialiased edges at title size.
  private static ImageSource CreateCaptionLogo(bool isLight)
  {
    if (Logo is not BitmapSource source) return Logo;
    var scale = Math.Min(1, 156d / Math.Max(source.PixelWidth, source.PixelHeight));
    var scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
    var gray = new FormatConvertedBitmap(scaled, PixelFormats.Gray8, null, 0);
    var pixels = new byte[gray.PixelWidth * gray.PixelHeight];
    gray.CopyPixels(pixels, gray.PixelWidth, 0);
    for (var i = 0; i < pixels.Length; i++)
    {
      var value = Math.Clamp((pixels[i] - 40) * 255 / (250 - 40), 0, 255);
      pixels[i] = (byte)(isLight ? value : 255 - value);
    }
    var result = BitmapSource.Create(gray.PixelWidth, gray.PixelHeight, 96, 96, PixelFormats.Gray8, null, pixels, gray.PixelWidth);
    result.Freeze();
    return result;
  }

  // Only used to keep a packaging/startup error readable if an asset is absent.
  // Release/self-test validation requires both real embedded assets above.
  private static ImageSource FallbackLogo()
  {
    var drawing = new DrawingGroup();
    using (var context = drawing.Open())
    {
      context.DrawRoundedRectangle(new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235)),
        null, new System.Windows.Rect(0, 0, 32, 32), 8, 8);
      var pen = new System.Windows.Media.Pen(Brushes.White, 2.5);
      context.DrawLine(pen, new System.Windows.Point(10, 10), new System.Windows.Point(22, 22));
      context.DrawLine(pen, new System.Windows.Point(22, 10), new System.Windows.Point(10, 22));
    }
    drawing.Freeze();
    var image = new DrawingImage(drawing);
    image.Freeze();
    return image;
  }
}
