using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal enum WallpaperFitMode { Fill = 0, Fit = 1, Stretch = 2, Center = 3, Tile = 4 }

// A selection's settings are immutable once Apply is clicked. Editing the
// controls while media loads creates a different draft for the next apply.
internal sealed record WallpaperPresentation(int RevealPercent, WallpaperFitMode Fit)
{
  public double ZoomPercent { get; init; } = 100;
  public double OffsetXPercent { get; init; }
  public double OffsetYPercent { get; init; }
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
  public double PlaybackSpeed { get; init; } = 1;
  public bool IsMuted { get; init; } = true;
  public bool PauseWhenFullscreen { get; init; }
  public bool PauseOnBattery { get; init; }
  public static WallpaperPresentation Default => new(25, WallpaperFitMode.Fill);

  public void Validate()
  {
    if (RevealPercent is < 0 or > 60) throw new ArgumentOutOfRangeException(nameof(RevealPercent));
    if (!Enum.IsDefined(Fit)) throw new ArgumentOutOfRangeException(nameof(Fit));
    Range(ZoomPercent, 25, 300, nameof(ZoomPercent));
    Range(OffsetXPercent, -100, 100, nameof(OffsetXPercent));
    Range(OffsetYPercent, -100, 100, nameof(OffsetYPercent));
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
