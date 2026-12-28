using System.Runtime.InteropServices;

namespace CodexDreamSkin.Manager;

/// <summary>Two non-activating input targets. The official toolbar receives clicks everywhere else.</summary>
internal sealed class CodexStatusbarWindow : NonActivatingStatusbarForm, IMessageFilter
{
  private readonly System.Windows.Forms.Timer _outsideClicks = new() { Interval = 28 };
  private readonly StatusbarDetailsWindow _details;
  private StatusbarType? _type;
  private StatusbarPalette _palette = StatusbarPalette.Dark;
  private StatusbarDashboard? _data;
  private StatusbarPills _pills;
  private Rectangle _slot;
  private StatusbarWindowTarget _target;
  private StatusbarChip? _hover, _pressed, _open;
  private int _held;
  private nint _foreground;
  private nint _registeredHandle;
  private bool _observingMouse;
  private Bitmap? _surface, _staging;
  private nint _surfaceDc;
  private bool _retryFrame;
  private bool _transparentBackground;

  public CodexStatusbarWindow()
  {
    AccessibleName = "Codex 会话指标";
    AccessibleRole = AccessibleRole.ToolBar;
    _details = new StatusbarDetailsWindow(Dismiss);
    _outsideClicks.Tick += WatchOutsideClick;
  }

  protected override CreateParams CreateParams
  {
    get { var p = base.CreateParams; p.ExStyle |= 0x80000; return p; } // WS_EX_LAYERED, deliberately not topmost.
  }

  public void Present(StatusbarWindowTarget target, Rectangle availableSlot, StatusbarDashboard dashboard,
    bool transparentBackground = false, StatusbarPalette? knownPalette = null)
  {
    bool sameOwner = _target.Handle == target.Handle && _target.ProcessId == target.ProcessId;
    if (!sameOwner && Visible) Hide();
    var slot = Rectangle.Intersect(availableSlot, target.Bounds);
    bool dpiChanged = _type == null || _target.Dpi != target.Dpi;
    var type = dpiChanged ? new StatusbarType(target.Dpi) : _type!;
    try
    {
      var next = !dpiChanged && _slot == slot && _pills.SpeedText == dashboard.SpeedValue &&
        _pills.CacheText == dashboard.CachedInputValue ? _pills : StatusbarPills.Arrange(slot, type, dashboard);
      if (!next.Available || !StatusbarForeground.CanRemainAttached(target, next.Bounds)) { if (Visible) Hide(); return; }
      // Only show on a verified surface. Windows above the editor (including an IME)
      // stay above the strip even when the editor itself is reactivated.
      if (!StatusbarForeground.CanPresent(target, next.Bounds))
      {
        if (Visible) Hide();
        return;
      }
      var palette = knownPalette ?? StatusbarPalette.ForWindow(target.Handle);
      if (dpiChanged) Dismiss(false);
      bool changed = dpiChanged || _surface == null || _pills.Speed != next.Speed || _pills.Cache != next.Cache ||
        _pills.SpeedText != next.SpeedText || _pills.CacheText != next.CacheText || _pills.IconSize != next.IconSize ||
        _palette != palette || _transparentBackground != transparentBackground;
      if (!IsHandleCreated) Bounds = next.Bounds;
      if ((changed || _retryFrame || !Visible || _pills.Bounds != next.Bounds) &&
          !SubmitFrame(next, type, palette, dashboard, transparentBackground, changed || _retryFrame))
      {
        if (Visible && !slot.Contains(_pills.Bounds)) Hide();
        return;
      }
      if (dpiChanged) { _type?.Dispose(); _type = type; }
      if (_data?.ReadoutSummary != dashboard.ReadoutSummary)
        AccessibleDescription = dashboard.ReadoutSummary;
      _target = target; _slot = slot; _data = dashboard; _pills = next; _palette = palette;
      _transparentBackground = transparentBackground;
      // UpdateLayeredWindow moves/resizes the HWND directly. Synchronize WinForms without issuing a second native resize.
      if (Bounds != next.Bounds) UpdateBounds();
      if (!Visible) ShowDetached(target.Handle);
      if (!PlaceAbove(target.Handle)) { Hide(); return; }
      if (_open.HasValue) UpdateDetails();
    }
    finally { if (dpiChanged && !ReferenceEquals(type, _type)) type.Dispose(); }
  }

  internal void ShowDetached(nint target)
  {
    Show();
    if (Visible) RegisterStrip(target);
  }

  private void RegisterStrip(nint target)
  {
    if (_registeredHandle != 0) StatusbarForeground.Associate(_registeredHandle, 0);
    _registeredHandle = target == 0 ? 0 : Handle;
    if (_registeredHandle != 0) StatusbarForeground.Associate(_registeredHandle, target);
  }

  protected override void OnHandleDestroyed(EventArgs e)
  {
    RegisterStrip(0);
    base.OnHandleDestroyed(e);
  }

  private bool PlaceAbove(nint target)
  {
    if (_registeredHandle != Handle) RegisterStrip(target);
    nint previous = NativeWallpaperWindows.GetWindow(target, 3); // GW_HWNDPREV
    if (previous == Handle) return true;
    const long topmost = 8;
    if ((NativeWallpaperWindows.GetWindowLongPtr(target, -20).ToInt64() & topmost) != 0) return false;
    // Stay in the normal band. Never activate the strip or reposition another process.
    if (previous != 0 && (NativeWallpaperWindows.GetWindowLongPtr(previous, -20).ToInt64() & topmost) != 0)
      previous = 0;
    const uint orderOnly = 0x0001 | 0x0002 | 0x0010 | 0x0200;
    return NativeWallpaperWindows.SetWindowPos(Handle, previous, 0, 0, 0, 0, orderOnly);
  }

  internal StatusbarChip? ChipAt(Point point) =>
    _surface == null || !new Rectangle(Point.Empty, _surface.Size).Contains(point) || _surface.GetPixel(point.X, point.Y).A == 0 ? null :
    _pills.Speed.Contains(point) ? StatusbarChip.Session : _pills.Cache.Contains(point) ? StatusbarChip.Context : null;

  // Windows keeps the last complete premultiplied frame, including its transparent hit-test mask.
  // Submit position, size, text and both rounded shapes together. Changing a native HRGN first exposed a blank intermediate frame.
  private bool SubmitFrame(StatusbarPills next, StatusbarType type, StatusbarPalette palette, StatusbarDashboard data,
    bool transparentBackground, bool redraw)
  {
    var size = next.Bounds.Size;
    if (redraw)
    {
      if (_staging == null || _staging.Size != size)
      {
        _staging?.Dispose();
        _staging = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
      }
      StatusbarPillRenderer.Render(_staging, next, type, palette, data.CachedInputPercent, transparentBackground,
        _hover, _open, nativeHitSurface: true);
    }
    if (_surfaceDc == 0) _surfaceDc = CreateCompatibleDC(0);
    _retryFrame = true;
    if (_surfaceDc == 0) return false;
    nint bitmap = (redraw ? _staging! : _surface!).GetHbitmap(Color.FromArgb(0));
    nint previous = SelectObject(_surfaceDc, bitmap);
    try
    {
      if (previous == 0 || previous == -1) return false;
      var location = next.Bounds.Location;
      var origin = Point.Empty;
      var blend = new AlphaBlend { Constant = 255, Format = 1 }; // AC_SRC_OVER, AC_SRC_ALPHA.
      _retryFrame = !UpdateLayeredWindow(Handle, 0, ref location, ref size, _surfaceDc, ref origin, 0, ref blend, 2);
      if (!_retryFrame && redraw) (_surface, _staging) = (_staging, _surface);
      return !_retryFrame;
    }
    finally
    {
      if (previous != 0 && previous != -1) SelectObject(_surfaceDc, previous);
      DeleteObject(bitmap);
    }
  }

  protected override void OnPaintBackground(PaintEventArgs e) { }
  protected override void OnPaint(PaintEventArgs e)
  {
    if (_surface != null) e.Graphics.DrawImageUnscaled(_surface, Point.Empty);
  }

  private void RepaintReadings()
  {
    if (Visible && !Disposing && !_transparentBackground && _type != null && _data != null)
      SubmitFrame(_pills, _type, _palette, _data, false, true);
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
    Cursor = chip.HasValue ? Cursors.Hand : Cursors.Default;
    RepaintReadings();
  }

  protected override void OnMouseDown(MouseEventArgs e)
  {
    base.OnMouseDown(e);
    if (e.Button == MouseButtons.Left) _pressed = ChipAt(e.Location);
  }

  protected override void OnMouseUp(MouseEventArgs e)
  {
    base.OnMouseUp(e);
    if (e.Button != MouseButtons.Left) return;
    var pressed = _pressed;
    _pressed = null;
    // A live rate may move the boundary while the pointer is down.
    if (pressed is { } chip && ChipAt(e.Location) == chip) Toggle(chip);
  }

  private void Toggle(StatusbarChip chip)
  {
    if (_open == chip) { Dismiss(); return; }
    if (!Visible || !StatusbarForeground.CanPresent(_target, _pills.Bounds)) return;
    if (!_open.HasValue)
    {
      _foreground = NativeWallpaperWindows.GetForegroundWindow();
      _observingMouse = ChangeMouseSubscription(true);
      ReadDismissButtons(_observingMouse, out _held);
      System.Windows.Forms.Application.AddMessageFilter(this);
      System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage += ObserveDispatcher;
      _outsideClicks.Start();
    }
    _open = chip;
    UpdateDetails();
    RepaintReadings();
  }

  private void UpdateDetails()
  {
    if (_open is not { } chip || _data == null || _type == null) return;
    var entry = ScreenChipBounds(chip);
    var area = Rectangle.Intersect(_target.Bounds, Screen.FromRectangle(entry).WorkingArea);
    if (!_details.Display(this, _target, entry, area, chip, _data, _type, _palette)) Dismiss();
  }

  private Rectangle ScreenChipBounds(StatusbarChip chip)
  {
    var bounds = _pills.Chip(chip);
    bounds.Offset(_pills.Bounds.Location);
    return bounds;
  }

  internal void DismissConversationDetails() => Dismiss();

  private void Dismiss() => Dismiss(true);

  private void Dismiss(bool repaint)
  {
    if (!_open.HasValue) return;
    _open = null;
    _outsideClicks.Stop();
    if (_observingMouse) { ChangeMouseSubscription(false); _observingMouse = false; }
    System.Windows.Forms.Application.RemoveMessageFilter(this);
    System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage -= ObserveDispatcher;
    _details.Hide();
    if (repaint) RepaintReadings();
  }

  // The local message pumps deliver even very quick clicks over other manager controls. Always pass the original message on.
  bool IMessageFilter.PreFilterMessage(ref Message message)
  {
    ObserveMessage(message.HWnd, message.Msg, message.WParam);
    return false;
  }

  private void ObserveDispatcher(ref System.Windows.Interop.MSG message, ref bool handled) =>
    ObserveMessage(message.hwnd, message.message, message.wParam);

  private void ObserveMessage(nint window, int message, nint key)
  {
    if (!_open.HasValue) return;
    if ((message is 0x100 or 0x104) && key == 0x1b) Dismiss();
    else if ((message is 0x201 or 0x204 or 0x207 or 0x20b or 0xa1 or 0xa4 or 0xa7 or 0xab or 0x0246) &&
             window != Handle && window != _details.Handle) Dismiss();
  }

  // No keyboard device is registered. Sample Escape while open; mouse polling is needed only if another component owns raw mouse input.
  private static readonly int[] DismissButtons = [0x01, 0x02, 0x04, 0x05, 0x06, 0x1b];
  private const int EscapeMask = 1 << 5;

  private static int ReadDismissButtons(bool escapeOnly, out int held)
  {
    held = 0;
    int pressed = 0;
    for (int i = escapeOnly ? DismissButtons.Length - 1 : 0; i < DismissButtons.Length; i++)
    {
      short state = GetAsyncKeyState(DismissButtons[i]);
      if (state < 0) held |= 1 << i;
      if ((state & 1) != 0) pressed |= 1 << i;
    }
    return pressed;
  }

  private void WatchOutsideClick(object? sender, EventArgs e)
  {
    if (!_open.HasValue) return;
    var foreground = NativeWallpaperWindows.GetForegroundWindow();
    if (foreground != _foreground) { Dismiss(); return; }
    int pressed = ReadDismissButtons(_observingMouse, out int held) | (held & ~_held);
    _held = held;
    if (pressed == 0) return;
    if ((pressed & EscapeMask) != 0) { Dismiss(); return; }
    DismissIfOutside(Cursor.Position);
  }

  private void DismissIfOutside(Point point)
  {
    var underPointer = WindowFromPoint(point);
    if (underPointer != Handle && underPointer != _details.Handle) Dismiss();
  }

  private bool ChangeMouseSubscription(bool start)
  {
    uint itemSize = (uint)Marshal.SizeOf<RawDevice>();
    uint count = 8;
    var devices = new RawDevice[count];
    uint read = GetRegisteredRawInputDevices(devices, ref count, itemSize);
    if (read == uint.MaxValue && count > devices.Length && count <= 256)
    {
      devices = new RawDevice[count];
      read = GetRegisteredRawInputDevices(devices, ref count, itemSize);
    }
    if (read == uint.MaxValue) return false;
    var existing = devices.Take((int)read).FirstOrDefault(device => device.Page == 1 && device.Usage == 2);
    if (start ? existing.Usage == 2 : existing.Target != Handle) return false;
    // Register mouse input notifications only for the flyout lifetime. Leave ordinary messages and every existing registration intact.
    var mouse = new RawDevice { Page = 1, Usage = 2, Flags = start ? 0x100u : 1u, Target = start ? Handle : 0 };
    return RegisterRawInputDevices(ref mouse, 1, itemSize);
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct RawDevice { public ushort Page, Usage; public uint Flags; public nint Target; }

  [StructLayout(LayoutKind.Sequential)]
  private struct MousePacket
  {
    public uint Type, Size;
    public nint Device, Source;
    public uint FlagsAndPadding, ButtonFlagsAndData, RawButtons;
    public int X, Y;
    public uint Extra;
  }

  private static readonly uint HeaderSize = (uint)(8 + 2 * IntPtr.Size);
  private static readonly uint MousePacketSize = (uint)Marshal.SizeOf<MousePacket>();

  protected override void OnVisibleChanged(EventArgs e)
  {
    base.OnVisibleChanged(e);
    if (!Visible) { RegisterStrip(0); _hover = null; _pressed = null; Dismiss(); }
  }

  protected override void WndProc(ref Message message)
  {
    if (message.Msg == 0x14) { message.Result = 1; return; } // A retained surface never needs WM_ERASEBKGND.
    if (message.Msg == 0xff && _open.HasValue && _observingMouse)
    {
      uint size = MousePacketSize;
      if (GetRawInputData(message.LParam, 0x10000003, out var mouse, ref size, HeaderSize) == MousePacketSize &&
          mouse.Type == 0 && (mouse.ButtonFlagsAndData & 0x155) != 0) // Only button-down edges, never movement or scroll.
      {
        uint at = GetMessagePos();
        DismissIfOutside(new Point((short)at, (short)(at >> 16)));
      }
    }
    if (message.Msg == 0x84 && IsHandleCreated)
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
    private readonly AccessibleObject[] _children = [new ChipAccessible(view, StatusbarChip.Session), new ChipAccessible(view, StatusbarChip.Context)];
    public override int GetChildCount() => view.Visible ? 2 : 0;
    public override AccessibleObject? GetChild(int index) => index >= 0 && index < GetChildCount() ? _children[index] : null;
  }

  private sealed class ChipAccessible(CodexStatusbarWindow view, StatusbarChip chip) : AccessibleObject
  {
    public override AccessibleRole Role => AccessibleRole.PushButton;
    public override AccessibleObject? Parent => view.AccessibilityObject;
    public override string? Name
    {
      get => chip == StatusbarChip.Session ? "输出速度 " + view._data?.SpeedValue : "上下文窗口，最近可测请求的输入缓存命中率 " + view._data?.CachedInputValue;
      set { }
    }
    public override string? Description => (chip == StatusbarChip.Session ? "打开会话统计" : "打开上下文与缓存详情") +
      "，" + view._data?.SourceLabel;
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
      Dismiss(false);
      _outsideClicks.Dispose();
      _details.Dispose();
      _type?.Dispose();
      _surface?.Dispose();
      _surface = null;
      _staging?.Dispose();
      _staging = null;
      if (_surfaceDc != 0) { DeleteDC(_surfaceDc); _surfaceDc = 0; }
    }
    base.Dispose(disposing);
  }

  [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
  [StructLayout(LayoutKind.Sequential, Pack = 1)]
  private struct AlphaBlend { public byte Operation, Flags, Constant, Format; }
  [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(nint window, nint screen, ref Point position, ref Size size,
    nint source, ref Point origin, uint colorKey, ref AlphaBlend blend, uint flags);
  [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint source);
  [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint item);
  [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint item);
  [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
  [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point position);
  [DllImport("user32.dll")] private static extern uint GetMessagePos();
  [DllImport("user32.dll")] private static extern bool RegisterRawInputDevices(ref RawDevice mouse, uint count, uint size);
  [DllImport("user32.dll")] private static extern uint GetRegisteredRawInputDevices([Out] RawDevice[] devices, ref uint count, uint size);
  [DllImport("user32.dll")] private static extern uint GetRawInputData(nint raw, uint command, out MousePacket packet, ref uint size, uint headerSize);
}
