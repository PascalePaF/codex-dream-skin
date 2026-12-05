using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace CodexDreamSkin.Manager;

internal sealed class ManagerTrayWindows(Window manager, Func<Window?> importWindow, Func<bool> restoreMaximized)
{
  private Window? _hiddenImport;
  private nint _restoreFocus;
  private nint _clickedWindow;
  private nint _hiddenOwner;

  private static nint Handle(Window? window) => window is null ? 0 : new WindowInteropHelper(window).Handle;
  private static bool InFamily(nint window, nint managerHandle, nint importHandle)
  {
    // GW_OWNER also follows an owned WPF overlapped window, which GA_ROOTOWNER can return as its own root.
    for (var current = GetAncestor(window, 2); current != 0; current = NativeWallpaperWindows.GetWindow(current, 4))
      if (current == managerHandle || current == importHandle) return true;
    return false;
  }

  internal bool ShouldHide(nint foreground)
  {
    _clickedWindow = 0;
    if (!manager.IsVisible || manager.WindowState == WindowState.Minimized) return false;
    var main = Handle(manager);
    var importWindowInstance = importWindow();
    var import = Handle(importWindowInstance);
    if (InFamily(foreground, main, import)) { _clickedWindow = foreground; return true; }
    if (foreground == 0) return manager.IsActive || importWindowInstance?.IsActive == true;
    if (!IsNotificationArea(foreground)) return false;

    // Explorer sometimes activates its taskbar before delivering a notification-icon click.
    // The previous application remains first in the normal application z-order below the shell.
    var ours = false;
    EnumWindows((window, _) =>
    {
      if (!NativeWallpaperWindows.IsWindowVisible(window) || NativeWallpaperWindows.IsIconic(window) ||
          IsNotificationArea(window) || NativeWallpaperWindows.DwmGetWindowAttribute(window, 14, out var cloaked, 4) == 0 && cloaked != 0)
        return true;
      long extended = NativeWallpaperWindows.GetWindowLongPtr(window, -20).ToInt64();
      if ((extended & 0x08000000) != 0) return true; // Nonactivating overlays can sit above the actual app.
      if (InFamily(window, main, import)) { _clickedWindow = window; ours = true; return false; }
      return (extended & 0x00000080) != 0;
    }, 0);
    return ours;
  }

  internal void Hide()
  {
    var main = Handle(manager);
    var import = importWindow();
    var foreground = NativeWallpaperWindows.GetForegroundWindow();
    if (!InFamily(foreground, main, Handle(import))) foreground = _clickedWindow;
    _restoreFocus = InFamily(foreground, main, Handle(import)) ? foreground : GetLastActivePopup(main);
    _clickedWindow = 0;
    _hiddenOwner = main;
    if (main != 0) ShowOwnedPopups(main, false);
    if (import?.IsVisible == true)
    {
      _hiddenImport = import;
      if (Handle(import) != 0) ShowOwnedPopups(Handle(import), false);
      import.Hide();
    }
    manager.Hide();
  }

  internal void Show()
  {
    var main = Handle(manager);
    var import = importWindow();
    var remembered = _restoreFocus != 0 ? _restoreFocus : GetLastActivePopup(main);
    if (!manager.IsVisible) manager.Show();
    if (manager.WindowState == WindowState.Minimized)
      manager.WindowState = restoreMaximized() ? WindowState.Maximized : WindowState.Normal;
    if (_hiddenOwner != 0) ShowOwnedPopups(_hiddenOwner, true);
    if (_hiddenImport is not null && ReferenceEquals(import, _hiddenImport))
    {
      import.Show();
      ShowOwnedPopups(Handle(import), true);
    }
    _hiddenImport = null;
    _hiddenOwner = _restoreFocus = _clickedWindow = 0;
    main = Handle(manager);
    if (remembered != main && InFamily(remembered, main, Handle(import)) &&
        NativeWallpaperWindows.IsWindowVisible(remembered) && !NativeWallpaperWindows.IsIconic(remembered) && IsWindowEnabled(remembered))
      SetForegroundWindow(remembered);
    else manager.Activate();
  }

  private static bool IsNotificationArea(nint window)
  {
    var name = new StringBuilder(96);
    GetClassNameW(window, name, name.Capacity);
    return name.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or
      "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland";
  }

  private delegate bool EnumWindowsProc(nint window, nint data);
  [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint data);
  [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
  [DllImport("user32.dll")] private static extern nint GetLastActivePopup(nint window);
  [DllImport("user32.dll")] private static extern bool ShowOwnedPopups(nint window, bool show);
  [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
  [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
  private static extern int GetClassNameW(nint window, StringBuilder name, int capacity);
}
