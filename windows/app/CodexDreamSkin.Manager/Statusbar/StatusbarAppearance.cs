using System.Globalization;

namespace CodexDreamSkin.Manager;

internal sealed record StatusbarMetricStyle
{
  internal static readonly StatusbarMetricStyle Default = new();

  private string _icon = "default";
  private string? _iconColor, _textColor, _detailTextColor, _detailAccentColor;

  public string Icon
  {
    get => _icon;
    init => _icon = value is "gauge" or "ring" or "bolt" or "bars" ? value : "default";
  }

  public string? IconColor { get => _iconColor; init => _iconColor = Normalize(value); }
  public string? TextColor { get => _textColor; init => _textColor = Normalize(value); }
  public string? DetailTextColor { get => _detailTextColor; init => _detailTextColor = Normalize(value); }
  public string? DetailAccentColor { get => _detailAccentColor; init => _detailAccentColor = Normalize(value); }

  public static bool TryNormalizeColor(string? value, out string color)
  {
    color = "";
    if (value is null || value.Length > 32) return false;
    string hex = value.Trim();
    if (hex.Length != 7 || hex[0] != '#') return false;
    foreach (char digit in hex.AsSpan(1))
      if (!char.IsAsciiHexDigit(digit)) return false;
    color = hex.ToUpperInvariant();
    return true;
  }

  private static string? Normalize(string? value) => TryNormalizeColor(value, out var color) ? color : null;

  internal static Color ResolveColor(string? value, Color fallback)
  {
    if (value is not { Length: 7 } || value[0] != '#' ||
        !int.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
      return fallback;
    return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
  }
}

internal sealed record StatusbarAppearance
{
  internal static readonly StatusbarAppearance Default = new();

  private StatusbarMetricStyle _session = StatusbarMetricStyle.Default, _context = StatusbarMetricStyle.Default;
  public StatusbarMetricStyle Session { get => _session; init => _session = value ?? StatusbarMetricStyle.Default; }
  public StatusbarMetricStyle Context { get => _context; init => _context = value ?? StatusbarMetricStyle.Default; }

  internal StatusbarMetricStyle For(StatusbarChip chip) => chip == StatusbarChip.Session ? Session : Context;

  // This override lives only in the rendering options, never in saved styles.
  internal WallpaperSample? WallpaperAccent { get; init; }

  internal StatusbarPalette ApplyTo(StatusbarPalette palette)
  {
    // The settings preview may receive an already themed runtime frame.
    // Start from the original mode on unlink, including before the next frame.
    bool light = palette.Surface.GetBrightness() >= .5;
    if (SystemInformation.HighContrast) return StatusbarPalette.ForTheme(light) with { Appearance = this };
    if (WallpaperAccent is not { } sample)
    {
      if (palette.Appearance.WallpaperAccent.HasValue) palette = StatusbarPalette.ForTheme(light);
      return this == palette.Appearance ? palette : palette with { Appearance = this };
    }

    var colors = WallpaperDesktopColors.From(sample, light);
    var surface = StatusbarMetricStyle.ResolveColor(colors.Surface, palette.Surface);
    var ink = StatusbarMetricStyle.ResolveColor(colors.Ink, palette.Key);
    var speed = StatusbarMetricStyle.ResolveColor(colors.Accent, palette.Green);
    var cache = StatusbarMetricStyle.ResolveColor(colors.Skill, palette.Green);
    var muted = Mix(ink, surface, .26);

    Color Tint(Color dye, double amount, double minimum)
    {
      // Never trade reading contrast for a stronger background tint.
      for (; amount > .01; amount *= .8)
      {
        var fill = Mix(surface, dye, amount);
        if (WallpaperDesktopColors.Contrast(speed, fill) >= minimum &&
            WallpaperDesktopColors.Contrast(cache, fill) >= minimum &&
            WallpaperDesktopColors.Contrast(muted, fill) >= minimum) return fill;
      }
      return surface;
    }

    // Each explicitly chosen property wins independently. Leave detail
    // text unset by default so values and secondary labels retain their hierarchy.
    static StatusbarMetricStyle Follow(StatusbarMetricStyle item, string color) => item with
    {
      IconColor = item.IconColor ?? color,
      TextColor = item.TextColor ?? color,
      DetailAccentColor = item.DetailAccentColor ?? color
    };
    return new(surface, Tint(speed, .26, 3), ink, muted, Tint(cache, .32, 3), speed,
      Tint(speed, .055, 4.5), Tint(speed, .085, 4.5), Tint(speed, .18, 4.5))
    {
      Appearance = this with { Session = Follow(Session, colors.Accent), Context = Follow(Context, colors.Skill) }
    };
  }

  private static Color Mix(Color a, Color b, double amount)
  {
    int Channel(byte x, byte y) => (int)Math.Round(x + (y - x) * amount);
    return Color.FromArgb(Channel(a.R, b.R), Channel(a.G, b.G), Channel(a.B, b.B));
  }

  internal StatusbarAppearance With(StatusbarChip chip, StatusbarMetricStyle style) =>
    chip == StatusbarChip.Session ? this with { Session = style } : this with { Context = style };
}
