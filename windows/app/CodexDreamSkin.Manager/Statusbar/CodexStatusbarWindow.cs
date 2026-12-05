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
  private StatusbarChip? _hover, _open;
  private int _held;
  private nint _foreground;
  private bool _observingMouse;

  public CodexStatusbarWindow()
  {
    AccessibleName = "Codex 会话指标";
    AccessibleRole = AccessibleRole.ToolBar;
    _details = new StatusbarDetailsWindow(Dismiss);
    _outsideClicks.Tick += WatchOutsideClick;
  }

  public void Present(StatusbarWindowTarget target, Rectangle availableSlot, StatusbarDashboard dashboard)
  {
    if (_target.Handle != target.Handle && Visible) Hide();
    bool dpiChanged = _type == null || _target.Dpi != target.Dpi;
    if (dpiChanged)
    {
      Dismiss();
      _type?.Dispose();
      _type = new StatusbarType(target.Dpi);
    }
    var slot = Rectangle.Intersect(availableSlot, target.Bounds);
    var next = !dpiChanged && _slot == slot && _pills.SpeedText == dashboard.SpeedValue &&
      _pills.CacheText == dashboard.CachedInputValue ? _pills : StatusbarPills.Arrange(slot, _type!, dashboard);
    if (!next.Available || !StatusbarForeground.CanPresent(target, next.Bounds)) { Hide(); return; }
    var palette = StatusbarPalette.ForWindow(target.Handle);
    bool chipChanged = _pills != next || _palette != palette;
    bool reshape = dpiChanged || Region == null || _pills.Speed != next.Speed || _pills.Cache != next.Cache;
    _target = target; _slot = slot; _data = dashboard; _pills = next; _palette = palette;
    if (BackColor != palette.SpeedFill) BackColor = palette.SpeedFill;
    if (Bounds != next.Bounds) Bounds = next.Bounds;
    if (reshape)
    {
      using var speed = StatusbarDraw.Capsule(next.Speed);
      using var cache = StatusbarDraw.Capsule(next.Cache);
      var shape = new Region(speed);
      shape.Union(cache);
      Region = shape;
    }
    if (!Visible) Show(new TargetOwner(target.Handle));
    if (chipChanged) Invalidate();
    if (_open.HasValue) UpdateDetails();
  }

  internal StatusbarChip? ChipAt(Point point) =>
    !ClientRectangle.Contains(point) || Region?.IsVisible(point) != true ? null :
    _pills.Speed.Contains(point) ? StatusbarChip.Session : _pills.Cache.Contains(point) ? StatusbarChip.Context : null;

  protected override void OnPaint(PaintEventArgs e)
  {
    if (_type == null || _data == null || !_pills.Available) return;
    var g = e.Graphics;
    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
    StatusbarDraw.PaintChip(g, _pills.Speed, StatusbarChip.Session, _pills.SpeedText, _pills.Padding, _pills.Icons,
      _open == StatusbarChip.Session || _hover == StatusbarChip.Session, _type, _palette, null);
    StatusbarDraw.PaintChip(g, _pills.Cache, StatusbarChip.Context, _pills.CacheText, _pills.Padding, _pills.Icons,
      _open == StatusbarChip.Context || _hover == StatusbarChip.Context, _type, _palette, _data.CachedInputPercent);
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
    Invalidate();
  }

  protected override void OnMouseUp(MouseEventArgs e)
  {
    base.OnMouseUp(e);
    if (e.Button == MouseButtons.Left && ChipAt(e.Location) is { } chip) Toggle(chip);
  }

  private void Toggle(StatusbarChip chip)
  {
    if (_open == chip) { Dismiss(); return; }
    if (!Visible || !StatusbarForeground.CanPresent(_target, Bounds)) return;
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
    Invalidate();
  }

  private void UpdateDetails()
  {
    if (_open is not { } chip || _data == null || _type == null) return;
    var entry = ScreenChipBounds(chip);
    var area = Rectangle.Intersect(_target.Bounds, Screen.FromRectangle(entry).WorkingArea);
    if (!_details.Display(this, _target, entry, area, chip, _data, _type, _palette)) Dismiss();
  }

  private Rectangle ScreenChipBounds(StatusbarChip chip) => RectangleToScreen(_pills.Chip(chip));

  internal void DismissConversationDetails() => Dismiss();

  private void Dismiss()
  {
    if (!_open.HasValue) return;
    _open = null;
    _outsideClicks.Stop();
    if (_observingMouse) { ChangeMouseSubscription(false); _observingMouse = false; }
    System.Windows.Forms.Application.RemoveMessageFilter(this);
    System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage -= ObserveDispatcher;
    _details.Hide();
    Invalidate();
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
    if (!Visible) { _hover = null; Dismiss(); }
  }

  protected override void WndProc(ref Message message)
  {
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
      get => chip == StatusbarChip.Session ? "输出速度 " + view._data?.SpeedValue : "上下文窗口，缓存命中 " + view._data?.CachedInputValue;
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
      Dismiss();
      _outsideClicks.Dispose();
      _details.Dispose();
      _type?.Dispose();
    }
    base.Dispose(disposing);
  }

  [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
  [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point position);
  [DllImport("user32.dll")] private static extern uint GetMessagePos();
  [DllImport("user32.dll")] private static extern bool RegisterRawInputDevices(ref RawDevice mouse, uint count, uint size);
  [DllImport("user32.dll")] private static extern uint GetRegisteredRawInputDevices([Out] RawDevice[] devices, ref uint count, uint size);
  [DllImport("user32.dll")] private static extern uint GetRawInputData(nint raw, uint command, out MousePacket packet, ref uint size, uint headerSize);
  private sealed record TargetOwner(IntPtr Handle) : IWin32Window;
}
