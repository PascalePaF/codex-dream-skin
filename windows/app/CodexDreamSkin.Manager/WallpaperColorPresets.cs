using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal enum WallpaperColorPreset { Auto, Soft, Vivid }

internal static class WallpaperColorPresets
{
  // Batch confirmation only saves the color recipe. A crop, media choice or
  // playback edit still in Preview must not leak into the playback profile.
  // Exposure belongs to each profile (including an independent draft or a
  // running playlist snapshot). It is never part of the automatic recipe.
  internal static WallpaperPresentation WithColors(WallpaperPresentation target, WallpaperPresentation colors) => target with
  {
    Brightness = colors.Brightness, Gamma = colors.Gamma, Contrast = colors.Contrast,
    Highlights = colors.Highlights, Shadows = colors.Shadows, Whites = colors.Whites, Blacks = colors.Blacks,
    Hue = colors.Hue, Temperature = colors.Temperature, Tint = colors.Tint, Vibrance = colors.Vibrance, Saturation = colors.Saturation
  };

  internal static WallpaperPresentation Build(WallpaperPresentation original, WallpaperColorPreset preset, BitmapSource? image = null)
  {
    // Replace the color recipe as a unit. Layout, playback and window reveal
    // stay on this wallpaper even after switching between several looks.
    var neutral = WithColors(original, WallpaperPresentation.Default) with
      { Exposure = preset == WallpaperColorPreset.Auto ? original.Exposure : 0 };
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
    var gain = Math.Pow(2, neutral.Exposure);
    int Exposed(byte channel) => (int)Math.Min(255, Math.Round(channel * gain));
    var stepX = Math.Max(1, (width + 63) / 64);
    var stepY = Math.Max(1, (height + 63) / 64);
    for (var y = stepY / 2; y < height; y += stepY)
      for (var x = stepX / 2; x < width; x += stepX)
      {
        var i = y * stride + x * 4;
        int blue = Exposed(pixels[i]), green = Exposed(pixels[i + 1]), red = Exposed(pixels[i + 2]), alpha = pixels[i + 3];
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
    var middle = Percentile(.5);
    var light = Percentile(.9);
    var chroma = totalChroma / weight;
    // Lift midtones, gently for saturated colors or wide backlit scenes.
    // Dark-client compensation can drive even a midtone to white after
    // grading. Do not add gain to that intentionally amplified signal.
    var mapping = WallpaperImageEffects.DisplayMappingFor(neutral);
    var limit = chroma > 100 ? 4 : light - Percentile(.1) > 185 ? 6 : 9;
    var lift = light < 4 || mapping.X + mapping.Y > 1.000001 ? 0 :
      Math.Clamp((int)Math.Round((139 - middle) / 10d), 0, limit);
    if (lift == 0)
      return neutral with { Highlights = light >= 190 ? -3 : 0 };

    // The shader clamps each channel BEFORE selective adjustments. Pair
    // brightness b with contrast -2b so the affine stage maps x to
    // 2b + (1 - 2b)x, keeping the white point at 1 even on a backlit image.
    // Recover the highlight slope and black point with nonpositive tones.
    // Neither correction can push an exposed channel closer to clipping.
    var bias = lift / 50d;
    var slope = 1 - bias;
    var highlights = -(int)Math.Round(lift / slope);
    var blackLevel = bias + highlights / 50d * bias * bias * slope;
    var blacks = -(int)Math.Floor(200 * blackLevel / Math.Pow(slope, 4));
    return neutral with
    {
      Brightness = lift, Contrast = -2 * lift, Highlights = highlights, Blacks = blacks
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
