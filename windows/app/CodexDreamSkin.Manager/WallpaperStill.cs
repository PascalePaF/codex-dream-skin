using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Zeroed captures and the small black-level offsets introduced by video codecs
// are candidates for another sample. Never reject a user's image for being dark.
internal static class WallpaperStill
{
  internal static bool Unavailable(Exception error) => error is IOException or InvalidDataException or
    UnauthorizedAccessException or FormatException or NotSupportedException or System.Runtime.InteropServices.ExternalException;

  internal static bool Blank(WallpaperRenderedScene still, CancellationToken token)
  {
    SettingsStore.EnsureNoReparsePoints(still.Path);
    using var stream = new FileStream(still.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
    var png = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
    return Blank(png.Frames[0], token);
  }

  internal static bool Blank(WallpaperCaptureFrame frame) =>
    frame.IsFullyTransparent || frame.IsOpaqueBlack || Blank(frame.BgraPixels);

  // MF RGB32 uses the fourth byte for padding. WIC BGRA uses it as alpha.
  internal static bool BlankRgb32(ReadOnlySpan<byte> row) => Blank(row, ignoreAlpha: true);

  private static bool Blank(ReadOnlySpan<byte> data, bool ignoreAlpha = false)
  {
    for (int i = 0; i < data.Length; i += 4)
      if ((ignoreAlpha || data[i + 3] > 0) && (data[i] > 8 || data[i + 1] > 8 || data[i + 2] > 8)) return false;
    return true;
  }

  internal static bool Blank(BitmapSource source, CancellationToken token)
  {
    // Read sequential strips. For an ordinary picture the very first strip
    // usually suffices, and an 8K image never needs a second full-size buffer.
    token.ThrowIfCancellationRequested();
    var image = source.Format == PixelFormats.Pbgra32 || source.Format == PixelFormats.Bgra32
      ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
    int stride = checked(image.PixelWidth * 4);
    int rows = Math.Clamp(65536 / stride, 1, image.PixelHeight);
    var data = new byte[checked(rows * stride)];
    for (int y = 0; y < image.PixelHeight; y += rows)
    {
      token.ThrowIfCancellationRequested();
      int count = Math.Min(rows, image.PixelHeight - y);
      image.CopyPixels(new System.Windows.Int32Rect(0, y, image.PixelWidth, count), data, stride, 0);
      if (!Blank(data.AsSpan(0, count * stride))) return false;
    }
    return true;
  }
}
