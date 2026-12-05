using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CodexDreamSkin.Manager;

internal static class ShellThumbnail
{
  internal static System.Windows.Media.Imaging.BitmapSource? GetSource(string path, int width, int height)
  {
    if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
    if (WallpaperCatalog.GetKind(path) != WallpaperKind.Video)
    {
      try
      {
        var pixels = WallpaperImageSource.Read(path, new Size(width, height)).Pixels;
        if (pixels.Format == System.Windows.Media.PixelFormats.Pbgra32) return pixels;
        var converted = new System.Windows.Media.Imaging.FormatConvertedBitmap(pixels, System.Windows.Media.PixelFormats.Pbgra32, null, 0);
        converted.Freeze();
        return converted;
      }
      catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or
        InvalidOperationException or ArgumentException or ExternalException)
      { /* Some image formats are only available through Explorer's installed decoder. */ }
    }
    using var image = Get(path, width, height) as Bitmap;
    if (image is null) return null;
    var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
    try
    {
      var source = System.Windows.Media.Imaging.BitmapSource.Create(image.Width, image.Height, 96, 96,
        System.Windows.Media.PixelFormats.Pbgra32, null, data.Scan0, checked(data.Stride * image.Height), data.Stride);
      source.Freeze(); return source;
    }
    finally { image.UnlockBits(data); }
  }

  [Flags]
  private enum ThumbnailOptions
  {
    BiggerSizeOk = 0x1,
    ThumbnailOnly = 0x8,
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct NativeSize
  {
    public int Width;
    public int Height;
  }

  [ComImport]
  [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
  [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  private interface IShellItemImageFactory
  {
    void GetImage(
      [In] NativeSize size,
      [In] ThumbnailOptions flags,
      out IntPtr bitmapHandle);
  }

  [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
  private static extern void SHCreateItemFromParsingName(
    [MarshalAs(UnmanagedType.LPWStr)] string path,
    IntPtr bindingContext,
    [In] ref Guid interfaceId,
    [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory imageFactory);

  [DllImport("gdi32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool DeleteObject(IntPtr handle);

  public static Image? Get(string path, int width, int height)
  {
    if (width <= 0 || height <= 0)
    {
      throw new ArgumentOutOfRangeException(nameof(width), "缩略图尺寸必须大于零。");
    }
    // Decode still images first. Explorer's cached thumbnail can already be
    // cropped or padded before PictureBox.Zoom receives it.
    if (WallpaperCatalog.GetKind(path) != WallpaperKind.Video)
    {
      try
      {
        using var original = Image.FromFile(path);
        ApplyOrientation(original);
        return ResizeToFit(original, width, height);
      }
      catch (Exception exception) when (exception is ArgumentException or
        IOException or UnauthorizedAccessException or ExternalException or OutOfMemoryException)
      {
        // WebP and shell-only formats can still use their installed decoder.
      }
    }
    IShellItemImageFactory? factory = null;
    var bitmapHandle = IntPtr.Zero;
    try
    {
      var id = typeof(IShellItemImageFactory).GUID;
      SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out factory);
      factory.GetImage(
        new NativeSize { Width = width, Height = height },
        ThumbnailOptions.ThumbnailOnly | ThumbnailOptions.BiggerSizeOk,
        out bitmapHandle);
      using var source = Image.FromHbitmap(bitmapHandle);
      return ResizeToFit(source, width, height);
    }
    catch
    {
      return null;
    }
    finally
    {
      if (bitmapHandle != IntPtr.Zero) DeleteObject(bitmapHandle);
      if (factory is not null) Marshal.FinalReleaseComObject(factory);
    }
  }

  internal static Bitmap ResizeToFit(Image source, int width, int height)
  {
    var ratio = Math.Min(1d, Math.Min(width / (double)source.Width, height / (double)source.Height));
    var size = new Size(Math.Max(1, (int)Math.Round(source.Width * ratio)),
      Math.Max(1, (int)Math.Round(source.Height * ratio)));
    var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
    try
    {
      using var graphics = Graphics.FromImage(result);
      graphics.CompositingMode = CompositingMode.SourceCopy;
      graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
      graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
      using var attributes = new ImageAttributes();
      attributes.SetWrapMode(WrapMode.TileFlipXY);
      graphics.DrawImage(source, new Rectangle(Point.Empty, size), 0, 0,
        source.Width, source.Height, GraphicsUnit.Pixel, attributes);
      return result;
    }
    catch
    {
      result.Dispose();
      throw;
    }
  }

  private static void ApplyOrientation(Image image)
  {
    const int orientationId = 0x112;
    if (!image.PropertyIdList.Contains(orientationId)) return;
    var value = image.GetPropertyItem(orientationId)?.Value;
    if (value is not { Length: >= 2 }) return;
    var rotation = BitConverter.ToUInt16(value, 0) switch
    {
      2 => RotateFlipType.RotateNoneFlipX,
      3 => RotateFlipType.Rotate180FlipNone,
      4 => RotateFlipType.Rotate180FlipX,
      5 => RotateFlipType.Rotate90FlipX,
      6 => RotateFlipType.Rotate90FlipNone,
      7 => RotateFlipType.Rotate270FlipX,
      8 => RotateFlipType.Rotate270FlipNone,
      _ => RotateFlipType.RotateNoneFlipNone,
    };
    image.RotateFlip(rotation);
  }
}
