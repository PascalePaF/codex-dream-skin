using System.IO;
using System.Text.Json;
using System.Windows;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal static class ManagerA11ThemeSelfTest
{
  public static void Run()
  {
    var report = new List<string>();
    try
    {
      MigrateLegacyAppearance();
      report.Add("PASS previous seasonal presets migrate on load and save without altering light mode, user preferences or extension data.");
      var root = new ResourceDictionary();
      var dialog = new ResourceDictionary();
      var theme = new ManagerTheme(false);
      theme.Register(root);
      theme.Register(dialog);
      var darkCanvas = root["CanvasBrush"];
      foreach (var light in new[] { false, true, false })
      {
        theme.Apply(light);
        Require(theme.IsLight == light && (light != ReferenceEquals(root["CanvasBrush"], darkCanvas)),
          "Changing modes did not switch and restore the canvas palette.");
        Require(root["CaptionLogo"] is Imaging.BitmapSource { IsFrozen: true } logo &&
          ReferenceEquals(logo, BrandResources.CaptionLogo(light)), "The caption displays the wrong suit artwork.");
        foreach (var key in root.Keys.Cast<string>().Where(key => key != "CaptionLogo"))
          Require(root[key] is Media.SolidColorBrush { IsFrozen: true } && ReferenceEquals(dialog[key], root[key]),
            "A manager/dialog brush was missing, duplicated or mutable: " + key);
        foreach (var (text, surface) in ContrastPairs)
        {
          var ratio = Contrast(Color(root, text), Color(root, surface));
          Require(ratio >= 4.5, $"{text}/{surface} falls below 4.5:1 in {(light ? "light" : "dark")} mode: {ratio:F2}.");
        }
        foreach (var surface in new[] { "CanvasBrush", "RaisedBrush", "SurfaceBrush" })
          Require(Contrast(Color(root, "FocusBrush"), Color(root, surface)) >= 3, "Keyboard focus lacks contrast on " + surface);
      }
      report.Add("PASS shared frozen resources, mode-specific caption artwork, text contrast >=4.5:1 and keyboard focus >=3:1 in both modes.");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally { File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a11-theme-self-test.log"), report); }
  }

  private static void MigrateLegacyAppearance()
  {
    var path = Path.Combine(Path.GetTempPath(), "codex-a16-appearance-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
      foreach (var legacy in new[] { "winter", "unrecognized", "classic" })
        foreach (var light in new[] { false, true })
        {
          File.WriteAllText(path, JsonSerializer.Serialize(new { AppearanceThemeId = legacy, IsLightTheme = light,
            WallpaperCardWidth = 300, ExtraFromAnotherVersion = 17 }));
          var store = new SettingsStore(path);
          var settings = store.Load();
          Require(settings.AppearanceThemeId == "classic" && settings.IsLightTheme == light && settings.WallpaperCardWidth == 300,
            "Appearance migration altered user settings.");
          store.Save(settings);
          using var json = JsonDocument.Parse(File.ReadAllBytes(path));
          Require(json.RootElement.GetProperty("AppearanceThemeId").GetString() == "classic" &&
            json.RootElement.GetProperty("ExtraFromAnotherVersion").GetInt32() == 17, "Migration failed to persist safely.");
        }
    }
    finally { File.Delete(path); }
  }

  private static readonly (string Foreground, string Background)[] ContrastPairs =
  {
    ("TextBrush", "CanvasBrush"), ("TextBrush", "SurfaceBrush"), ("TextBrush", "RaisedBrush"),
    ("MutedBrush", "CanvasBrush"), ("MutedBrush", "SurfaceBrush"), ("MutedBrush", "RaisedBrush"),
    ("OnAccentBrush", "AccentBrush"), ("OnColorBrush", "DangerBrush"), ("OnColorBrush", "SuccessBrush"),
    ("BrandTextBrush", "SelectionBrush"), ("StatusSuccessTextBrush", "SurfaceBrush"), ("ErrorBrush", "SurfaceBrush"),
    ("ImportLocalTextBrush", "ImportLocalBrush"), ("ImportWorkshopTextBrush", "ImportWorkshopBrush"),
    ("StatusSuccessTextBrush", "StatusSuccessBrush"), ("StatusErrorTextBrush", "StatusErrorBrush"),
    ("StatusInactiveTextBrush", "StatusInactiveBrush"), ("StatusPausedTextBrush", "StatusPausedBrush")
  };

  private static Media.Color Color(ResourceDictionary resources, string key) => ((Media.SolidColorBrush)resources[key]).Color;
  private static double Contrast(Media.Color a, Media.Color b)
  {
    var x = Luminance(a); var y = Luminance(b); return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    static double Luminance(Media.Color color) => .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
    static double Channel(byte value) { var s = value / 255d; return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4); }
  }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
