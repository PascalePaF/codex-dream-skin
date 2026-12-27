using System.Text.Json;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

internal static class WallpaperPaletteSelfTest
{
  private static void Check(bool ok, string rule)
  {
    if (!ok) throw new InvalidOperationException("Wallpaper palette: " + rule);
  }

  private static Color Parse(string hex) => StatusbarMetricStyle.ResolveColor(hex, Color.Empty);

  private static WallpaperSample Sample(params (int Count, Color Color)[] bands)
  {
    var pixels = new byte[4 * bands.Sum(b => b.Count)];
    int i = 0;
    foreach (var (count, color) in bands)
      for (int n = 0; n < count; n++)
      {
        pixels[i++] = (byte)(color.B * color.A / 255);
        pixels[i++] = (byte)(color.G * color.A / 255);
        pixels[i++] = (byte)(color.R * color.A / 255);
        pixels[i++] = color.A;
      }
    return WallpaperSwatch.SamplePixels(pixels);
  }

  internal static void Run()
  {
    var probe = new WallpaperFrameProbe();
    var black = Sample((64, Color.Black));
    Check(!probe.WaitForPicture(1, 0, false, black) && probe.WaitForPicture(2, 50, true, black) &&
      !probe.CanSample(2, 300) && probe.CanSample(3, 300) && probe.CanSample(2, 2050) &&
      !probe.WaitForPicture(2, 2050, true, Sample((64, Color.Gold))) && probe.WaitForPicture(3, 3000, true, black) &&
      !probe.WaitForPicture(3, 35000, true, black), "bounded sampling of black video intros");
    var orange = Color.FromArgb(216, 99, 36);
    var blue = Color.FromArgb(46, 129, 217);
    var sample = Sample((48, orange), (26, blue), (24, Color.LightGray), (2, Color.Yellow));
    Check(sample.Primary == Media.Color.FromRgb(216, 99, 36) && sample.Secondary == Media.Color.FromRgb(46, 129, 217),
      "two colors by area");
    var bright = Sample((98, Color.FromArgb(254, 251, 245)), (2, Color.Magenta));
    var dark = Sample((98, Color.FromArgb(19, 21, 20)), (2, Color.Magenta));
    Check(bright.Primary == WallpaperSample.Neutral && dark.Primary == WallpaperSample.Neutral &&
      bright.Secondary == null && dark.Secondary == null && bright.Lightness > .9 && dark.Lightness < .15,
      "neutral tone or small highlight");
    var faded = Sample((90, Color.FromArgb(70, 240, 0, 0)), (10, Color.FromArgb(204, 75, 150, 225)));
    Check(faded.Primary == Media.Color.FromRgb(75, 150, 225) && faded.Secondary == null,
      "transparent bands or premultiplication");
    var reds = Sample((33, Color.FromArgb(205, 40, 72)), (33, Color.FromArgb(205, 72, 40)), (34, blue));
    Check(reds.Primary.R > reds.Primary.B && reds.Secondary == sample.Secondary, "red hue wrap");

    foreach (bool light in new[] { false, true })
    {
      var colors = WallpaperDesktopColors.From(sample, light);
      Check(WallpaperSample.HueDistance(Parse(colors.Accent).GetHue(), orange.GetHue()) < 2 &&
        WallpaperSample.HueDistance(Parse(colors.Skill).GetHue(), blue.GetHue()) < 2, "source hues lost");
      var alternate = WallpaperDesktopColors.From(sample with { Secondary = Media.Colors.Orchid }, light);
      Check(colors.Accent == alternate.Accent && colors.Skill != alternate.Skill && colors.Ink != alternate.Ink,
        "secondary color ignored or replaced primary");
      var day = WallpaperDesktopColors.From(bright, light);
      var night = WallpaperDesktopColors.From(dark, light);
      Check(Parse(day.Surface).GetBrightness() > Parse(night.Surface).GetBrightness() &&
        Parse(day.Accent).GetSaturation() > .5 && Parse(night.Accent).GetSaturation() > .5,
        "bright or neutral image lost tone or color");

      for (int r = 0; r <= 255; r += 51)
      for (int g = 0; g <= 255; g += 51)
      for (int b = 0; b <= 255; b += 51)
      {
        var set = WallpaperDesktopColors.From(Media.Color.FromRgb((byte)r, (byte)g, (byte)b), light);
        var added = Parse(set.Added);
        var removed = Parse(set.Removed);
        Check(set.Values.Distinct().Count() == 7 && added.G > Math.Max(added.R, added.B) &&
          removed.R > Math.Max(removed.G, removed.B), "colliding roles or inverted diff semantics");
        foreach (var role in new[] { set.Accent, set.Ink, set.Skill, set.Added, set.Removed })
          Check(WallpaperDesktopColors.Contrast(Parse(role), Parse(set.Surface)) >= 4.5, "low desktop contrast");
      }
      CheckStatusbar(sample, light, render: true);
      CheckStatusbar(bright, light, render: false);
      CheckStatusbar(dark, light, render: false);
    }
  }

  private static void CheckStatusbar(WallpaperSample sample, bool light, bool render)
  {
    var baseline = StatusbarPalette.ForTheme(light);
    var live = StatusbarAppearance.Default with { WallpaperAccent = sample };
    var palette = live.ApplyTo(baseline);
    if (SystemInformation.HighContrast)
    {
      Check(palette.Surface == SystemColors.Window && palette.Key == SystemColors.WindowText &&
        StatusbarDraw.ChipTextInk(palette, StatusbarChip.Session) == SystemColors.WindowText, "high contrast override");
      return;
    }
    var colors = WallpaperDesktopColors.From(sample, light);
    Check(palette.Surface == Parse(colors.Surface) && palette.Key == Parse(colors.Ink) &&
      live.ApplyTo(palette) == palette && StatusbarAppearance.Default.ApplyTo(palette) == baseline,
      "preview, reapply or unlink");
    foreach (var chip in new[] { StatusbarChip.Session, StatusbarChip.Context })
    {
      var expected = Parse(chip == StatusbarChip.Session ? colors.Accent : colors.Skill);
      var details = StatusbarDetailColors.Resolve(chip, palette);
      Check(StatusbarDraw.ChipIconInk(palette, chip) == expected && StatusbarDraw.ChipTextInk(palette, chip) == expected &&
        details.Accent == expected && details.Text == palette.Key && details.MutedText == palette.Muted,
        "readout or popup diverged from wallpaper roles");
      foreach (var fill in new[] { palette.Surface, palette.ChipFill, palette.Hover, palette.ChartFill })
        foreach (var ink in new[] { expected, details.Text, details.MutedText })
          Check(WallpaperDesktopColors.Contrast(ink, fill) >= 4.5, "low readout or popup contrast");
      Check(WallpaperDesktopColors.Contrast(expected, palette.Border) >= 3 &&
        WallpaperDesktopColors.Contrast(expected, palette.Fresh) >= 3, "low usage bar contrast");
    }

    var manual = new StatusbarAppearance
    {
      Session = new() { Icon = "bolt", IconColor = "#102030", DetailAccentColor = "#895EFE" },
      Context = new() { TextColor = "#99AABB", DetailTextColor = "#CC7788" }
    };
    var linked = manual with { WallpaperAccent = sample };
    var mixed = linked.ApplyTo(baseline);
    Check(mixed.Appearance.Session == (manual.Session with { TextColor = colors.Accent }) &&
      mixed.Appearance.Context == (manual.Context with { IconColor = colors.Skill, DetailAccentColor = colors.Skill }) &&
      manual.ApplyTo(mixed) == manual.ApplyTo(baseline) && JsonSerializer.Serialize(manual) == JsonSerializer.Serialize(linked),
      "manual role overwritten or rendering data persisted");
    if (render)
    {
      CheckPixels(palette, transparent: false);
      CheckPixels(palette, transparent: true);
    }
  }

  private static void CheckPixels(StatusbarPalette palette, bool transparent)
  {
    const string speed = "52.4 tok/s", cache = "99.5%";
    using var type = new StatusbarType(192);
    var layout = StatusbarPills.Arrange(new Rectangle(0, 0, 840, type.Px(28)), type, speed, cache);
    using var image = StatusbarPillRenderer.CreatePreview(192, palette, transparent, speed, cache, 99.5, 840)
      ?? throw new InvalidOperationException("Missing wallpaper readout preview");
    Check(layout.Bounds.Size == image.Size && image.GetPixel(layout.Speed.Right + type.Px(1), image.Height / 2).A == 0,
      "chip layout");
    foreach (var chip in new[] { StatusbarChip.Session, StatusbarChip.Context })
    {
      var box = layout.Chip(chip);
      var padding = image.GetPixel(box.Left + type.Px(2), box.Height / 2);
      Check(transparent ? padding.A == 0 : padding.ToArgb() == palette.ChipFill.ToArgb(), "chip background");
      var ink = StatusbarDraw.ChipTextInk(palette, chip);
      int matches = 0;
      for (int y = box.Top; y < box.Bottom && matches < 5; y++)
        for (int x = box.Left + type.Px(23); x < box.Right; x++)
        {
          var pixel = image.GetPixel(x, y);
          if (pixel.A >= 240 && Math.Abs(pixel.R - ink.R) <= 5 && Math.Abs(pixel.G - ink.G) <= 5 &&
              Math.Abs(pixel.B - ink.B) <= 5) matches++;
        }
      Check(matches >= 5, "readout pixels missing expected ink");
    }
  }
}
