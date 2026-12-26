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
  internal System.Windows.Media.Color? WallpaperAccent { get; init; }

  internal StatusbarPalette ApplyTo(StatusbarPalette palette)
  {
    if (WallpaperAccent is not { } seed || SystemInformation.HighContrast)
      return this == palette.Appearance ? palette : palette with { Appearance = this };
    var colors = WallpaperDesktopColors.From(seed, palette.Surface.GetBrightness() >= .5);
    var accent = StatusbarMetricStyle.ResolveColor(colors.Accent, palette.Green);
    StatusbarMetricStyle Tint(StatusbarMetricStyle item) => item with
    {
      IconColor = colors.Accent, TextColor = colors.Accent, DetailAccentColor = colors.Accent
    };
    return palette with
    {
      Green = accent,
      Appearance = this with { Session = Tint(Session), Context = Tint(Context) }
    };
  }

  internal StatusbarAppearance With(StatusbarChip chip, StatusbarMetricStyle style) =>
    chip == StatusbarChip.Session ? this with { Session = style } : this with { Context = style };
}
