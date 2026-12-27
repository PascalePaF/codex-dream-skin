using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Static GIF consumers share the same choice. A gradual fade can cross the
// video black-level threshold many frames before any picture is visible.
internal static class WorkshopGifCover
{
  internal static BitmapFrame Select(IList<BitmapFrame> frames, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    var first = frames[0];
    long area = (long)first.PixelWidth * first.PixelHeight;
    // Callers validate dimensions first. Bound both decoding and allocation
    // independently of the GIF's file size and declared number of frames.
    int count = Math.Min(frames.Count, 64);
    int samples = (int)Math.Min(Math.Min(count, 20), 24_000_000 / area);
    if (samples < 2) return first;
    int stride = checked(first.PixelWidth * 4);
    var buffer = new byte[stride * Math.Clamp(65536 / stride, 1, first.PixelHeight)];
    var opening = Measure(first, buffer, stride, token);
    if (opening.Peak > 32 || (opening.Peak > 8 && opening.Level >= 5)) return first;

    var best = first;
    double score = opening.Peak <= 8 ? 0 : opening.Level;
    for (int i = 1; i < samples; i++)
    {
      token.ThrowIfCancellationRequested();
      try
      {
        var frame = frames[i * (count - 1) / (samples - 1)];
        if (frame.PixelWidth != first.PixelWidth || frame.PixelHeight != first.PixelHeight) continue;
        if (frame.Metadata is BitmapMetadata meta &&
            (Convert.ToInt32(meta.GetQuery("/imgdesc/Left")) != 0 || Convert.ToInt32(meta.GetQuery("/imgdesc/Top")) != 0)) continue;
        var next = Measure(frame, buffer, stride, token);
        // Transparent delta frames need their predecessors. Never use them in isolation.
        if (!next.Opaque || next.Peak <= 8 || next.Level <= score) continue;
        best = frame;
        score = next.Level;
      }
      catch (Exception error) when (WallpaperStill.Unavailable(error) || error is ArgumentException or InvalidOperationException)
      { /* A damaged optional frame should not discard a readable cover. */ }
    }
    return best;
  }

  private static (int Peak, double Level, bool Opaque) Measure(BitmapSource source, byte[] buffer, int stride, CancellationToken token)
  {
    var pixels = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
    int peak = 0, rows = buffer.Length / stride;
    bool opaque = true;
    long total = 0;
    for (int y = 0; y < pixels.PixelHeight; y += rows)
    {
      token.ThrowIfCancellationRequested();
      int height = Math.Min(rows, pixels.PixelHeight - y);
      pixels.CopyPixels(new System.Windows.Int32Rect(0, y, pixels.PixelWidth, height), buffer, stride, 0);
      for (int p = 0; p < height * stride; p += 4)
      {
        int value = Math.Max(buffer[p], Math.Max(buffer[p + 1], buffer[p + 2]));
        peak = Math.Max(peak, value);
        opaque &= buffer[p + 3] == 255;
        // Limit the influence of isolated bright pixels and near-white flashes.
        total += Math.Min(80, Math.Min(value, 255 - Math.Min(buffer[p], Math.Min(buffer[p + 1], buffer[p + 2]))));
      }
    }
    return (peak, total / ((double)pixels.PixelWidth * pixels.PixelHeight), opaque);
  }
}
