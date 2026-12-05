using System.Runtime.InteropServices;

namespace CodexDreamSkin.Manager;

internal static class ManagerA17StatusbarViewSelfTest
{
  internal static void Run()
  {
    var data = new StatusbarDashboard("34.8%", "109.5 tok/s", 34.8,
      [new("剩余空间", "333.7k", 65.2)], [new("会话累计 token", "6.5M")], [89.5, 109.5], "当前会话");
    foreach (var dpi in new uint[] { 96, 144, 192 })
    {
      using var type = new StatusbarType(dpi);
      var slot = new Rectangle(-1130, -25, type.Px(420), type.Px(30));
      var full = StatusbarPills.Arrange(slot, type, data);
      Require(full.Available && slot.Contains(full.Bounds) && full.ContextText.Contains("上下文窗口") &&
        full.SessionText.Contains("会话统计") && full.SessionText.EndsWith("109.5 tok/s"),
        "Both named readings fit the physical slot at multiple DPIs.");
      slot.Width = type.Px(165);
      var compact = StatusbarPills.Arrange(slot, type, data);
      Require(compact.Available && slot.Contains(compact.Bounds) && compact.ContextText == "34.8%" &&
        compact.SessionText == "109.5 tok/s" && compact.Context.Right < compact.Session.Left,
        "Compact chips retain the two readings and the literal speed unit.");
      Require(StatusbarPills.Arrange(new(1, 1, type.Px(55), type.Px(28)), type, data).Available == false &&
        StatusbarPills.Arrange(new(1, 1, type.Px(300), type.Px(12)), type, data).Available == false,
        "Never overpaint native controls when the slot is unusable.");
      var recent = StatusbarPills.Arrange(slot, type, data with { SourceLabel = "最近的桌面会话" });
      Require(recent.Available && recent.ContextText.Contains("最近"), "Do not disguise a recent-session fallback.");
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
    using var details = new StatusbarDetailsWindow(() => { });
    foreach (var form in new Form[] { strip, details })
    {
      long flags = NativeWallpaperWindows.GetWindowLongPtr(form.Handle, -20).ToInt64();
      const long noActivateToolWindow = 0x08000000L | 0x80;
      Require((flags & noActivateToolWindow) == noActivateToolWindow && (flags & 0x20) == 0 && !form.ShowInTaskbar &&
        !form.Visible && SendMessage(form.Handle, 0x21, IntPtr.Zero, IntPtr.Zero) == new IntPtr(3),
        "Chips and popovers accept local clicks without taking keyboard focus or adding taskbar buttons.");
    }
  }

  private static void Require(bool passed, string label)
  {
    if (!passed) throw new InvalidOperationException("A17 statusbar controls: " + label);
  }

  [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
