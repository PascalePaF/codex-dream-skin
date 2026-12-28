using System.Runtime.InteropServices;

namespace CodexDreamSkin.Manager;

internal static class ManagerA17StatusbarViewSelfTest
{
  internal static void Run()
  {
    var data = new StatusbarDashboard("34.8%", "109.5 tok/s", 34.8,
      [new("剩余空间", "333.7k", 65.2)], [new("会话累计 token", "6.5M")], [89.5, 109.5], "当前会话")
      { AverageSpeedValue = "99.5 tok/s", CachedInputPercent = 97.9 };
    foreach (var dpi in new uint[] { 96, 120, 144, 192 })
    {
      using var type = new StatusbarType(dpi);
      var slot = new Rectangle(-1130, -25, type.Px(420), type.Px(30));
      var full = StatusbarPills.Arrange(slot, type, data);
      Require(full.Available && slot.Contains(full.Bounds) && full.SpeedText == "109.5 tok/s" && full.CacheText == "97.9%" &&
        full.Chip(StatusbarChip.Session) == full.Speed && full.Chip(StatusbarChip.Context) == full.Cache &&
        full.Speed.Right < full.Cache.Left && full.Icons, "Two numeric readings use the correct units, order and detail targets.");
      int decoration = 2 * type.Px(5) + type.Px(16) + type.IconGap;
      Require(full.Speed.Width == full.SpeedReadout.Width + decoration && full.Cache.Width == full.CacheReadout.Width + decoration &&
        full.Speed.Height == type.Px(28) && full.Cache.Height == full.Speed.Height && full.Speed.Top == full.Cache.Top,
        "Each capsule fits its own reading, icon and padding at the original shared height.");
      Require(new StatusbarReadout("1111", type).Width == new StatusbarReadout("8980", type).Width,
        "Digits have identical advance widths on both controls.");
      var screenshotPair = StatusbarPills.Arrange(slot, type, data with { SpeedValue = "37 tok/s", CachedInputPercent = 99.5 });
      Require(screenshotPair.Speed.Width < full.Speed.Width && screenshotPair.Cache.Size == full.Cache.Size &&
        screenshotPair.Cache.Left == screenshotPair.Speed.Right + type.Px(2), "A shorter rate leaves the cache width alone.");
      var fractional = StatusbarPills.Arrange(slot, type, data with { SpeedValue = "44.9 tok/s", CachedInputPercent = 99.9 });
      var live = StatusbarPills.Arrange(slot, type, data with { SpeedValue = "48.4 tok/s", CachedInputPercent = 99.8 });
      var confirmed = StatusbarPills.Arrange(slot, type, data with { SpeedValue = "50 tok/s", CachedInputPercent = 99.9 });
      Require(fractional.Speed.Width > screenshotPair.Speed.Width && fractional.Cache.Width == screenshotPair.Cache.Width &&
        fractional.Speed == live.Speed && fractional.Cache == live.Cache &&
        screenshotPair.Speed == confirmed.Speed && screenshotPair.Cache == confirmed.Cache &&
        screenshotPair.IconSize == type.Px(16) && live.IconSize == screenshotPair.IconSize,
        "Decimal readings size independently while equal-length changes keep the icon and click areas stationary.");
      if (!SystemInformation.HighContrast)
      {
        RequireAlignedReadout(fractional, StatusbarChip.Session, type);
        RequireAlignedReadout(fractional, StatusbarChip.Context, type);
      }
      foreach (var palette in new[] { StatusbarPalette.Dark, StatusbarPalette.Light })
        RequireTransparentReadouts(fractional, dpi, type, palette);
      var changing = StatusbarPills.Arrange(slot, type, data with { SpeedValue = "37 tok/s", CachedInputPercent = 8 });
      Require(changing.Speed == screenshotPair.Speed && changing.Cache.Left == screenshotPair.Cache.Left &&
        changing.Cache.Width < screenshotPair.Cache.Width, "A short percentage only shrinks its own hit target.");
      slot.Width = type.Px(165);
      var compact = StatusbarPills.Arrange(slot, type, data);
      Require(compact.Available && slot.Contains(compact.Bounds) && compact.SpeedText == "109.5 tok/s" &&
        compact.CacheText == "97.9%" && compact.Speed.Right < compact.Cache.Left &&
        compact.Speed.Width >= compact.SpeedReadout.Width && compact.Cache.Width >= compact.CacheReadout.Width,
        "Compact chips preserve both complete readings.");
      var unequalData = data with { SpeedValue = "12345.6 tok/s", CachedInputPercent = 8 };
      var unequal = StatusbarPills.Arrange(slot, type, unequalData);
      var narrow = slot with { Width = unequal.SpeedReadout.Width + 2 * type.Px(2) + type.Px(2) +
        Math.Max(type.Px(24), unequal.CacheReadout.Width + 2 * type.Px(2)) };
      var bare = StatusbarPills.Arrange(narrow, type, unequalData);
      Require(bare.Available && !bare.Icons && narrow.Contains(bare.Bounds) && bare.Speed.Width > narrow.Width / 2 &&
        bare.Speed.Width >= bare.SpeedReadout.Width + 2 * type.Px(2) && bare.Cache.Width >= type.Px(24) &&
        bare.Cache.Width >= bare.CacheReadout.Width + 2 * type.Px(2) && bare.Cache.Right == bare.Bounds.Width,
        "A long rate can use the short percentage's spare room while keeping both complete and clickable.");
      Require(!StatusbarPills.Arrange(narrow with { Width = narrow.Width - 1 }, type, unequalData).Available,
        "An actually unusable slot leaves the official toolbar free.");
      Require(StatusbarPills.Arrange(new(1, 1, type.Px(55), type.Px(28)), type, data).Available == false &&
        StatusbarPills.Arrange(new(1, 1, type.Px(300), type.Px(12)), type, data).Available == false,
        "Never overpaint native controls when the slot is unusable.");
      var recent = StatusbarPills.Arrange(slot, type, data with { SourceLabel = "最近的桌面会话",
        SpeedValue = "— tok/s", AverageSpeedValue = null, CachedInputPercent = null });
      Require(recent.Available && recent.SpeedText == "— tok/s" && recent.CacheText == "—%" &&
        recent.Speed.Width == recent.SpeedReadout.Width + decoration && recent.Cache.Width == recent.CacheReadout.Width + decoration &&
        recent.Cache.Width < screenshotPair.Cache.Width, "Each placeholder keeps its unit and fits its own content.");
      var area = new Rectangle(-1300, -625, type.Px(520), type.Px(520));
      foreach (var entryY in new[] { area.Y + type.Px(8), area.Bottom - type.Px(45) })
      {
        var entry = new Rectangle(area.Right - type.Px(66), entryY, type.Px(50), type.Px(26));
        var pop = StatusbarDetailsWindow.Place(entry, area, type, type.Px(310));
        Require(area.Contains(pop) && !entry.IntersectsWith(pop) && pop.Height == type.Px(310),
          "Flyouts flip and remain inside the available monitor/owner rectangle.");
      }
    }
    using var strip = new CodexStatusbarWindow();
    var graph = new Rectangle(10, 10, 101, 32);
    Require(StatusbarDetailsWindow.TrendPoint(graph, new Point(10, 16), 5) == 0 &&
      StatusbarDetailsWindow.TrendPoint(graph, new Point(60, 16), 5) == 2 &&
      StatusbarDetailsWindow.TrendPoint(graph, new Point(110, 16), 5) == 4 &&
      StatusbarDetailsWindow.TrendPoint(graph, new Point(111, 16), 5) == -1 &&
      StatusbarDetailsWindow.TrendPoint(graph, new Point(20, 16), 0) == -1,
      "Hover reads the correct first, middle, and last measured speed and never invents a sample.");
    using var details = new StatusbarDetailsWindow(() => { });
    foreach (var form in new Form[] { strip, details })
    {
      long flags = NativeWallpaperWindows.GetWindowLongPtr(form.Handle, -20).ToInt64();
      const long noActivateToolWindow = 0x08000000L | 0x80;
      Require((flags & noActivateToolWindow) == noActivateToolWindow && (flags & (0x20 | 8)) == 0 &&
        (form != strip || (flags & 0x80000) != 0) && !form.ShowInTaskbar &&
        !form.Visible && SendMessage(form.Handle, 0x21, IntPtr.Zero, IntPtr.Zero) == new IntPtr(3),
        "Chips and popovers accept local clicks without taking keyboard focus or adding taskbar buttons.");
    }
    using var target = new Form();
    strip.ShowDetached(target.Handle);
    Require(strip.Visible && NativeWallpaperWindows.GetWindow(strip.Handle, 4) != target.Handle &&
      StatusbarForeground.IsOurOverlay(strip.Handle, target.Handle) &&
      !StatusbarForeground.IsOurOverlay(strip.Handle, details.Handle) &&
      !StatusbarForeground.IsOurOverlay(details.Handle, target.Handle),
      "The strip must not join the target window's owner chain or exempt unrelated windows.");
    details.Show(strip);
    Require(StatusbarForeground.IsOurOverlay(details.Handle, target.Handle),
      "Only the strip's local popover follows its logical target.");
    details.Hide();
    strip.Hide();
    Require(!StatusbarForeground.IsOurOverlay(strip.Handle, target.Handle),
      "Hidden strips no longer participate in hit testing.");
  }

  private static void RequireTransparentReadouts(StatusbarPills layout, uint dpi, StatusbarType type, StatusbarPalette palette)
  {
    using var preview = StatusbarPillRenderer.CreatePreview(dpi, palette, true, layout.SpeedText, layout.CacheText, 99.9);
    Require(preview is not null && preview.Size == layout.Bounds.Size, "Preview uses the native pixel layout.");
    using var native = new Bitmap(preview!.Width, preview.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
    StatusbarPillRenderer.Render(native, layout, type, palette, 99.9, true,
      StatusbarChip.Session, StatusbarChip.Context, nativeHitSurface: true);
    foreach (var rect in new[] { layout.Speed, layout.Cache })
    {
      var padding = new Point(rect.X + type.Px(2), rect.Height / 2);
      Require(preview.GetPixel(padding.X, padding.Y).A == 0 && native.GetPixel(padding.X, padding.Y).A == 1 &&
        native.GetPixel(rect.X, rect.Y).A == 0, "Transparent padding remains clickable and rounded corners stay open.");
      int opaqueUnitPixels = 0;
      for (int y = 0; y < rect.Height; y++)
        for (int x = rect.Left; x < rect.Right; x++)
        {
          var visual = preview.GetPixel(x, y);
          var hit = native.GetPixel(x, y);
          Require(visual.A == 0 ? hit.A <= 1 : visual.ToArgb() == hit.ToArgb(),
            "Normal, hovered and expanded transparent views keep the exact same full-strength ink.");
          if (x >= rect.Right - type.Px(16) && visual.A >= 230) opaqueUnitPixels++;
        }
      Require(opaqueUnitPixels > 0, "The numeric unit is visible at full text contrast.");
    }
    Require(native.GetPixel(layout.Speed.Right, layout.Speed.Height / 2).A == 0 &&
      preview.GetPixel(layout.Speed.Right, layout.Speed.Height / 2).A == 0, "The toolbar retains its transparent input gap.");
  }

  private static void RequireAlignedReadout(StatusbarPills layout, StatusbarChip chip, StatusbarType type)
  {
    var bounds = new Rectangle(Point.Empty, layout.Chip(chip).Size);
    using var bitmap = new Bitmap(bounds.Width, bounds.Height);
    using (var g = Graphics.FromImage(bitmap))
    {
      g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
      g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
      StatusbarDraw.PaintChip(g, bounds, chip, chip == StatusbarChip.Session ? layout.SpeedReadout : layout.CacheReadout,
        layout.IconSize, false, type, StatusbarPalette.Dark, 99.9);
    }
    var columns = Enumerable.Range(0, bounds.Width).Select(x => Enumerable.Range(0, bounds.Height).Where(y =>
    {
      var ink = bitmap.GetPixel(x, y);
      return ink.G > 65 && ink.G - ink.R > 16 && ink.G - ink.B > 24;
    }).ToArray()).ToArray();
    var filled = Enumerable.Range(0, bounds.Width).Where(x => columns[x].Length > 0).ToArray();
    var ring = filled.TakeWhile((x, i) => x == filled[0] + i).ToArray();
    Require(ring.Length > 0 && filled.Length > ring.Length, "Rendered icon and number are distinct.");
    var rest = filled[ring.Length..];
    var digit = rest.TakeWhile((x, i) => x == rest[0] + i).ToArray();
    double ringMid = (ring.Min(x => columns[x][0]) + ring.Max(x => columns[x][^1])) / 2d;
    double digitMid = (digit.Min(x => columns[x][0]) + digit.Max(x => columns[x][^1])) / 2d;
    double gap = (digit[0] - ring[^1] - 1) / type.Scale;
    Require(gap is >= 4.5 and <= 6.5 && Math.Abs(ringMid - digitMid) <= .5,
      "Visible icon and numeric ink have an optical gap and share a midline to half a physical pixel.");
  }

  private static void Require(bool passed, string label)
  {
    if (!passed) throw new InvalidOperationException("A17 statusbar controls: " + label);
  }

  [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
