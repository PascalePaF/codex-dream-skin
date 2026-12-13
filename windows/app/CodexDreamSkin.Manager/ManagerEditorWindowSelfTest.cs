using Wpf = System.Windows;
using System.Windows.Input;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerEditorWindowSelfTest
{
  internal static void Verify(ManagerWindow window)
  {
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
    }
    finally { window.Dispose(); window.Close(); }
  }

  private static void Check(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException("Editor window: " + message);
  }
}
