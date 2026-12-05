using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace CodexDreamSkin.Manager;

// The manager and wallpaper live on the same UI thread and observe the same Windows session.
internal sealed class WallpaperDisplaySession : IDisposable
{
  private static readonly Guid SessionDisplayStatus = new("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5");
  private HwndSource? _source;
  private nint _powerNotification;
  private bool _registered, _sessionKnown, _locked, _disconnected, _displayOff;
  internal string? PauseReason => _disconnected ? "Windows 会话已断开" : _locked ? "Windows 已锁屏" :
    _displayOff ? "显示器已关闭" : null;
  internal event Action? Changed;

  internal void Attach(HwndSource source)
  {
    _source = source;
    source.AddHook(OnMessage);
    _powerNotification = RegisterPowerSettingNotification(source.Handle, in SessionDisplayStatus, 0);
    EnsureSessionNotifications();
  }

  // Terminal Services can start after a sign-in app. Retry from the manager's existing status timer.
  internal void EnsureSessionNotifications()
  {
    if (_source is not { IsDisposed: false } source || (_registered && _sessionKnown)) return;
    if (!_registered) _registered = WTSRegisterSessionNotification(source.Handle, 0); // NOTIFY_FOR_THIS_SESSION
    _sessionKnown = ReadCurrentSession();
  }

  private bool ReadCurrentSession()
  {
    if (!WTSQuerySessionInformationW(0, -1, 25, out var buffer, out var bytes)) return false; // WTSSessionInfoEx
    try
    {
      // The WTSINFOEX level-1 union is eight-byte aligned in the Windows x64 build.
      // Only read its numeric prefix: connection state and lock flags.
      if (bytes >= 20 && Marshal.ReadInt32(buffer) == 1)
      {
        var state = Marshal.ReadInt32(buffer, 12);
        var flags = Marshal.ReadInt32(buffer, 16);
        Update(locked: flags switch { 0 => true, 1 => false, _ => null }, disconnected: state == 4);
        return flags is 0 or 1;
      }
      return false;
    }
    finally { WTSFreeMemory(buffer); }
  }

  private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
  {
    if (message == 0x02B1) // WM_WTSSESSION_CHANGE
    {
      switch ((int)wParam)
      {
        case 1: case 3: _sessionKnown = ReadCurrentSession(); break; // console or remote connection
        case 2: case 4: Update(disconnected: true); break;
        case 7: Update(locked: true); break;
        case 8: Update(locked: false); break;
      }
    }
    else if (message == 0x0218 && wParam == 0x8013 && lParam != 0 && // PBT_POWERSETTINGCHANGE
      Marshal.PtrToStructure<Guid>(lParam) == SessionDisplayStatus && Marshal.ReadInt32(lParam, 16) == sizeof(int))
    {
      int state = Marshal.ReadInt32(lParam, 20);
      if (state is >= 0 and <= 2) Update(displayOff: state == 0); // Dimmed displays are still visible.
    }
    return 0;
  }

  internal void Update(bool? locked = null, bool? disconnected = null, bool? displayOff = null)
  {
    var previous = PauseReason;
    _locked = locked ?? _locked;
    _disconnected = disconnected ?? _disconnected;
    _displayOff = displayOff ?? _displayOff;
    if (previous != PauseReason) Changed?.Invoke();
  }

  public void Dispose()
  {
    if (_source is { IsDisposed: false } source)
    {
      source.RemoveHook(OnMessage);
      if (_registered) WTSUnRegisterSessionNotification(source.Handle);
    }
    if (_powerNotification != 0) UnregisterPowerSettingNotification(_powerNotification);
    _powerNotification = 0;
    _registered = false;
    _source = null;
  }

  [DllImport("wtsapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);
  [DllImport("wtsapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool WTSUnRegisterSessionNotification(nint hwnd);
  [DllImport("wtsapi32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool WTSQuerySessionInformationW(nint server, int sessionId, int infoClass, out nint buffer, out int bytes);
  [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint buffer);
  [DllImport("user32.dll")] private static extern nint RegisterPowerSettingNotification(nint hwnd, in Guid setting, uint flags);
  [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnregisterPowerSettingNotification(nint registration);
}
