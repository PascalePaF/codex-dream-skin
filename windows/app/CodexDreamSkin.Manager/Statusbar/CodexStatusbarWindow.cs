using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodexDreamSkin.Manager;

internal readonly record struct StatusbarWindowTarget(IntPtr Handle, Rectangle Bounds, uint Dpi);

internal sealed class StatusbarForeground
{
  private IntPtr _previous;
  private uint _process;
  private bool _official;

  public StatusbarWindowTarget? Current()
  {
    var handle = NativeWallpaperWindows.GetForegroundWindow();
    if (handle == IntPtr.Zero || NativeWallpaperWindows.GetWindowThreadProcessId(handle, out var process) == 0) return null;
    if (handle != _previous || process != _process)
    {
      _previous = handle;
      _process = process;
      _official = IsOfficialMainWindow(handle, process);
    }
    if (!_official || !NativeWallpaperWindows.IsWindowVisible(handle) || NativeWallpaperWindows.IsIconic(handle) ||
        !NativeWallpaperWindows.GetClientRect(handle, out var rect)) return null;
    var point = Point.Empty;
    if (rect.Right < 160 || rect.Bottom < 120 || !NativeWallpaperWindows.ClientToScreen(handle, ref point)) return null;
    return new(handle, new Rectangle(point.X, point.Y, rect.Right, rect.Bottom), NativeWallpaperWindows.GetDpiForWindow(handle));
  }

  private static bool IsOfficialMainWindow(IntPtr hwnd, uint pid)
  {
    if (NativeWallpaperWindows.GetWindow(hwnd, 4) != IntPtr.Zero) return false; // GW_OWNER
    var className = new StringBuilder(80);
    if (GetClassName(hwnd, className, className.Capacity) == 0 ||
        !className.ToString().StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)) return false;
    using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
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
}

/// <summary>Two non-activating input targets. The rest of the toolbar stays in the official window.</summary>
internal sealed class CodexStatusbarWindow : NonActivatingStatusbarForm
{
  private readonly System.Windows.Forms.Timer _proximity = new() { Interval = 120 };
  private readonly StatusbarDetailsWindow _details;
  private StatusbarType? _type;
  private StatusbarPalette _palette = StatusbarPalette.Dark;
  private StatusbarDashboard? _data;
  private StatusbarPills _pills;
  private StatusbarWindowTarget _target;
  private StatusbarChip? _hover, _open, _suppressHover;
  private long _hoverSince, _outsideSince;
  private bool _pinned;

  public CodexStatusbarWindow()
  {
    AccessibleName = "Codex 会话指标";
    AccessibleRole = AccessibleRole.ToolBar;
    _details = new StatusbarDetailsWindow(Dismiss);
    _proximity.Tick += WatchPointer;
  }

  public void Present(StatusbarWindowTarget target, Rectangle availableSlot, StatusbarDashboard dashboard)
  {
    if (target.Handle == IntPtr.Zero || NativeWallpaperWindows.GetForegroundWindow() != target.Handle)
    { Hide(); return; }
    if (_target.Handle != target.Handle && Visible) Hide();
    bool dpiChanged = _type == null || _target.Dpi != target.Dpi;
    if (dpiChanged)
    {
      Dismiss();
      _type?.Dispose();
      _type = new StatusbarType(target.Dpi);
    }
    var next = StatusbarPills.Arrange(Rectangle.Intersect(availableSlot, target.Bounds), _type!, dashboard);
    if (!next.Available) { Hide(); return; }
    var palette = StatusbarPalette.ForWindow(target.Handle);
    bool chipChanged = _pills != next || _palette != palette || _data?.ContextPercent != dashboard.ContextPercent;
    bool reshape = dpiChanged || Region == null || _pills.Context != next.Context || _pills.Session != next.Session;
    _target = target; _data = dashboard; _pills = next; _palette = palette;
    if (Bounds != next.Bounds) Bounds = next.Bounds;
    if (reshape)
    {
      using var context = StatusbarDraw.Capsule(next.Context);
      using var session = StatusbarDraw.Capsule(next.Session);
      var shape = new Region(context);
      shape.Union(session);
      Region = shape; // A real window region also routes gap/corner clicks to other processes.
    }
    if (!Visible) Show(new TargetOwner(target.Handle));
    if (chipChanged) Invalidate();
    if (_open.HasValue) UpdateDetails();
  }

  internal StatusbarChip? ChipAt(Point point) =>
    !ClientRectangle.Contains(point) || Region?.IsVisible(point) != true ? null :
    _pills.Context.Contains(point) ? StatusbarChip.Context : _pills.Session.Contains(point) ? StatusbarChip.Session : null;

  protected override void OnPaint(PaintEventArgs e)
  {
    if (_type == null || _data == null || !_pills.Available) return;
    var g = e.Graphics;
    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
    StatusbarDraw.PaintChip(g, _pills.Context, StatusbarChip.Context, _pills.ContextText, _pills.Icons,
      _data.ContextPercent, _open == StatusbarChip.Context || _hover == StatusbarChip.Context, _type, _palette);
    StatusbarDraw.PaintChip(g, _pills.Session, StatusbarChip.Session, _pills.SessionText, _pills.Icons,
      null, _open == StatusbarChip.Session || _hover == StatusbarChip.Session, _type, _palette);
  }

  protected override void OnMouseMove(MouseEventArgs e)
  {
    base.OnMouseMove(e);
    SetHover(ChipAt(e.Location));
  }

  protected override void OnMouseLeave(EventArgs e)
  {
    base.OnMouseLeave(e);
    SetHover(null);
  }

  private void SetHover(StatusbarChip? chip)
  {
    if (_hover == chip) return;
    _hover = chip;
    _hoverSince = Environment.TickCount64;
    _suppressHover = null;
    Cursor = chip.HasValue ? Cursors.Hand : Cursors.Default;
    if (chip.HasValue) _proximity.Start();
    else if (_open == null) _proximity.Stop();
    Invalidate();
  }

  protected override void OnMouseUp(MouseEventArgs e)
  {
    base.OnMouseUp(e);
    if (e.Button == MouseButtons.Left && ChipAt(e.Location) is { } chip) Toggle(chip);
  }

  private void Toggle(StatusbarChip chip)
  {
    if (_open == chip && _pinned) { Dismiss(); return; }
    _pinned = true;
    Open(chip);
  }

  private void Open(StatusbarChip chip)
  {
    if (!Visible || NativeWallpaperWindows.GetForegroundWindow() != _target.Handle) return;
    _open = chip;
    _outsideSince = 0;
    _proximity.Start();
    UpdateDetails();
    Invalidate();
  }

  private void UpdateDetails()
  {
    if (_open is not { } chip || _data == null || _type == null) return;
    var entry = ScreenChipBounds(chip);
    var area = Rectangle.Intersect(_target.Bounds, Screen.FromRectangle(entry).WorkingArea);
    if (!_details.Display(this, entry, area, chip, _data, _type, _palette)) Dismiss();
  }

  private Rectangle ScreenChipBounds(StatusbarChip chip) => RectangleToScreen(_pills.Chip(chip));

  private void Dismiss()
  {
    _details.Hide();
    _open = null; _pinned = false; _outsideSince = 0;
    _suppressHover = _hover;
    if (_hover == null || !Visible) _proximity.Stop();
    Invalidate();
  }

  private void WatchPointer(object? sender, EventArgs e)
  {
    if (!Visible || NativeWallpaperWindows.GetForegroundWindow() != _target.Handle) { Hide(); return; }
    var pos = Cursor.Position;
    var chip = ChipAt(PointToClient(pos));
    SetHover(chip);
    var now = Environment.TickCount64;
    if (chip is { } key)
    {
      _outsideSince = 0;
      if (_suppressHover != key && _open != key && !_pinned && now - _hoverSince >= 440) Open(key);
      return;
    }
    if (!_details.Visible) { _proximity.Stop(); return; }
    if (_details.Bounds.Contains(pos)) { _outsideSince = 0; return; }
    if (_outsideSince == 0) _outsideSince = now;
    if (Control.MouseButtons != MouseButtons.None || now - _outsideSince >= (_pinned ? 800 : 440)) Dismiss();
  }

  protected override void OnVisibleChanged(EventArgs e)
  {
    base.OnVisibleChanged(e);
    if (!Visible && _details != null && !_details.IsDisposed)
    {
      _hover = null;
      Dismiss();
      _proximity.Stop();
    }
  }

  protected override void WndProc(ref Message message)
  {
    if (message.Msg == 0x84 && IsHandleCreated) // WM_NCHITTEST on the visible shapes
    {
      long raw = message.LParam.ToInt64();
      var pos = PointToClient(new Point((short)raw, (short)(raw >> 16)));
      message.Result = new IntPtr(ChipAt(pos).HasValue ? 1 : -1); // HTCLIENT or HTTRANSPARENT
      return;
    }
    base.WndProc(ref message);
  }

  protected override AccessibleObject CreateAccessibilityInstance() => new ChipToolbarAccessible(this);

  private sealed class ChipToolbarAccessible(CodexStatusbarWindow view) : ControlAccessibleObject(view)
  {
    private readonly AccessibleObject[] _children = [new ChipAccessible(view, StatusbarChip.Context), new ChipAccessible(view, StatusbarChip.Session)];
    public override int GetChildCount() => view.Visible ? 2 : 0;
    public override AccessibleObject? GetChild(int index) => index >= 0 && index < GetChildCount() ? _children[index] : null;
  }

  private sealed class ChipAccessible(CodexStatusbarWindow view, StatusbarChip chip) : AccessibleObject
  {
    public override AccessibleRole Role => AccessibleRole.PushButton;
    public override AccessibleObject? Parent => view.AccessibilityObject;
    public override string? Name
    {
      get => chip == StatusbarChip.Context ? "上下文窗口 " + view._data?.ContextValue : "会话统计 " + view._data?.SpeedValue;
      set { }
    }
    public override string? Description => view._data?.SourceLabel;
    public override string? DefaultAction => "展开或收起详情";
    public override Rectangle Bounds => view.ScreenChipBounds(chip);
    public override AccessibleStates State => view._open == chip ? AccessibleStates.Expanded : AccessibleStates.Collapsed;
    public override void DoDefaultAction()
    {
      if (view.IsHandleCreated && !view.IsDisposed) view.BeginInvoke(new Action(() => view.Toggle(chip)));
    }
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing)
    {
      _proximity.Stop(); _proximity.Dispose();
      _details.Dispose();
      _type?.Dispose();
    }
    base.Dispose(disposing);
  }

  private sealed record TargetOwner(IntPtr Handle) : IWin32Window;
}
