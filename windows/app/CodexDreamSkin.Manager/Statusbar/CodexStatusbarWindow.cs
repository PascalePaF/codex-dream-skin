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

/// <summary>Passive owned Win32 window. All pixels and input underneath belong to the official app.</summary>
internal sealed class CodexStatusbarWindow : Form
{
  private string _label = "";
  private IntPtr _target;
  private uint _dpi;
  private Size _textSize;
  private Font? _ownedFont;

  public CodexStatusbarWindow()
  {
    AutoScaleMode = AutoScaleMode.None;
    StartPosition = FormStartPosition.Manual;
    FormBorderStyle = FormBorderStyle.None;
    ShowInTaskbar = false;
    BackColor = Color.FromArgb(28, 36, 42);
    ForeColor = Color.FromArgb(237, 244, 245);
    Opacity = 0.94;
    SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
  }

  protected override bool ShowWithoutActivation => true;
  protected override CreateParams CreateParams
  {
    get
    {
      var result = base.CreateParams;
      result.ExStyle |= 0x08000000 | 0x80 | 0x20 | 0x80000; // NOACTIVATE, TOOLWINDOW, TRANSPARENT, LAYERED
      return result;
    }
  }

  public void Present(StatusbarWindowTarget target, string text, bool atTop)
  {
    if (NativeWallpaperWindows.GetForegroundWindow() != target.Handle || text.Length == 0)
    { if (Visible) Hide(); return; }
    bool changed = _label != text || target.Dpi != _dpi;
    if (changed)
    {
      _label = text;
      if (target.Dpi != _dpi)
      {
        _dpi = target.Dpi;
        var old = _ownedFont;
        _ownedFont = new Font("Segoe UI", Math.Max(10, 12 * Math.Max(96, _dpi) / 96f), FontStyle.Regular, GraphicsUnit.Pixel);
        Font = _ownedFont;
        old?.Dispose();
      }
      _textSize = TextRenderer.MeasureText(_label, Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }
    var scale = Math.Max(96, _dpi) / 96d;
    int pad = (int)Math.Round(9 * scale);
    int width = Math.Min(target.Bounds.Width - 2 * pad, _textSize.Width + 2 * pad);
    int height = _textSize.Height + (int)Math.Round(6 * scale);
    var left = target.Bounds.Left + (target.Bounds.Width - width) / 2;
    var top = atTop ? target.Bounds.Top + (int)Math.Round(7 * scale) :
      target.Bounds.Bottom - height - (int)Math.Round(2 * scale);
    var bounds = new Rectangle(left, top, width, height);
    if (Bounds != bounds) Bounds = bounds;
    if (_target != target.Handle) { Hide(); _target = target.Handle; }
    if (!Visible) Show(new TargetOwner(target.Handle));
    if (changed) Invalidate();
  }

  protected override void OnPaint(PaintEventArgs e)
  {
    var rect = ClientRectangle;
    rect.Inflate(-4, 0);
    TextRenderer.DrawText(e.Graphics, _label, Font, rect, ForeColor,
      TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter |
      TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
  }

  protected override void WndProc(ref Message message)
  {
    if (message.Msg == 0x84) { message.Result = new IntPtr(-1); return; } // WM_NCHITTEST → HTTRANSPARENT
    base.WndProc(ref message);
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing) { _ownedFont?.Dispose(); _ownedFont = null; }
    base.Dispose(disposing);
  }

  private sealed record TargetOwner(IntPtr Handle) : IWin32Window;
}
