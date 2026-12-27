using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

// Keep schema 1 and its original fields readable by A5/A6. Advanced values are
// optional and default independently, so an older preference file is unchanged.
internal static class WallpaperPresentationStorage
{
  private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

  internal static bool IsOptionalCropField(Type type, string name) =>
    type == typeof(WallpaperPresentation) && name is "cropLeftPercent" or "cropRightPercent" or "cropTopPercent" or "cropBottomPercent";

  public static string Serialize(WallpaperPresentation value)
  {
    value.Validate();
    return JsonSerializer.Serialize(new
    {
      schemaVersion = 1, revealPercent = value.RevealPercent, fit = value.Fit.ToString(), displayMode = value.DisplayMode.ToString(),
      zoomPercent = value.ZoomPercent, offsetXPercent = value.OffsetXPercent, offsetYPercent = value.OffsetYPercent,
      exposure = value.Exposure, temperature = value.Temperature, tint = value.Tint,
      highlights = value.Highlights, shadows = value.Shadows, whites = value.Whites, blacks = value.Blacks, vibrance = value.Vibrance,
      brightness = value.Brightness, contrast = value.Contrast, saturation = value.Saturation, hue = value.Hue,
      gamma = value.Gamma, mediaMode = value.MediaMode.ToString(), playbackSpeed = value.PlaybackSpeed, isMuted = value.IsMuted,
      pauseWhenFullscreen = value.PauseWhenFullscreen, pauseOnBattery = value.PauseOnBattery,
      // A35 hands off a hash of these bytes during an in-place update.
      cropLeftPercent = value.HasManualCrop ? value.CropLeftPercent : (double?)null,
      cropRightPercent = value.HasManualCrop ? value.CropRightPercent : (double?)null,
      cropTopPercent = value.HasManualCrop ? value.CropTopPercent : (double?)null,
      cropBottomPercent = value.HasManualCrop ? value.CropBottomPercent : (double?)null,
    }, Options);
  }

  public static WallpaperPresentation Read(JsonElement root)
  {
    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var schema) ||
        schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1)
      return WallpaperPresentation.Default;
    return new WallpaperPresentation(Integer("revealPercent", 25, 0, 100), WallpaperPresentation.ReadStoredFit(root))
    {
      DisplayMode = ReadDisplayMode(root),
      MediaMode = root.TryGetProperty("mediaMode", out var media) && media.ValueKind == JsonValueKind.String &&
        Enum.TryParse<WallpaperMediaMode>(media.GetString(), out var choice) && Enum.IsDefined(choice) && choice.ToString() == media.GetString()
          ? choice : WallpaperMediaMode.Auto,
      ZoomPercent = Number("zoomPercent", 100, 25, 300),
      OffsetXPercent = Number("offsetXPercent", 0, -100, 100),
      OffsetYPercent = Number("offsetYPercent", 0, -100, 100),
      CropLeftPercent = Number("cropLeftPercent", 0, 0, WallpaperPresentation.MaximumCropPercent),
      CropRightPercent = Number("cropRightPercent", 0, 0, WallpaperPresentation.MaximumCropPercent),
      CropTopPercent = Number("cropTopPercent", 0, 0, WallpaperPresentation.MaximumCropPercent),
      CropBottomPercent = Number("cropBottomPercent", 0, 0, WallpaperPresentation.MaximumCropPercent),
      Exposure = Number("exposure", 0, -5, 5),
      Temperature = Integer("temperature", 0, -100, 100),
      Tint = Integer("tint", 0, -100, 100),
      Highlights = Integer("highlights", 0, -100, 100),
      Shadows = Integer("shadows", 0, -100, 100),
      Whites = Integer("whites", 0, -100, 100),
      Blacks = Integer("blacks", 0, -100, 100),
      Vibrance = Integer("vibrance", 0, -100, 100),
      Brightness = Integer("brightness", 0, -100, 100),
      Contrast = Integer("contrast", 0, -100, 100),
      Saturation = Integer("saturation", 0, -100, 100),
      Hue = Integer("hue", 0, -180, 180),
      Gamma = Number("gamma", 1, 0.2, 3),
      PlaybackSpeed = Number("playbackSpeed", 1, 0.25, 3),
      IsMuted = Boolean("isMuted", true),
      PauseWhenFullscreen = Boolean("pauseWhenFullscreen", false),
      PauseOnBattery = Boolean("pauseOnBattery", false),
    };

    int Integer(string key, int fallback, int min, int max) =>
      root.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.Number &&
      element.TryGetInt32(out var number) && number >= min && number <= max ? number : fallback;
    double Number(string key, double fallback, double min, double max) =>
      root.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.Number &&
      element.TryGetDouble(out var number) && double.IsFinite(number) && number >= min && number <= max ? number : fallback;
    bool Boolean(string key, bool fallback) => root.TryGetProperty(key, out var element) &&
      element.ValueKind is JsonValueKind.True or JsonValueKind.False ? element.GetBoolean() : fallback;
  }

  private static WallpaperDisplayMode ReadDisplayMode(JsonElement root)
  {
    if (!root.TryGetProperty("displayMode", out var field) || field.ValueKind != JsonValueKind.String)
      return WallpaperDisplayMode.Original;
    var text = field.GetString();
    return Enum.TryParse<WallpaperDisplayMode>(text, out var mode) && Enum.IsDefined(mode) &&
      string.Equals(text, mode.ToString(), StringComparison.Ordinal) ? mode : WallpaperDisplayMode.Original;
  }
}
