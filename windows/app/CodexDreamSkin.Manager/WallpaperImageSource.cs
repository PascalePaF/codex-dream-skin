using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal sealed record WallpaperImageSource(Imaging.BitmapSource Pixels, Size OriginalSize)
{
  // Decode at source resolution for the applied wallpaper and the expanded canvas.
  // Compact views supply a display bound. Keep logical source geometry independent of decoded pixels.
  internal static WallpaperImageSource Read(string path, Size bounds = default, bool cover = false, CancellationToken token = default)
  {
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (stream.Length is < 1 or > RenderedSceneFiles.MaximumBytes)
      throw new InvalidDataException("整窗图片必须为非空文件且不能超过 64 MB。");
    var decoder = Imaging.BitmapDecoder.Create(stream, Imaging.BitmapCreateOptions.PreservePixelFormat, Imaging.BitmapCacheOption.OnDemand);
    if (decoder.Frames.Count == 0) throw new InvalidDataException("图片没有可以显示的画面。");
    var frame = decoder.Frames[0];
    var size = new Size(frame.PixelWidth, frame.PixelHeight);
    NativeWallpaperHost.ValidateSourceSize(size);
    var orientation = ReadOrientation(frame);
    var original = orientation >= 5 ? new Size(size.Height, size.Width) : size;
    var scale = 1d;
    if (bounds.Width > 0 && bounds.Height > 0)
    {
      var x = bounds.Width / (double)original.Width;
      var y = bounds.Height / (double)original.Height;
      scale = Math.Min(1, cover ? Math.Max(x, y) : Math.Min(x, y));
    }
    if (decoder is Imaging.GifBitmapDecoder && WorkshopGifCover.Select(decoder.Frames, token) is { } chosen &&
        !ReferenceEquals(chosen, frame))
    {
      Imaging.BitmapSource selected = new Imaging.FormatConvertedBitmap(chosen, Media.PixelFormats.Pbgra32, null, 0);
      if (scale < 1) selected = new Imaging.TransformedBitmap(selected, new Media.ScaleTransform(
        Math.Max(1d / size.Width, scale), Math.Max(1d / size.Height, scale)));
      // Materialize only the requested size before the source stream closes.
      token.ThrowIfCancellationRequested();
      int stride = checked(selected.PixelWidth * 4);
      var data = new byte[checked(stride * selected.PixelHeight)];
      selected.CopyPixels(data, stride, 0);
      var detached = Imaging.BitmapSource.Create(selected.PixelWidth, selected.PixelHeight, 96, 96,
        Media.PixelFormats.Pbgra32, null, data, stride);
      detached.Freeze();
      return new WallpaperImageSource(detached, original);
    }
    stream.Position = 0;
    var bitmap = new Imaging.BitmapImage();
    bitmap.BeginInit();
    bitmap.CacheOption = Imaging.BitmapCacheOption.OnLoad;
    bitmap.StreamSource = stream;
    if (scale < 1)
    {
      // One axis lets WIC preserve the aspect ratio and use decoder-native scaling.
      if (size.Width >= size.Height) bitmap.DecodePixelWidth = Math.Max(1, (int)Math.Round(size.Width * scale));
      else bitmap.DecodePixelHeight = Math.Max(1, (int)Math.Round(size.Height * scale));
    }
    bitmap.EndInit();
    bitmap.Freeze();
    Imaging.BitmapSource pixels = bitmap;
    if (orientation != 1)
    {
      var matrix = orientation switch
      {
        2 => new Media.Matrix(-1, 0, 0, 1, 0, 0),
        3 => new Media.Matrix(-1, 0, 0, -1, 0, 0),
        4 => new Media.Matrix(1, 0, 0, -1, 0, 0),
        5 => new Media.Matrix(0, 1, 1, 0, 0, 0),
        6 => new Media.Matrix(0, 1, -1, 0, 0, 0),
        7 => new Media.Matrix(0, -1, -1, 0, 0, 0),
        _ => new Media.Matrix(0, -1, 1, 0, 0, 0),
      };
      pixels = new Imaging.TransformedBitmap(bitmap, new Media.MatrixTransform(matrix));
      pixels.Freeze();
    }
    return new WallpaperImageSource(pixels, original);
  }

  private static int ReadOrientation(Imaging.BitmapFrame frame)
  {
    try
    {
      if (frame.Metadata is not Imaging.BitmapMetadata metadata) return 1;
      foreach (var query in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}" })
      {
        if (!metadata.ContainsQuery(query)) continue;
        var value = Convert.ToUInt16(metadata.GetQuery(query), System.Globalization.CultureInfo.InvariantCulture);
        if (value is >= 1 and <= 8) return value;
      }
    }
    catch (Exception error) when (error is NotSupportedException or ArgumentException or InvalidOperationException or OverflowException or InvalidCastException or FormatException or System.Runtime.InteropServices.COMException) { }
    return 1;
  }
}
