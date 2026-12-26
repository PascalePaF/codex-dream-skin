using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Screen = System.Windows.Forms.Screen;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  private readonly DispatcherTimer _placementTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
  private HwndSource? _placementSource;
  private ManagerWindowPlacement? _normalPlacement;
  private bool _placementReady, _restoringPlacement, _movingWindow, _fitAfterMove;

  private void InitializeWindowPlacement()
  {
    if (_viewModel.WindowPlacement is not null) WindowStartupLocation = WindowStartupLocation.Manual;
    SourceInitialized += (_, _) =>
    {
      _placementSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
      _placementSource?.AddHook(OnPlacementMessage);
    };
    SizeChanged += (_, _) => RememberWindowPlacement();
    LocationChanged += (_, _) => RememberWindowPlacement();
    StateChanged += (_, _) => RememberWindowPlacement();
    _placementTimer.Tick += (_, _) => FlushWindowPlacement();
  }

  private IntPtr OnPlacementMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
  {
    if (message == 0x0231) // WM_ENTERSIZEMOVE
    { _movingWindow = true; _placementTimer.Stop(); }
    else if (message == 0x0047 && _movingWindow && _advancedOpen) // WM_WINDOWPOSCHANGED
      UpdateEditorWindow(); // Use the actual HWND bounds even before WPF finishes its resize layout.
    else if (message == 0x0232) // WM_EXITSIZEMOVE
    {
      _movingWindow = false;
      if (_fitAfterMove)
      {
        _fitAfterMove = false;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitVisibleWindowToWorkArea));
      }
      RememberWindowPlacement();
      UpdateEditorWindow();
    }
    else if (message == 0x007E || (message == 0x001A && wParam.ToInt64() == 0x002F)) // display or work area changed
      Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
      {
        FitVisibleWindowToWorkArea();
        UpdateEditorWindow();
      }));
    return IntPtr.Zero;
  }

  private void RestoreWindowPlacement()
  {
    if (_placementReady || _placementSource is not { Handle: var handle } || handle == IntPtr.Zero) return;
    var current = Screen.FromHandle(handle);
    var saved = _viewModel.WindowPlacement;
    var requested = saved ?? ManagerWindowPlacement.DefaultFor(current.DeviceName, current.WorkingArea, WindowScale(handle), Width, Height);
    var screen = Screen.AllScreens.FirstOrDefault(s => string.Equals(s.DeviceName, requested.Monitor,
      StringComparison.OrdinalIgnoreCase)) ?? current;
    if (ApplyWindowPlacement(handle, requested, screen))
      _normalPlacement = requested with { Monitor = screen.DeviceName };
    else
      _normalPlacement = ReadNormalPlacement(handle, Screen.FromHandle(handle));
    if (requested.Maximized) WindowState = WindowState.Maximized;
    _placementReady = true;
  }

  private void FitVisibleWindowToWorkArea()
  {
    if (!_placementReady || _disposed || _restoringPlacement || !IsVisible ||
        WindowState != WindowState.Normal || _placementSource is not { Handle: var handle } || handle == IntPtr.Zero) return;
    // Windows can deliver the work-area/DPI change before the native drag loop exits.
    if (_movingWindow) { _fitAfterMove = true; return; }
    var screen = Screen.FromHandle(handle);
    if (ReadNormalPlacement(handle, screen) is { } placement) ApplyWindowPlacement(handle, placement, screen);
  }

  private bool ApplyWindowPlacement(IntPtr handle, ManagerWindowPlacement requested, Screen screen)
  {
    var work = screen.WorkingArea;
    if (work.Width < 1 || work.Height < 1) return false;
    _restoringPlacement = true;
    try
    {
      // The existing HWND must enter the chosen monitor before GetDpiForWindow can
      // report that monitor's effective DPI. Both moves affect this window alone.
      bool Position(double scale)
      {
        MinWidth = Math.Min(_designMinWidth, work.Width / scale);
        MinHeight = Math.Min(_designMinHeight, work.Height / scale);
        var target = requested.Fit(work, scale, MinWidth, MinHeight);
        if (GetWindowRect(handle, out var outer) && target.Left == outer.Left && target.Top == outer.Top &&
            target.Right == outer.Right && target.Bottom == outer.Bottom) return true;
        const uint keepOrderAndFocus = 0x0004 | 0x0010 | 0x0200;
        return NativeWallpaperWindows.SetWindowPos(handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, keepOrderAndFocus);
      }
      var scale = WindowScale(handle);
      if (!Position(scale)) return false;
      var actualScale = WindowScale(handle);
      return actualScale == scale || Position(actualScale);
    }
    finally { _restoringPlacement = false; }
  }

  private static double WindowScale(IntPtr handle)
  {
    var dpi = NativeWallpaperWindows.GetDpiForWindow(handle);
    return dpi == 0 ? 1 : dpi / 96d;
  }
  private static ManagerWindowPlacement? ReadNormalPlacement(IntPtr handle, Screen screen)
  {
    if (!GetWindowRect(handle, out var outer) || outer.Right <= outer.Left || outer.Bottom <= outer.Top) return null;
    var rect = Drawing.Rectangle.FromLTRB(outer.Left, outer.Top, outer.Right, outer.Bottom);
    return ManagerWindowPlacement.Capture(screen.DeviceName, rect, screen.WorkingArea, WindowScale(handle));
  }
  private void CaptureOpenWindowPlacement()
  {
    if (!_placementReady || _disposed || _restoringPlacement || !IsVisible ||
        _placementSource is not { Handle: var handle } || handle == IntPtr.Zero || NativeWallpaperWindows.IsIconic(handle)) return;
    var screen = Screen.FromHandle(handle);
    if (IsZoomed(handle))
    {
      if (_normalPlacement is not null)
        _normalPlacement = _normalPlacement with { Monitor = screen.DeviceName, Maximized = true };
    }
    else if (WindowState == WindowState.Normal && ReadNormalPlacement(handle, screen) is { IsValid: true } normal)
      _normalPlacement = normal;
  }
  private void RememberWindowPlacement()
  {
    CaptureOpenWindowPlacement();
    _placementTimer.Stop();
    if (_placementReady && !_movingWindow && !_restoringPlacement && _normalPlacement is not null && _normalPlacement != _viewModel.WindowPlacement)
      _placementTimer.Start();
  }
  private void FlushWindowPlacement()
  {
    _placementTimer.Stop();
    CaptureOpenWindowPlacement();
    if (_placementReady && _normalPlacement is not null) _viewModel.SaveWindowPlacement(_normalPlacement);
  }
  private void DisposeWindowPlacement()
  {
    FlushWindowPlacement();
    if (_placementSource is { IsDisposed: false }) _placementSource.RemoveHook(OnPlacementMessage);
    _placementSource = null;
    _placementReady = false;
  }

  [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  private static extern bool IsZoomed(IntPtr hwnd);
  [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  private static extern bool GetWindowRect(IntPtr hwnd, out NativeWallpaperWindows.Rect rect);
}
