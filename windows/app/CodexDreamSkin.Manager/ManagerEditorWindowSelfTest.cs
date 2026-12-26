using System.Runtime.InteropServices;
using System.Windows.Interop;
using Screen = System.Windows.Forms.Screen;
using Wpf = System.Windows;
using System.Windows.Input;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerEditorWindowSelfTest
{
  internal static void Verify(ManagerWindow window)
  {
    VerifyVerticalBounds();
    foreach (var scale in new[] { 1, 1.25, 1.5, 2.0 })
    {
      var monitor = new Rectangle(-3840, -90, 3840, 2070);
      var owner = new Rectangle(-3760, 20, 1900, 1080);
      var first = ManagerWindow.EditorBounds(owner, monitor, scale, false);
      var both = ManagerWindow.EditorBounds(owner, monitor, scale, true);
      Check(first.Left > owner.Right && both.Left == first.Left && first.Top == owner.Top &&
        both.Height == owner.Height && both.Width > first.Width && monitor.Contains(both), "Panel expansion or DPI");
      var maximized = ManagerWindow.EditorBounds(monitor, monitor, scale, true);
      Check(maximized.Right == monitor.Right && monitor.Contains(maximized), "Overflow while maximized");
      Check(ManagerWindow.EditorBounds(owner, monitor, scale, true, new Point(-1700, 40)).Location ==
        new Point(-1700, 40), "Lost the dragged position");

      // Both widths overflow on the right, even after moving the manager.
      // The old screen-edge clamp left the tool stationary in this case.
      var wide = new Rectangle(-3600, 20, 3450, 1080);
      var moved = new Rectangle(wide.Left - 45, wide.Top + 32, wide.Width, wide.Height);
      foreach (var playlist in new[] { false, true })
      {
        var before = ManagerWindow.EditorBounds(wide, monitor, scale, playlist);
        var after = ManagerWindow.EditorBounds(moved, monitor, scale, playlist);
        Check(before.Right == wide.Right && before.Top > wide.Top && before.Bottom == wide.Bottom &&
          after.X == before.X - 45 && after.Y == before.Y + 32 && after.Size == before.Size,
          "A wide manager left the editor pinned to the monitor");
        var resized = new Rectangle(moved.Left, moved.Top, moved.Width + 40, moved.Height - 60);
        var changed = ManagerWindow.EditorBounds(resized, monitor, scale, playlist);
        Check(changed.Right == resized.Right && changed.Bottom == resized.Bottom && changed.Width == after.Width,
          "Resizing lost the editor's right or bottom edge");
      }
      var offset = ManagerWindow.EditorOffset.Capture(wide, new Point(wide.Right - 1000, wide.Top + 80), 1);
      var other = new Rectangle(40, 10, 2200, 1350);
      var anchor = offset.Resolve(other, scale);
      Check(anchor == new Point(other.Right - (int)(1000 * scale), other.Top + (int)(80 * scale)) &&
        ManagerWindow.EditorBounds(other, new Rectangle(0, 0, 2560, 1600), scale, true, anchor).Location == anchor,
        "A manual offset did not follow across monitors and DPI changes");
    }

    // Use real, non-activating windows with an isolated settings store and a
    // disconnected host. This exercises the owner relationship and native sizing.
    window.SetAdvancedOpen(false);
    window.Content = window.RootView;
    window.Opacity = 0;
    window.ShowActivated = false;
    window.ShowInTaskbar = false;
    window.IsHitTestVisible = false;
    try
    {
      Pump(window.ViewModel.InitializeAsync());
      window.Show(); Drain();
      (double, double, double) Widths() => (window.SidebarColumn.ActualWidth, window.LibraryColumn.ActualWidth, window.PreviewColumn.ActualWidth);
      var original = Widths();
      Check(original.Item2 > 0 && !window.HandleShortcut(Key.M, ModifierKeys.None, window.RootView), "Shortcut outside canvas");
      window.SetAdvancedOpen(true); Drain();
      var tool = Wpf.Window.GetWindow(window.AdvancedPage);
      Check(tool is not null && tool != window && tool.Owner == window && tool.IsVisible && !tool.ShowInTaskbar &&
        !tool.ShowActivated && window.AdvancedPage.ActualWidth >= 300 && Widths() == original, "Advanced changed the main columns");
      var firstWidth = tool!.ActualWidth;
      window.SetPlaylistOpen(true); Pump(window.ViewModel.PlaylistListingReady); Drain();
      Check(window.PlaylistPanel.IsVisible && window.AdvancedPage.IsVisible && tool.ActualWidth > firstWidth + 250 &&
        window.PlaylistPanel.TranslatePoint(new Wpf.Point(), tool).X >= window.AdvancedPage.ActualWidth &&
        Widths() == original, "Playing changed the main layout");
      var editor = (Wpf.FrameworkElement)tool.Content;
      RenderPlaylist(editor, editor.RenderSize, "codex-editor-panels");
      Click(window.SettingsButton); Drain();
      Check(!tool.IsVisible && window.ViewModel.IsSettingsPage, "Editors leaked into settings");
      Click(window.SettingsButton); Drain();
      Check(tool.IsVisible && !window.ViewModel.IsSettingsPage && window.PlaylistPanel.IsVisible &&
        Widths() == original, "Returning from settings lost a panel or changed the main window");
      window.SetExpandedPreview(true); Drain();
      RenderPlaylist(window.RootView, window.RootView.RenderSize, "codex-editor-main");
      var stage = window.ExpandedPreviewStage.RenderSize;
      window.SetPlaylistOpen(false); Drain();
      Check(window.ExpandedPreviewStage.RenderSize == stage && Math.Abs(tool.ActualWidth - firstWidth) <= 1,
        "Collapsing playback resized the artboard");
      window.SetPlaylistOpen(true); Pump(window.ViewModel.PlaylistListingReady); Drain();
      window.Hide(); Drain();
      Check(!tool.IsVisible, "The editor remained visible without its owner");
      window.Show(); Drain();
      Check(tool.IsVisible && window.PlaylistPanel.IsVisible && Widths() == original, "The editor did not return with its owner");
      tool.Close(); Drain();
      Check(!tool.IsVisible && !window.IsAdvancedOpen && window.IsVisible && Widths() == original, "Close affected the main window");
      window.SetAdvancedOpen(true); Drain();
      VerifyFollow(window, tool);
    }
    finally { window.Dispose(); window.Close(); }
  }

  private static void VerifyVerticalBounds()
  {
    // Full-height regression: the owner moved down 217 px but the editor
    // stayed at zero. Also exercise a negative origin, an inset taskbar,
    // a manually positioned tool and a right edge too narrow for playback.
    foreach (var scale in new[] { 1, 1.25, 1.5, 2.0 })
    foreach (var playlist in new[] { false, true })
    {
      int Px(int value) => (int)Math.Round(value * scale);
      var work = new Rectangle(-Px(3440), -Px(166), Px(3440), Px(1161));
      foreach (var inside in new[] { false, true })
      {
        var owner = new Rectangle(work.Left, work.Top, inside ? work.Width - Px(10) : Px(2178), work.Height);
        var start = ManagerWindow.EditorBounds(owner, work, scale, playlist);
        var inset = inside ? Px(48) : 0;
        Check(start.Top == owner.Top + inset && start.Bottom == work.Bottom, "Initial full-height alignment");
        foreach (var shift in new[] { 1, 32, 217, 405, 217, 1, 0, -80, 0 })
        {
          var moved = owner;
          moved.Offset(0, Px(shift));
          var actual = ManagerWindow.EditorBounds(moved, work, scale, playlist);
          Check(actual.Top == Math.Max(work.Top, moved.Top + inset) &&
            actual.Bottom == Math.Min(work.Bottom, moved.Bottom) &&
            actual.Left == start.Left && actual.Width == start.Width && work.Contains(actual),
            $"Vertical alignment at {scale}x, shift {shift}, playlist {playlist}, inset {inside}: {actual}");
          if (shift == 0) Check(actual == start, "Editor height did not recover");
          var manual = ManagerWindow.EditorBounds(moved, work, scale, playlist, new Point(work.Left + Px(22), moved.Top + Px(60)));
          Check(manual.Top == Math.Max(work.Top, moved.Top + Px(60)) && work.Contains(manual),
            "Manual vertical offset was pinned to the display");
        }
        var almostHidden = owner;
        almostHidden.Offset(0, work.Height - 1);
        var reachable = ManagerWindow.EditorBounds(almostHidden, work, scale, playlist);
        Check(reachable.Height >= Px(180) && work.Contains(reachable), "Tool caption is unreachable at the lower edge");
      }
    }
  }

  private static void VerifyFollow(ManagerWindow window, Wpf.Window tool)
  {
    var owner = new WindowInteropHelper(window).Handle;
    var editor = new WindowInteropHelper(tool).Handle;
    var work = Screen.FromHandle(owner).WorkingArea;
    static Rectangle Bounds(IntPtr handle)
    {
      Check(GetWindowRect(handle, out var rect), "Cannot read fixture bounds");
      return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }
    static void Move(IntPtr handle, int x, int y)
    {
      const uint moveOnly = 0x0001 | 0x0004 | 0x0010 | 0x0200;
      Check(NativeWallpaperWindows.SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, moveOnly), "Cannot move fixture");
      Drain();
    }

    // Only the two invisible fixture HWNDs receive these messages. No cursor
    // or keyboard input and no assumptions about the primary monitor's origin.
    var left = work.Right - Bounds(owner).Width - 24;
    Move(owner, left, work.Top);
    var before = Bounds(editor);
    SendMessage(owner, 0x0231, IntPtr.Zero, IntPtr.Zero);
    Move(owner, left - 30, work.Top);
    Check(Bounds(editor).Left == before.Left - 30, "The editor did not follow a native move");
    SendMessage(owner, 0x0232, IntPtr.Zero, IntPtr.Zero);
    // Repeat the regression with both native HWNDs. Assert the intermediate
    // position before ending the drag as well as the restored height.
    var original = Bounds(owner);
    const uint sizeAndMove = 0x0004 | 0x0010 | 0x0200;
    Check(NativeWallpaperWindows.SetWindowPos(owner, IntPtr.Zero, left, work.Top,
      original.Width, work.Height, sizeAndMove), "Cannot size the full-height fixture");
    Drain();
    foreach (var playlist in new[] { false, true })
    {
      window.SetPlaylistOpen(playlist);
      if (playlist) Pump(window.ViewModel.PlaylistListingReady);
      Drain();
      var top = Bounds(editor);
      var delta = Math.Min(217, work.Height / 4);
      SendMessage(owner, 0x0231, IntPtr.Zero, IntPtr.Zero);
      Move(owner, left, work.Top + delta);
      var down = Bounds(editor);
      Check(down.Top == top.Top + delta && down.Bottom == work.Bottom && down.Width == top.Width,
        $"Vertical drag lost its anchor: {top} to {down}, expected shift {delta}");
      Move(owner, left, work.Top);
      SendMessage(owner, 0x0232, IntPtr.Zero, IntPtr.Zero);
      Drain();
      Check(Bounds(editor) == top, "A reverse drag did not restore the full editor");
    }
    window.SetPlaylistOpen(false);
    Check(NativeWallpaperWindows.SetWindowPos(owner, IntPtr.Zero, left - 30, work.Top,
      original.Width, original.Height, sizeAndMove), "Cannot restore the fixture size");
    Drain();
    SendMessage(editor, 0x0231, IntPtr.Zero, IntPtr.Zero);
    Move(editor, work.Left + 16, work.Top);
    SendMessage(editor, 0x0232, IntPtr.Zero, IntPtr.Zero);
    Drain();
    Move(owner, left, work.Top);
    Check(Bounds(editor).Left == work.Left + 46, "Moving the manager discarded the manual placement");
    var offset = Bounds(editor).Left - Bounds(owner).Right;
    window.WindowState = Wpf.WindowState.Minimized; Drain();
    Check(!tool.IsVisible, "The editor remained visible when minimized");
    window.WindowState = Wpf.WindowState.Normal; Drain();
    Check(tool.IsVisible && Bounds(editor).Left - Bounds(owner).Right == offset,
      "Restoring the manager discarded the manual placement");
  }

  [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  private static extern bool GetWindowRect(IntPtr handle, out NativeWallpaperWindows.Rect rect);
  [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  private static extern IntPtr SendMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

  private static void Check(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException("Editor window: " + message);
  }
}
