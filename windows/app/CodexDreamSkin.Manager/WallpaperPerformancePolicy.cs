using System.Runtime.InteropServices;
using System.Text;

namespace CodexDreamSkin.Manager;

internal readonly record struct WallpaperPerformanceState(bool? IsOnAcPower, TimeSpan? IdleTime, bool? IsFullscreen);
internal interface IWallpaperPerformanceProbe { WallpaperPerformanceState Capture(); }

internal static class WallpaperPerformancePolicy
{
  internal static bool IsEnabled(WallpaperAutoRenderOptions options) =>
    options.OnlyOnAcPower || options.OnlyWhenIdle || options.PauseWhenFullscreen;

  internal static string? Evaluate(WallpaperAutoRenderOptions options, WallpaperPerformanceState state)
  {
    if (options.OnlyOnAcPower && state.IsOnAcPower != true)
      return state.IsOnAcPower is null ? "等待确认外接电源" : "等待接通电源";
    if (options.OnlyWhenIdle && (state.IdleTime is null || state.IdleTime.Value.TotalSeconds < options.IdleSeconds))
      return state.IdleTime is null ? "等待确认空闲状态" : $"等待空闲 {options.IdleSeconds} 秒";
    if (options.PauseWhenFullscreen && state.IsFullscreen != false)
      return state.IsFullscreen is null ? "等待确认全屏状态" : "等待前台应用退出全屏";
    return null;
  }
}

// Read-only session state. No input hooks, screenshots, activation or process
// control are used. Unknown readings pause only the corresponding enabled rule.
internal sealed class WindowsWallpaperPerformanceProbe : IWallpaperPerformanceProbe
{
  public WallpaperPerformanceState Capture()
  {
    bool? ac = GetSystemPowerStatus(out var power) ? power.AcLineStatus switch { 0 => false, 1 => true, _ => null } : null;
    var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
    TimeSpan? idle = GetLastInputInfo(ref input) ? IdleDuration(unchecked((uint)Environment.TickCount), input.Time) : null;
    return new(ac, idle, Fullscreen());
  }

  internal static TimeSpan IdleDuration(uint now, uint lastInput)
  {
    var elapsed = unchecked(now - lastInput);
    // LASTINPUTINFO may be non-monotonic. Treat a future/suspect tick as recent
    // input instead of accidentally granting a multi-day idle interval.
    return TimeSpan.FromMilliseconds(elapsed > int.MaxValue ? 0 : elapsed);
  }

  private static bool? Fullscreen()
  {
    var window = GetForegroundWindow();
    if (window == IntPtr.Zero) return null;
    if (window == GetDesktopWindow() || window == GetShellWindow() || !IsWindowVisible(window) || IsIconic(window)) return false;
    GetWindowThreadProcessId(window, out var process);
    if (process == Environment.ProcessId) return false;
    var name = new StringBuilder(128); GetClassName(window, name, name.Capacity);
    if (name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
    if (DwmGetCloaked(window, 14, out var cloaked, 4) == 0 && cloaked != 0) return false;
    var monitor = MonitorFromWindow(window, 2); var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
    if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return null;
    if (DwmGetBounds(window, 9, out var bounds, Marshal.SizeOf<Rect>()) != 0 && !GetWindowRect(window, out bounds)) return null;
    return bounds.Right > bounds.Left && bounds.Bottom > bounds.Top &&
      bounds.Left <= info.Monitor.Left + 2 && bounds.Top <= info.Monitor.Top + 2 &&
      bounds.Right >= info.Monitor.Right - 2 && bounds.Bottom >= info.Monitor.Bottom - 2;
  }
  [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
  [StructLayout(LayoutKind.Sequential)] private struct Power { public byte AcLineStatus, BatteryFlag, Life, Flags; public uint Time, FullTime; }
  [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
  [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
  [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetSystemPowerStatus(out Power power);
  [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetLastInputInfo(ref LastInput input);
  [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
  [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
  [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
  [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr window);
  [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr window);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
  [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
  [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out Rect rectangle);
  [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetBounds(IntPtr window, int attribute, out Rect rectangle, int size);
  [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetCloaked(IntPtr window, int attribute, out int value, int size);
}
