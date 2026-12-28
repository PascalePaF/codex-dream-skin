using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodexDreamSkin.Manager;

internal readonly record struct StatusbarWindowTarget(IntPtr Handle, Rectangle Bounds, uint Dpi, uint ProcessId = 0);

internal sealed class StatusbarForeground
{
  private IntPtr _previous, _owner;
  private uint _process, _ownerProcess;
  private readonly Func<IntPtr, uint, bool> _isOfficial;
  private readonly Func<IntPtr, uint, StatusbarWindowTarget?> _readOwner;
  private readonly Func<StatusbarWindowTarget?>? _discover;
  private readonly Func<IntPtr, uint, bool>? _isAlive;
  private bool _selected;
  internal bool HasLiveOwner => _selected;
  private long _nextDiscovery;

  public StatusbarForeground() : this(IsOfficialMainWindow, ReadOwner, () => DiscoverUnique(IsOfficialMainWindow),
    (h, pid) => NativeWallpaperWindows.GetWindowThreadProcessId(h, out var actual) != 0 && actual == pid) { }
  internal StatusbarForeground(Func<IntPtr, uint, bool> isOfficial, Func<IntPtr, uint, StatusbarWindowTarget?> readOwner,
      Func<StatusbarWindowTarget?>? discover = null, Func<IntPtr, uint, bool>? isAlive = null)
  { _isOfficial = isOfficial; _readOwner = readOwner; _discover = discover; _isAlive = isAlive; }

  public StatusbarWindowTarget? Current()
  {
    var handle = NativeWallpaperWindows.GetForegroundWindow();
    uint process = 0;
    if (handle != IntPtr.Zero) NativeWallpaperWindows.GetWindowThreadProcessId(handle, out process);
    return Observe(handle, process, Environment.TickCount64);
  }

  internal StatusbarWindowTarget? Observe(IntPtr handle, uint process, long now = 0)
  {
    // Focus is briefly absent while Windows hands it from an editor to an IME or another application.
    // An already chosen owner has its own independently verifiable lifetime.
    if ((handle == IntPtr.Zero || process == 0) && !_selected) return null;
    if (handle != IntPtr.Zero && process != 0 && (handle != _previous || process != _process))
    {
      _previous = handle;
      _process = process;
      if (process != 0 && _isOfficial(handle, process))
      {
        _owner = handle;
        _ownerProcess = process;
        _selected = true;
      }
    }
    if (_selected)
    {
      var current = _readOwner(_owner, _ownerProcess);
      if (current.HasValue || _isAlive == null || _isAlive(_owner, _ownerProcess)) return current;
      _selected = false;
      _owner = IntPtr.Zero;
      _nextDiscovery = 0;
    }
    // From the tray there may be no focused owner yet. Native discovery alone runs at
    // this cadence; it never traverses other applications' accessibility trees. A second
    // eligible window makes the background choice ambiguous until the user selects one.
    if (_discover != null && now >= _nextDiscovery)
    {
      _nextDiscovery = now + 5000;
      var unique = _discover();
      _owner = unique?.Handle ?? IntPtr.Zero;
      _ownerProcess = unique?.ProcessId ?? 0;
    }
    return _readOwner(_owner, _ownerProcess);
  }

  internal void ConfirmAttachment(StatusbarWindowTarget target)
  {
    if (target.Handle == _owner && target.ProcessId == _ownerProcess) _selected = true;
  }

  // A persisted route is global. Unlike discovery, count covered, minimized
  // and cloaked main windows too. A second window makes it unsafe to assign.
  internal static bool IsOnlyClient(StatusbarWindowTarget target)
  {
    bool found = false;
    int visited = 0;
    bool complete = EnumWindows((hwnd, _) =>
    {
      if (++visited > 2048) return false;
      if (!NativeWallpaperWindows.IsWindowVisible(hwnd) ||
          NativeWallpaperWindows.GetWindowThreadProcessId(hwnd, out var pid) == 0 ||
          !IsOfficialMainWindow(hwnd, pid)) return true;
      if (hwnd != target.Handle || pid != target.ProcessId || NativeWallpaperWindows.IsIconic(hwnd)) return false;
      found = true;
      return true;
    }, IntPtr.Zero);
    return complete && found;
  }

  internal static StatusbarWindowTarget? DiscoverUnique(Func<IntPtr, uint, bool> isOfficial)
  {
    StatusbarWindowTarget? result = null;
    int visited = 0;
    bool ambiguous = false;
    var completed = EnumWindows((hwnd, _) =>
    {
      if (++visited > 2048) return false;
      if (!NativeWallpaperWindows.IsWindowVisible(hwnd) || NativeWallpaperWindows.IsIconic(hwnd) ||
          NativeWallpaperWindows.GetWindowThreadProcessId(hwnd, out var pid) == 0 || !isOfficial(hwnd, pid)) return true;
      var candidate = ReadOwner(hwnd, pid);
      if (candidate == null || !HasExposedContent(candidate.Value)) return true;
      if (result.HasValue) { ambiguous = true; return false; }
      result = candidate;
      return true;
    }, IntPtr.Zero);
    return completed && !ambiguous ? result : null;
  }

  internal static bool HasExposedContent(StatusbarWindowTarget target)
  {
    // Only seeds for bounded discovery, never coordinates used to place buttons.
    foreach (var y in new[] { 0.92, 0.72, 0.52, 0.28 })
    foreach (var x in new[] { 0.62, 0.40, 0.82, 0.22 })
    {
      var bounds = target.Bounds;
      var spot = new Rectangle(bounds.Left + (int)(bounds.Width * x), bounds.Top + (int)(bounds.Height * y), 1, 1);
      if (CanPresent(target, spot)) return true;
    }
    return false;
  }

  private static StatusbarWindowTarget? ReadOwner(IntPtr handle, uint expectedProcess)
  {
    if (handle == IntPtr.Zero || NativeWallpaperWindows.GetWindowThreadProcessId(handle, out var pid) == 0 ||
        (expectedProcess != 0 && expectedProcess != pid) || !NativeWallpaperWindows.IsWindowVisible(handle) ||
        NativeWallpaperWindows.IsIconic(handle) || IsCloaked(handle) ||
        !NativeWallpaperWindows.GetClientRect(handle, out var rect)) return null;
    var point = Point.Empty;
    if (rect.Right < 160 || rect.Bottom < 120 || !NativeWallpaperWindows.ClientToScreen(handle, ref point)) return null;
    return new(handle, new Rectangle(point.X, point.Y, rect.Right, rect.Bottom), NativeWallpaperWindows.GetDpiForWindow(handle), pid);
  }

  internal static bool CanRemainAttached(StatusbarWindowTarget target, Rectangle screenArea)
  {
    var owner = ReadOwner(target.Handle, target.ProcessId);
    return owner.HasValue && owner.Value.Bounds == target.Bounds && owner.Value.Dpi == target.Dpi &&
      screenArea.Width > 0 && screenArea.Height > 0 && target.Bounds.Contains(screenArea);
  }

  internal static bool OwnerMenuOpen(StatusbarWindowTarget target)
  {
    var thread = NativeWallpaperWindows.GetWindowThreadProcessId(target.Handle, out var pid);
    if (thread == 0 || pid != target.ProcessId) return false;
    var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
    const uint menuFlags = 0x4 | 0x8 | 0x10; // GUI_INMENUMODE, GUI_SYSTEMMENUMODE, GUI_POPUPMENUMODE
    if (!GetGUIThreadInfo(thread, ref info) || (info.Flags & menuFlags) == 0 || info.MenuOwner == IntPtr.Zero) return false;
    return GetAncestor(info.MenuOwner, 3) == target.Handle; // GA_ROOTOWNER includes owned native menus
  }

  internal static bool CanPresent(StatusbarWindowTarget target, Rectangle screenArea)
  {
    if (!CanRemainAttached(target, screenArea)) return false;
    // Our own controls can receive point hits. Inspect windows lying between them
    // and Codex as well so a partly covered button cannot leak onto another application.
    var center = new Point(screenArea.Left + screenArea.Width / 2, screenArea.Top + screenArea.Height / 2);
    if (!HitBelongsToOwner(center, target.Handle)) return false;
    var above = NativeWallpaperWindows.GetWindow(target.Handle, 3); // GW_HWNDPREV, in front of the owner
    for (int visited = 0; above != IntPtr.Zero && visited < 2048; visited++)
    {
      if (NativeWallpaperWindows.IsWindowVisible(above) && !NativeWallpaperWindows.IsIconic(above) &&
          GetWindowRect(above, out var outer) && screenArea.IntersectsWith(ToRectangle(outer)) &&
          !IsOurOverlay(above, target.Handle) && Covers(above, outer, screenArea, target.Handle)) return false;
      above = NativeWallpaperWindows.GetWindow(above, 3);
    }
    return above == IntPtr.Zero;
  }

  // A native cross-process owner would couple the editor's input to the manager's
  // UI thread. Only the exact, visible strip (and its own popover) is exempt from
  // occlusion checks. Both the locator worker and the UI thread read this map.
  private static readonly Dictionary<nint, nint> Strips = new();

  internal static void Associate(nint strip, nint target)
  {
    lock (Strips)
    {
      if (target == 0) Strips.Remove(strip);
      else Strips[strip] = target;
    }
  }

  internal static bool IsOurOverlay(IntPtr window, IntPtr owner)
  {
    for (int depth = 0; depth < 2 && window != 0; depth++)
    {
      if (NativeWallpaperWindows.GetWindowThreadProcessId(window, out var process) == 0 ||
          process != (uint)Environment.ProcessId) return false;
      lock (Strips)
        if (Strips.TryGetValue(window, out var target)) return target == owner;
      window = NativeWallpaperWindows.GetWindow(window, 4); // GW_OWNER
    }
    return false;
  }

  private static bool HitBelongsToOwner(Point point, IntPtr owner)
  {
    var root = GetAncestor(WindowFromPoint(point), 2); // GA_ROOT
    return root == owner || IsOurOverlay(root, owner);
  }

  private static bool Covers(IntPtr window, NativeWallpaperWindows.Rect outer, Rectangle area, IntPtr owner)
  {
    if (IsCloaked(window)) return false;
    bool hasLayerAttributes = NativeWallpaperWindows.GetLayeredWindowAttributes(window, out _, out var alpha, out var flags);
    if (hasLayerAttributes && (flags & 2) != 0 && alpha == 0) return false;
    area = Rectangle.Intersect(area, ToRectangle(outer));
    if (GetFrameBounds(window, 9, out var frame, Marshal.SizeOf<NativeWallpaperWindows.Rect>()) == 0)
      area = Rectangle.Intersect(area, ToRectangle(frame)); // exclude invisible resize borders
    if (area.Width <= 0 || area.Height <= 0) return false;
    // An idle compositor can keep a monitor-sized HWND whose entire input passes
    // through to Codex. Its bounding rectangle alone does not identify a blocker.
    // Known nonzero opacity, colour-keyed and unknown per-pixel surfaces stay conservative.
    if (hasLayerAttributes && flags == 0 &&
        IsVerifiedPassThrough(GetExtendedStyle(window, -20), window == NativeWallpaperWindows.GetForegroundWindow(),
          area, point => HitBelongsToOwner(point, owner))) return false;
    var region = CreateRectRgn(0, 0, 0, 0);
    if (region == IntPtr.Zero) return true;
    try
    {
      var kind = GetWindowRgn(window, region);
      if (kind == 0) return true; // ordinary rectangular window
      if (kind == 1) return false; // NULLREGION
      var relative = new NativeWallpaperWindows.Rect { Left = area.Left - outer.Left, Top = area.Top - outer.Top,
        Right = area.Right - outer.Left, Bottom = area.Bottom - outer.Top };
      return RectInRegion(region, ref relative);
    }
    finally { DeleteObject(region); }
  }

  internal static bool IsVerifiedPassThrough(int extendedStyle, bool foreground, Rectangle area, Func<Point, bool> hitsOwner)
  {
    const int layeredAndTransparent = 0x80000 | 0x20; // WS_EX_LAYERED | WS_EX_TRANSPARENT
    if (foreground || (extendedStyle & layeredAndTransparent) != layeredAndTransparent ||
        area.Width < 1 || area.Height < 1) return false;
    if (!hitsOwner(new Point(area.Left + area.Width / 2, area.Top + area.Height / 2))) return false;
    if (area.Width == 1 && area.Height == 1) return true;
    return hitsOwner(area.Location) && hitsOwner(new Point(area.Right - 1, area.Top)) &&
      hitsOwner(new Point(area.Left, area.Bottom - 1)) && hitsOwner(new Point(area.Right - 1, area.Bottom - 1));
  }

  private static Rectangle ToRectangle(NativeWallpaperWindows.Rect rect) =>
    Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
  private static bool IsCloaked(IntPtr hwnd) => NativeWallpaperWindows.DwmGetWindowAttribute(hwnd, 14, out var flags, sizeof(int)) == 0 && flags != 0;

  private static bool IsOfficialMainWindow(IntPtr hwnd, uint pid)
  {
    if (NativeWallpaperWindows.GetWindow(hwnd, 4) != IntPtr.Zero) return false;
    var className = new StringBuilder(80);
    if (GetClassName(hwnd, className, className.Capacity) == 0 ||
        !className.ToString().StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)) return false;
    using var process = OpenProcess(0x1000, false, pid);
    if (process.IsInvalid) return false;
    var buffer = new StringBuilder(2048);
    int size = buffer.Capacity;
    return QueryFullProcessImageName(process, 0, buffer, ref size) && NativeWallpaperTarget.IsOfficialPath(buffer.ToString());
  }

  [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint process);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(
    SafeProcessHandle process, int flags, StringBuilder path, ref int length);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(
    IntPtr hwnd, StringBuilder buffer, int capacity);
  [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
  [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetExtendedStyle(IntPtr hwnd, int index);
  private delegate bool WindowVisitor(IntPtr hwnd, IntPtr parameter);
  [StructLayout(LayoutKind.Sequential)]
  private struct GuiThreadInfo
  {
    internal uint Size, Flags;
    internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
    internal NativeWallpaperWindows.Rect CaretRect;
  }
  [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
  [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor callback, IntPtr parameter);
  [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flag);
  [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeWallpaperWindows.Rect rect);
  [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int GetFrameBounds(IntPtr hwnd, uint attribute, out NativeWallpaperWindows.Rect result, int length);
  [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
  [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr window, IntPtr region);
  [DllImport("gdi32.dll")] private static extern bool RectInRegion(IntPtr region, ref NativeWallpaperWindows.Rect rect);
  [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
}
