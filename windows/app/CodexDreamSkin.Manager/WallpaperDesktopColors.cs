using System.Text.Json;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// Keep the roles distinguishable. Using one literal RGB value for the surface,
// text and diff signs would make the result unreadable.
internal sealed record WallpaperDesktopColors(string Accent, string Surface, string Ink,
  string Skill, string Added, string Removed)
{
  internal static WallpaperDesktopColors From(Media.Color sample, bool light)
  {
    var seed = Color.FromArgb(sample.R, sample.G, sample.B);
    var paper = light ? Color.White : Color.FromArgb(26, 26, 28);
    var ink = light ? Color.FromArgb(19, 21, 24) : Color.White;
    var surface = Mix(paper, seed, light ? .075 : .10);
    string Highlight(Color value)
    {
      for (var n = 0; n <= 20; n++)
      {
        var adjusted = Mix(value, ink, n / 20d);
        if (Contrast(adjusted, surface) >= 4.5) return Hex(adjusted);
      }
      return Hex(ink);
    }
    return new(Highlight(seed), Hex(surface), Hex(Mix(ink, seed, .08)),
      Highlight(Mix(seed, light ? Color.Indigo : Color.Lavender, .22)),
      Highlight(Mix(Color.FromArgb(35, 190, 102), seed, .14)),
      Highlight(Mix(Color.FromArgb(243, 85, 70), seed, .14)));
  }

  private static Color Mix(Color a, Color b, double factor)
  {
    int Blend(byte x, byte y) => (int)Math.Round(x + (y - x) * factor);
    return Color.FromArgb(Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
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
