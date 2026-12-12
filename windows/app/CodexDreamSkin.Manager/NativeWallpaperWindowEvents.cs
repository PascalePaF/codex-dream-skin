using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

// Listen only to the thread that owns the selected window. Delivery and cleanup
// run on the manager's UI thread. The regular timer also covers missed events.
internal sealed class NativeWallpaperWindowEvents : IDisposable
{
  private const uint Foreground = 0x0003, MinimizeStart = 0x0016, MinimizeEnd = 0x0017;
  private const uint Show = 0x8002, Hide = 0x8003, Cloaked = 0x8017, Uncloaked = 0x8018;
  private const uint LocationChange = 0x800B;
  private readonly NativeWallpaperTarget _target;
  private readonly Action _synchronize;
  private readonly Func<bool> _waitingForRestore;
  private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
  private readonly WinEventProc _callback;
  private readonly List<IntPtr> _hooks = new();
  private DispatcherOperation? _pending;
  private bool _disposed;

  internal NativeWallpaperWindowEvents(NativeWallpaperTarget target, Action synchronize, Func<bool> waitingForRestore)
  {
    _target = target;
    _synchronize = synchronize;
    _waitingForRestore = waitingForRestore;
    _callback = OnEvent;
    var thread = NativeWallpaperWindows.GetWindowThreadProcessId(target.Handle, out var process);
    if (thread == 0 || process != target.ProcessId) return;
    void Watch(uint first, uint last)
    {
      // WINEVENT_OUTOFCONTEXT posts notifications to our message loop.
      var hook = SetWinEventHook(first, last, IntPtr.Zero, _callback, process, thread, 0);
      if (hook != IntPtr.Zero) _hooks.Add(hook);
    }
    Watch(MinimizeStart, MinimizeEnd);
    Watch(Show, Hide);
    Watch(Cloaked, Uncloaked);
    Watch(Foreground, Foreground);
    Watch(LocationChange, LocationChange);
  }

  internal bool Watches(NativeWallpaperTarget target) => _target.Same(target);

  private void OnEvent(IntPtr hook, uint kind, IntPtr hwnd, int objectId, int childId, uint thread, uint time)
  {
    if (_disposed || hwnd != _target.Handle || objectId != 0 || childId != 0 ||
        (kind == LocationChange && !_waitingForRestore()) ||
        _pending is not null || _dispatcher.HasShutdownStarted) return;
    // A burst (including minimize immediately followed by restore) represents
    // the current HWND state. Reconcile it once, outside the native callback.
    _pending = _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
    {
      _pending = null;
      if (!_disposed) _synchronize();
    }));
  }

  public void Dispose()
  {
    if (_disposed) return;
    _disposed = true;
    _pending?.Abort();
    _pending = null;
    foreach (var hook in _hooks) UnhookWinEvent(hook);
    _hooks.Clear();
  }

  private delegate void WinEventProc(IntPtr hook, uint kind, IntPtr hwnd, int objectId, int childId, uint thread, uint time);
  [DllImport("user32.dll")]
  private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
    WinEventProc callback, uint process, uint thread, uint flags);
  [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
}
