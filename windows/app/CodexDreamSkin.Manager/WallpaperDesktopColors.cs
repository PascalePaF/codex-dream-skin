using System.Text.Json;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// One palette feeds the settings preview, theme export, desktop roles and
// the skin's own readouts. The user's light/dark selection stays authoritative.
internal sealed record WallpaperDesktopColors(string Accent, string Surface, string Ink,
  string Skill, string Added, string Removed)
{
  internal static WallpaperDesktopColors From(WallpaperSample sample, bool light)
  {
    static Color Rgb(Media.Color value) => Color.FromArgb(value.R, value.G, value.B);
    var primary = Rgb(sample.Primary);
    if (primary.GetSaturation() < .06) primary = Rgb(WallpaperSample.Neutral);
    var secondary = sample.Secondary is { } other ? Rgb(other) : primary;
    double hue = primary.GetHue(), support = secondary.GetHue();
    if (secondary.GetSaturation() < .06 || WallpaperSample.HueDistance(hue, support) < 45)
      support = (hue + 65) % 360;
    double tone = double.IsFinite(sample.Lightness) ? Math.Clamp(sample.Lightness, 0, 1) : .5;
    var surface = Hsl(hue, .26, light ? .934 + .04 * tone : .072 + .058 * tone);
    var ink = Hsl(support, .22, light ? .075 + .035 * tone : .925 + .04 * tone);

    // Shift lightness along the same hue, checking the final quantized RGB.
    // Leave headroom for the tinted chip and chart surfaces.
    string Highlight(double angle, double saturation)
    {
      double level = light ? .35 + .085 * tone : .62 + .10 * tone;
      var color = Hsl(angle, saturation, level);
      if (Contrast(color, surface) >= 5.8) return Hex(color);
      double pass = light ? 0 : 1;
      for (int n = 0; n < 8; n++)
      {
        double mid = (level + pass) / 2;
        if (Contrast(Hsl(angle, saturation, mid), surface) >= 5.8) pass = mid;
        else level = mid;
      }
      return Hex(Hsl(angle, saturation, pass));
    }

    // Preserve green and red semantics. If either is already an accent,
    // prefer the more distinct side of its own hue family.
    double DiffHue(double center)
    {
      double Separation(double candidate) => Math.Min(WallpaperSample.HueDistance(candidate, hue),
        WallpaperSample.HueDistance(candidate, support));
      if (Separation(center) >= 24) return center;
      double alternate = Separation(center - 21) > Separation(center + 21) ? center - 21 : center + 21;
      return Separation(alternate) > Separation(center) ? alternate : center;
    }

    double warmth = (primary.R - primary.B + secondary.R - secondary.B) / 510d;
    return new(Highlight(hue, .62 + .23 * primary.GetSaturation()), Hex(surface), Hex(ink),
      Highlight(support, .56 + .22 * secondary.GetSaturation()),
      Highlight(DiffHue(144 - 6 * warmth), .63), Highlight(DiffHue(356 + 6 * warmth), .79));
  }

  private static Color Hsl(double hue, double saturation, double level)
  {
    double h = (hue + 360) % 360 / 60;
    double c = (1 - Math.Abs(2 * level - 1)) * saturation;
    double x = c * (1 - Math.Abs(h % 2 - 1));
    var (r, g, b) = (int)h switch
    {
      0 => (c, x, 0d), 1 => (x, c, 0d), 2 => (0d, c, x),
      3 => (0d, x, c), 4 => (x, 0d, c), _ => (c, 0d, x)
    };
    int Channel(double v) => (int)Math.Round((v + level - c / 2) * 255);
    return Color.FromArgb(Channel(r), Channel(g), Channel(b));
  }

  private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

  internal static double Contrast(Color a, Color b)
  {
    static double Linear(double c) => c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
    static double Y(Color c) => .2126 * Linear(c.R / 255d) + .7152 * Linear(c.G / 255d) + .0722 * Linear(c.B / 255d);
    double left = Y(a), right = Y(b);
    return (Math.Max(left, right) + .05) / (Math.Min(left, right) + .05);
  }

  internal string[] Values => [Accent, "custom", Surface, Ink, Skill, Added, Removed];

  // A user-initiated alternative for clients without both editable tables.
  // Build from the swatch alone. No settings, paths or other user data.
  internal string Export(bool light) => "codex-theme-v1:" + JsonSerializer.Serialize(new
  {
    codeThemeId = "codex", variant = light ? "light" : "dark",
    theme = new
    {
      accent = Accent, accentSource = "custom", surface = Surface, ink = Ink,
      contrast = light ? 45 : 60, opaqueWindows = true, fonts = new { code = (string?)null, ui = (string?)null },
      semanticColors = new { skill = Skill, diffAdded = Added, diffRemoved = Removed }
    }
  });
}
