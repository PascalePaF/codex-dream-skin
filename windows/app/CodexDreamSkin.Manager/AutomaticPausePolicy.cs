using System.Runtime.InteropServices;
using System.Text;

namespace CodexDreamSkin.Manager;

internal readonly record struct AutomaticPauseEnvironment(bool OnBattery, bool OtherApplicationFullscreen, bool ClientForeground = true);

internal static class AutomaticPausePolicy
{
  internal static string? Evaluate(WallpaperPresentation presentation, AutomaticPauseEnvironment environment)
  {
    var battery = presentation.PauseOnBattery && environment.OnBattery;
    var fullscreen = presentation.PauseWhenFullscreen && environment.OtherApplicationFullscreen;
    return (battery, fullscreen) switch
    {
      (true, true) => "电池供电，且其他应用正在全屏",
      (true, false) => "电池供电",
      (false, true) => "其他应用正在全屏",
      _ => null,
    };
  }

  internal static bool MayAutomaticallyResume(bool manuallyPaused, string? previousAutomaticReason, string? currentReason) =>
    !manuallyPaused && previousAutomaticReason is not null && currentReason is null;

  internal static bool IsBatteryPower(byte acLineStatus, byte batteryFlag) =>
    acLineStatus == 0 && batteryFlag != 255 && (batteryFlag & 128) == 0;

  internal static bool CoversMonitor(Rectangle window, Rectangle monitor) => window.Width > 0 && window.Height > 0 &&
    monitor.Width > 0 && monitor.Height > 0 && window.Left <= monitor.Left + 2 && window.Top <= monitor.Top + 2 &&
    window.Right >= monitor.Right - 2 && window.Bottom >= monitor.Bottom - 2;

  // This only reads power and window geometry. It never activates, reorders,
  // closes, restarts, or changes properties of any application window.
  internal static AutomaticPauseEnvironment Capture(IntPtr target, int targetProcessId)
  {
    var onBattery = GetSystemPowerStatus(out var power) && IsBatteryPower(power.AcLineStatus, power.BatteryFlag);
    var fullscreen = false;
    var foreground = NativeWallpaperWindows.GetForegroundWindow();
    if (foreground == IntPtr.Zero || foreground == target)
      return new(onBattery, false);
    if (foreground == GetShellWindow() || foreground == GetDesktopWindow() ||
        !NativeWallpaperWindows.IsWindowVisible(foreground) || NativeWallpaperWindows.IsIconic(foreground))
      return new(onBattery, false, false);
    NativeWallpaperWindows.GetWindowThreadProcessId(foreground, out var process);
    if (process == 0 || process == targetProcessId) return new(onBattery, false);
    if (process == Environment.ProcessId) return new(onBattery, false, false);
    if (NativeWallpaperWindows.DwmGetWindowAttribute(foreground, 14, out var cloaked, 4) == 0 && cloaked != 0)
      return new(onBattery, false, false);
    var className = new StringBuilder(128);
    _ = GetClassName(foreground, className, className.Capacity);
    if (className.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
      return new(onBattery, false, false);
    var targetMonitor = MonitorFromWindow(target, 2);
    var foregroundMonitor = MonitorFromWindow(foreground, 2);
    if (targetMonitor != IntPtr.Zero && foregroundMonitor == targetMonitor)
    {
      var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
      if (GetMonitorInfo(targetMonitor, ref info))
      {
        if (TryWindowBounds(foreground, out var bounds)) fullscreen = CoversMonitor(ToRectangle(bounds), ToRectangle(info.Monitor));
      }
    }
    return new(onBattery, fullscreen, false);
  }

  // Only skip work when an ordinary opaque foreground window covers the complete client.
  // Shell surfaces, layered windows and the manager's own preview may still show the wallpaper.
  internal static bool ForegroundCovers(IntPtr target, Rectangle area)
  {
    if (area.IsEmpty) return false;
    var foreground = NativeWallpaperWindows.GetForegroundWindow();
    if (foreground == IntPtr.Zero || foreground == target || foreground == GetShellWindow() || foreground == GetDesktopWindow() ||
        NativeWallpaperWindows.IsIconic(foreground) || !NativeWallpaperWindows.IsWindowVisible(foreground) ||
        (NativeWallpaperWindows.GetWindowLongPtr(foreground, -20).ToInt64() & (0x00080000 | 0x00000020)) != 0) return false;
    NativeWallpaperWindows.GetWindowThreadProcessId(foreground, out var process);
    if (process == 0 || process == Environment.ProcessId) return false;
    if (!NativeWallpaperWindows.GetClientRect(foreground, out var client)) return false;
    var origin = Point.Empty;
    if (!NativeWallpaperWindows.ClientToScreen(foreground, ref origin)) return false;
    return new Rectangle(origin, new Size(client.Right, client.Bottom)).Contains(area);
  }

  private static bool TryWindowBounds(IntPtr window, out NativeWallpaperWindows.Rect bounds) =>
    GetExtendedFrameBounds(window, 9, out bounds, Marshal.SizeOf<NativeWallpaperWindows.Rect>()) == 0 || GetWindowRect(window, out bounds);

  private static Rectangle ToRectangle(NativeWallpaperWindows.Rect rectangle) =>
    Rectangle.FromLTRB(rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom);

  [StructLayout(LayoutKind.Sequential)]
  private struct SystemPowerStatus
  {
    public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
    public uint BatteryLifeTime, BatteryFullLifeTime;
  }
  [StructLayout(LayoutKind.Sequential)]
  private struct MonitorInfo
  {
    public int Size;
    public NativeWallpaperWindows.Rect Monitor, WorkArea;
    public uint Flags;
  }
  [DllImport("kernel32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
  [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
  [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
  [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
  private static extern int GetClassName(IntPtr window, StringBuilder name, int maximum);
  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetWindowRect(IntPtr window, out NativeWallpaperWindows.Rect rectangle);
  [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
  private static extern int GetExtendedFrameBounds(IntPtr window, int attribute,
    out NativeWallpaperWindows.Rect rectangle, int size);
}
