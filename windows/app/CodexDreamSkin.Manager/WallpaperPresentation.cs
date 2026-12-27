using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

internal enum WallpaperFitMode { Fill = 0, Fit = 1, Stretch = 2, Center = 3, Tile = 4, SmartFill = 5, MirrorFit = 6 }
internal enum WallpaperMediaMode { Auto, Still, Motion }
internal enum WallpaperDisplayMode
{
  Original = 0, DarkWallpaperPriority = 1, LightWallpaperPriority = 2,
  DarkReadingPriority = 3, LightReadingPriority = 4,
}

// A selection's settings are immutable once Apply is clicked. Editing the
// controls while media loads creates a different draft for the next apply.
internal sealed record WallpaperPresentation(int RevealPercent, WallpaperFitMode Fit)
{
  public WallpaperDisplayMode DisplayMode { get; init; } = WallpaperDisplayMode.Original;
  public double ZoomPercent { get; init; } = 100;
  public double OffsetXPercent { get; init; }
  public double OffsetYPercent { get; init; }
  internal const double MaximumCropPercent = 45;
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double CropLeftPercent { get; init; }
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double CropRightPercent { get; init; }
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double CropTopPercent { get; init; }
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double CropBottomPercent { get; init; }
  internal bool HasManualCrop => CropLeftPercent != 0 || CropRightPercent != 0 || CropTopPercent != 0 || CropBottomPercent != 0;
  internal WallpaperPresentation WithoutManualCrop() => !HasManualCrop ? this : this with
    { CropLeftPercent = 0, CropRightPercent = 0, CropTopPercent = 0, CropBottomPercent = 0 };
  public double Exposure { get; init; }
  public int Temperature { get; init; }
  public int Tint { get; init; }
  public int Highlights { get; init; }
  public int Shadows { get; init; }
  public int Whites { get; init; }
  public int Blacks { get; init; }
  public int Vibrance { get; init; }
  public int Brightness { get; init; }
  public int Contrast { get; init; }
  public int Saturation { get; init; }
  public int Hue { get; init; }
  public double Gamma { get; init; } = 1;
  public WallpaperMediaMode MediaMode { get; init; } = WallpaperMediaMode.Auto;
  public double PlaybackSpeed { get; init; } = 1;
  public bool IsMuted { get; init; } = true;
  public bool PauseWhenFullscreen { get; init; }
  public bool PauseOnBattery { get; init; }
  public static WallpaperPresentation Default => new(25, WallpaperFitMode.Fill);

  public void Validate()
  {
    if (RevealPercent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(RevealPercent));
    if (!Enum.IsDefined(Fit)) throw new ArgumentOutOfRangeException(nameof(Fit));
    if (!Enum.IsDefined(MediaMode)) throw new ArgumentOutOfRangeException(nameof(MediaMode));
    if (!Enum.IsDefined(DisplayMode)) throw new ArgumentOutOfRangeException(nameof(DisplayMode));
    Range(ZoomPercent, 25, 300, nameof(ZoomPercent));
    Range(OffsetXPercent, -100, 100, nameof(OffsetXPercent));
    Range(OffsetYPercent, -100, 100, nameof(OffsetYPercent));
    Range(CropLeftPercent, 0, MaximumCropPercent, nameof(CropLeftPercent));
    Range(CropRightPercent, 0, MaximumCropPercent, nameof(CropRightPercent));
    Range(CropTopPercent, 0, MaximumCropPercent, nameof(CropTopPercent));
    Range(CropBottomPercent, 0, MaximumCropPercent, nameof(CropBottomPercent));
    Range(Exposure, -5, 5, nameof(Exposure));
    Range(Temperature, -100, 100, nameof(Temperature));
    Range(Tint, -100, 100, nameof(Tint));
    Range(Highlights, -100, 100, nameof(Highlights));
    Range(Shadows, -100, 100, nameof(Shadows));
    Range(Whites, -100, 100, nameof(Whites));
    Range(Blacks, -100, 100, nameof(Blacks));
    Range(Vibrance, -100, 100, nameof(Vibrance));
    Range(Brightness, -100, 100, nameof(Brightness));
    Range(Contrast, -100, 100, nameof(Contrast));
    Range(Saturation, -100, 100, nameof(Saturation));
    Range(Hue, -180, 180, nameof(Hue));
    Range(Gamma, 0.2, 3, nameof(Gamma));
    Range(PlaybackSpeed, 0.25, 3, nameof(PlaybackSpeed));
  }

  private static void Range(double value, double minimum, double maximum, string name)
  {
    if (!double.IsFinite(value) || value < minimum || value > maximum)
      throw new ArgumentOutOfRangeException(name);
  }

  // The complete 0..255 native range is intentional. Zero makes the whole
  // official window invisible and mouse-transparent; it is never alpha 1.
  internal static byte WindowAlphaForReveal(int percent) =>
    (byte)Math.Round(255 * (1 - Math.Clamp(percent, 0, 100) / 100d));

  internal static WallpaperFitMode ReadStoredFit(JsonElement root)
  {
    if (root.ValueKind != JsonValueKind.Object ||
        !root.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
        !schema.TryGetInt32(out var version) || version != 1 ||
        !root.TryGetProperty("fit", out var fit) || fit.ValueKind != JsonValueKind.String)
      return WallpaperFitMode.Fill;
    var value = fit.GetString();
    return Enum.TryParse<WallpaperFitMode>(value, out var mode) && Enum.IsDefined(mode) &&
      string.Equals(value, mode.ToString(), StringComparison.Ordinal) ? mode : WallpaperFitMode.Fill;
  }
}
