using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal enum WallpaperColorPreset { Auto, Soft, Vivid }

internal static class WallpaperColorPresets
{
  // Batch confirmation only saves the color recipe. A crop, media choice or
  // playback edit still in Preview must not leak into the playback profile.
  internal static WallpaperPresentation WithColors(WallpaperPresentation target, WallpaperPresentation colors) => target with
  {
    Exposure = colors.Exposure, Brightness = colors.Brightness, Gamma = colors.Gamma, Contrast = colors.Contrast,
    Highlights = colors.Highlights, Shadows = colors.Shadows, Whites = colors.Whites, Blacks = colors.Blacks,
    Hue = colors.Hue, Temperature = colors.Temperature, Tint = colors.Tint, Vibrance = colors.Vibrance, Saturation = colors.Saturation
  };

  internal static WallpaperPresentation Build(WallpaperPresentation original, WallpaperColorPreset preset, BitmapSource? image = null)
  {
    // Replace the color recipe as a unit. Layout, playback and window reveal
    // stay on this wallpaper even after switching between several looks.
    var neutral = WithColors(original, WallpaperPresentation.Default);
    return preset switch
    {
      WallpaperColorPreset.Soft => neutral with { Contrast = -10, Highlights = -15, Shadows = 12, Temperature = 5, Saturation = -6 },
      WallpaperColorPreset.Vivid => neutral with { Contrast = 9, Highlights = -8, Shadows = 5, Vibrance = 22, Saturation = 4 },
      WallpaperColorPreset.Auto => Analyze(neutral, image),
      _ => throw new ArgumentOutOfRangeException(nameof(preset))
    };
  }

  private static WallpaperPresentation Analyze(WallpaperPresentation neutral, BitmapSource? image)
  {
    if (image is null || image.PixelWidth is <= 0 or > WallpaperThumbnailCache.PixelLimit ||
        image.PixelHeight is <= 0 or > WallpaperThumbnailCache.PixelLimit)
      throw new InvalidDataException("暂无可分析的预览图，可以先选「柔和」或「鲜明」。");
    var source = image.Format == PixelFormats.Bgra32 ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
    var width = source.PixelWidth;
    var height = source.PixelHeight;
    var stride = checked(width * 4);
    var pixels = new byte[checked(stride * height)];
    source.CopyPixels(pixels, stride, 0);

    // Use a small regular sample from the original thumbnail. Ignore invisible
    // pixels and weight partially transparent samples by their actual coverage.
    var histogram = new int[256];
    var weight = 0;
    var totalChroma = 0.0;
    var stepX = Math.Max(1, (width + 63) / 64);
    var stepY = Math.Max(1, (height + 63) / 64);
    for (var y = stepY / 2; y < height; y += stepY)
      for (var x = stepX / 2; x < width; x += stepX)
      {
        var i = y * stride + x * 4;
        int blue = pixels[i], green = pixels[i + 1], red = pixels[i + 2], alpha = pixels[i + 3];
        if (alpha < 16) continue;
        var luminance = (54 * red + 183 * green + 19 * blue + 128) >> 8;
        histogram[luminance] += alpha;
        weight += alpha;
        totalChroma += alpha * (Math.Max(red, Math.Max(green, blue)) - Math.Min(red, Math.Min(green, blue)));
      }
    if (weight == 0) throw new InvalidDataException("预览图没有可分析的可见像素，可以先选「柔和」或「鲜明」。");

    int Percentile(double fraction)
    {
      var threshold = weight * fraction;
      var sum = 0;
      for (var value = 0; value < histogram.Length; value++)
      {
        sum += histogram[value];
        if (sum >= threshold) return value;
      }
      return 255;
    }
    var dark = Percentile(.1);
    var middle = Percentile(.5);
    var light = Percentile(.9);
    var chroma = totalChroma / weight;
    // Conservative bounds keep night scenes dark and snow scenes bright.
    return neutral with
    {
      Exposure = Math.Round(Math.Clamp(.55 * Math.Log2(116.0 / Math.Max(1, middle)), -.6, .8), 1),
      Contrast = Math.Clamp((175 - (light - dark)) / 12, -4, 12),
      Highlights = -Math.Clamp((light - 205) / 2, 0, 22),
      Shadows = Math.Clamp((55 - dark) / 2, 0, 22),
      Vibrance = chroma < 4 ? 0 : Math.Clamp((int)Math.Round((80 - chroma) / 4), 0, 16)
    };
  }
}

internal sealed partial class ManagerViewModel
{
  private long _presetRequest;

  internal async Task RecommendColorsAsync(WallpaperColorPreset preset)
  {
    if (SelectedWallpaper is not { } card || _disposed) return;
    var request = ++_presetRequest;
    var revision = _draftRevision;
    var thumbnailRevision = card.ThumbnailRevision;
    try
    {
      if (preset == WallpaperColorPreset.Auto && card.Thumbnail is null)
        await _thumbnails.EnsureThumbnailAsync(card, priority: true);
      if (_disposed || request != _presetRequest || _draftRevision != revision ||
          card.ThumbnailRevision != thumbnailRevision || !ReferenceEquals(card, SelectedWallpaper)) return;
      var next = WallpaperColorPresets.Build(_draft, preset, card.Thumbnail as BitmapSource);
      FinishSettingsEdit();
      SetDraft(next, notifyAll: true);
    }
    catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException)
    { ReportError(error); }
  }
}
