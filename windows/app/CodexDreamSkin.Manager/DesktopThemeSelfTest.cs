using System.Text;
using System.Text.Json;
using Media = System.Windows.Media;
using Wpf = System.Windows;

namespace CodexDreamSkin.Manager;

internal static class DesktopThemeSelfTest
{
  internal static void Run(string root)
  {
    static void Check(bool ok, string rule)
    {
      if (!ok) throw new InvalidOperationException("Desktop colors: " + rule);
    }
    static Color Parse(string hex) => StatusbarMetricStyle.ResolveColor(hex, Color.Empty);
    var wallpaper = new Media.DrawingVisual();
    using (var dc = wallpaper.RenderOpen())
    {
      dc.DrawRectangle(Media.Brushes.IndianRed, null, new Wpf.Rect(0, 0, 96, 100));
      dc.DrawRectangle(Media.Brushes.RoyalBlue, null, new Wpf.Rect(48, 0, 8, 100));
    }
    var accent = WallpaperSwatch.AccentFor(wallpaper);
    Check(accent.R > accent.B && accent.R > accent.G, "lost dominant wallpaper color");
    using (var dc = wallpaper.RenderOpen())
      dc.DrawRectangle(Media.Brushes.Gray, null, new Wpf.Rect(0, 0, 96, 100));
    Check(WallpaperSwatch.AccentFor(wallpaper) == Media.Color.FromRgb(102, 202, 190), "neutral wallpaper fallback");
    WallpaperPaletteSelfTest.Run();

    foreach (var seed in new[] { accent, Media.Colors.Black, Media.Colors.White, Media.Colors.Blue, Media.Colors.Yellow, Media.Colors.HotPink })
    foreach (var light in new[] { false, true })
    {
      var palette = WallpaperDesktopColors.From(seed, light);
      foreach (var role in new[] { palette.Accent, palette.Ink, palette.Skill, palette.Added, palette.Removed })
        Check(WallpaperDesktopColors.Contrast(Parse(role), Parse(palette.Surface)) >= 4.5, "low contrast");
      Check(palette.Added != palette.Removed, "lost diff semantics");
      var code = palette.Export(light);
      Check(code.StartsWith("codex-theme-v1:", StringComparison.Ordinal), "missing export prefix");
      using var data = JsonDocument.Parse(code["codex-theme-v1:".Length..]);
      var theme = data.RootElement.GetProperty("theme");
      var semantic = theme.GetProperty("semanticColors");
      Check(data.RootElement.GetProperty("variant").GetString() == (light ? "light" : "dark") &&
        theme.GetProperty("accent").GetString() == palette.Accent &&
        theme.GetProperty("accentSource").GetString() == "custom" &&
        theme.GetProperty("surface").GetString() == palette.Surface &&
        theme.GetProperty("ink").GetString() == palette.Ink &&
        semantic.GetProperty("skill").GetString() == palette.Skill &&
        semantic.GetProperty("diffAdded").GetString() == palette.Added &&
        semantic.GetProperty("diffRemoved").GetString() == palette.Removed, "wrong export");
    }

    var path = Path.Combine(root, "fixture.toml");
    var recovery = Path.Combine(root, "colors.json");
    static string Table(string mode, string source) =>
      $"[desktop.appearance{mode}ChromeTheme ]\r\n" +
      $"accent = \"#abbddd\" # preserve\r\naccentSource = \"{source}\"\r\n" +
      "contrast = 40\r\nopaqueWindows = true\r\nink = \"#123456\"\r\nsurface = \"#654321\"\r\n" +
      $"[desktop.appearance{mode}ChromeTheme.fonts]\r\nui = \"\"\r\n" +
      $"[desktop.appearance{mode}ChromeTheme.semanticColors]\r\n" +
      "diffAdded = \"#00c050\"\r\ndiffRemoved = \"#b00000\"\r\nskill = \"#677aab\"\r\n";
    var original = "[desktop]\r\nappearanceTheme = \"dark\"\r\n" + Table("Dark", "custom") + Table("Light", "chatgpt") +
      "[misc]\r\naccent = \"#aaaaaa\"\r\nname = \"private-fixture-非配色\"";
    File.WriteAllText(path, original, new UTF8Encoding(true));
    var baseline = File.ReadAllBytes(path);
    var sync = new DesktopThemeFile(path, recovery);
    var pair = new WallpaperSample(Media.Colors.Orange, Media.Colors.SteelBlue, .4);
    var panels = DesktopPalettePreview.Rows(pair);
    Check(sync.Sync(pair), "dual palette link");
    var linked = File.ReadAllText(path);
    Check(panels.Length == 2 && panels.SelectMany(row => row.Colors.Values).All(value => linked.Contains(value)) &&
      panels[0].Colors == WallpaperDesktopColors.From(pair, false) && panels[1].Colors == WallpaperDesktopColors.From(pair, true),
      "light and dark preview and six roles per theme must match the file");
    Check(sync.Sync(null) && File.ReadAllBytes(path).SequenceEqual(baseline), "restore from dual palette");
    Check(sync.Sync(Media.Colors.Orange), "initial link");
    string applied = File.ReadAllText(path);
    Check(!applied.Contains("#abbddd") && applied.Contains("# preserve") && applied.Contains("#aaaaaa") &&
      applied.Contains("appearanceTheme = \"dark\"") && !File.ReadAllText(recovery).Contains("private-fixture"), "scope");
    Check(sync.Sync(Media.Colors.Orange) && File.ReadAllText(path) == applied, "idempotence");
    Check(sync.Sync(Media.Colors.Blue) && File.ReadAllText(path) != applied, "rotation");
    Check(new DesktopThemeFile(path, recovery).Sync(null) && !File.Exists(recovery) &&
      File.ReadAllBytes(path).SequenceEqual(baseline), "exact restoration across restart");

    using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
      try { sync.Sync(Media.Colors.Blue); throw new InvalidOperationException("ignored lock"); }
      catch (IOException) { }
    }
    Check(File.ReadAllBytes(path).SequenceEqual(baseline) && !File.Exists(recovery), "locked file changed");
    sync.Sync(Media.Colors.Orange);
    var custom = applied.Replace(WallpaperDesktopColors.From(Media.Colors.Orange, false).Skill, "#000123");
    File.WriteAllText(path, custom);
    var rejected = false;
    try { sync.Sync(Media.Colors.Purple); }
    catch (InvalidOperationException) { rejected = true; }
    Check(rejected && File.ReadAllText(path) == custom, "changed desktop colors overwritten");
    Check(!sync.Sync(null) && File.ReadAllText(path).Contains("#000123") &&
      File.ReadAllText(path).Contains("#abbddd"), "user edit lost during unlink");
    foreach (var unknown in new[] { Table("Dark", "custom"), original + "\r\n" + Table("Dark", "custom"),
      original + "\r\nnote = '''multiline'''", original.Replace("chatgpt", "unknown") })
    {
      File.WriteAllText(path, unknown);
      try { sync.Sync(Media.Colors.Blue); throw new InvalidOperationException("accepted unsupported document"); }
      catch (InvalidDataException) { }
      Check(File.ReadAllText(path) == unknown && !File.Exists(recovery), "unknown config changed");
    }
  }
}
