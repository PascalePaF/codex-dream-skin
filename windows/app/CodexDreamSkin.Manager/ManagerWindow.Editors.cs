using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Screen = System.Windows.Forms.Screen;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  internal const double EditorWidth = 320;
  internal const double PlaylistExtent = 284;
  private Window? _editorWindow;
  private bool _editorsAttached, _placingEditor;
  private Drawing.Point? _editorDragStart;
  private EditorOffset? _editorOffset;

  // Only an explicit move of the tool changes its anchor. Native positions
  // are screen pixels, but the offset belongs to the owner's logical layout.
  internal readonly record struct EditorOffset(double X, double Y)
  {
    internal static EditorOffset Capture(Drawing.Rectangle owner, Drawing.Point tool, double scale) =>
      new((tool.X - owner.Right) / scale, (tool.Y - owner.Top) / scale);

    internal Drawing.Point Resolve(Drawing.Rectangle owner, double scale) =>
      new(owner.Right + (int)Math.Round(X * scale), owner.Top + (int)Math.Round(Y * scale));
  }

  // Move the existing controls before the owner's first layout. Both keep
  // the same view model, history, scroll offsets and pending edits.
  private void AttachEditorPanels(object? sender, EventArgs args)
  {
    RootGrid.Children.Remove(EditorPanels);
    EditorPanels.DataContext = _viewModel;
    EditorPanels.Resources.MergedDictionaries.Add(RootGrid.Resources);
    _editorsAttached = true;
    DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateEditorWindow));
    ArrangePlaylistPane();
  }

  private Window CreateEditorWindow()
  {
    var tool = new Window
    {
      Owner = this, ShowInTaskbar = false, ShowActivated = false, Opacity = Opacity,
      WindowStartupLocation = WindowStartupLocation.Manual,
      FontFamily = FontFamily, FontSize = FontSize, UseLayoutRounding = true, SnapsToDevicePixels = true,
      Width = EditorWidth + 2, Height = ActualHeight, DataContext = _viewModel
    };
    _theme.Register(tool);
    ModernWindowChrome.Attach(tool, "壁纸工具", EditorPanels, resizable: false, showBrand: false);
    tool.SetResourceReference(ForegroundProperty, "TextBrush");
    tool.PreviewKeyDown += OnWindowPreviewKeyDown;
    tool.Closing += (_, args) =>
    {
      if (_disposed || _exitReady) return;
      args.Cancel = true;
      Dispatcher.BeginInvoke(new Action(() => SetAdvancedOpen(false)));
    };
    tool.Closed += (_, _) => _editorWindow = null;
    tool.SourceInitialized += (_, _) =>
      HwndSource.FromHwnd(new WindowInteropHelper(tool).Handle)?.AddHook(OnEditorMessage);
    tool.DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateEditorWindow));
    return tool;
  }

  private IntPtr OnEditorMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
  {
    if (message == 0x0231 && GetWindowRect(handle, out var start)) // WM_ENTERSIZEMOVE
      _editorDragStart = new Drawing.Point(start.Left, start.Top);
    else if (message == 0x0232 && _editorDragStart is { } origin) // WM_EXITSIZEMOVE
    {
      _editorDragStart = null;
      var owner = new WindowInteropHelper(this).Handle;
      if (_advancedOpen && owner != 0 && !NativeWallpaperWindows.IsIconic(owner) &&
          GetWindowRect(owner, out var rect) && GetWindowRect(handle, out var tool) &&
          (origin.X != tool.Left || origin.Y != tool.Top))
        _editorOffset = EditorOffset.Capture(Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom),
          new Drawing.Point(tool.Left, tool.Top), WindowScale(owner));
      UpdateEditorWindow();
    }
    return IntPtr.Zero;
  }

  private void OnEditorOwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => UpdateEditorWindow();
  private void FollowEditorOwner(object? sender, EventArgs args) => UpdateEditorWindow();

  internal static Drawing.Rectangle EditorBounds(Drawing.Rectangle owner, Drawing.Rectangle work,
    double scale, bool playlist, Drawing.Point? dragged = null)
  {
    var width = Math.Min(work.Width, (int)Math.Round((EditorWidth + (playlist ? PlaylistExtent : 0) + 2) * scale));
    var height = owner.Height;
    var x = dragged?.X ?? owner.Right + (int)Math.Round(6 * scale);
    var y = dragged?.Y ?? owner.Top;
    // Clamping the outside position pins the tool to the monitor for the
    // entire drag on a typical wide manager. Dock inside its right edge
    // instead, keeping the owner's caption accessible.
    if (dragged is null && x + width > work.Right && owner.Right > work.Left)
    {
      x = owner.Right - width;
      var inset = Math.Min(height - 1, (int)Math.Round(ModernWindowChrome.TitleBarHeight * scale));
      y += inset;
      height -= inset;
    }
    // A nearly full-height tool cannot follow a downward drag if we clamp
    // the *whole* rectangle. Intersect its vertical span with the work area
    // instead. Keep the title and a usable slice of the editor accessible
    // when the owner is almost entirely off screen. Calculate from the
    // owner on every move so no clipped height or offset becomes permanent.
    var minimum = Math.Min(Math.Min(height, work.Height), (int)Math.Ceiling(180 * scale));
    var top = Math.Clamp(y, work.Top, work.Bottom - minimum);
    var bottom = Math.Clamp(y + height, top + minimum, work.Bottom);
    return new(Math.Clamp(x, work.Left, work.Right - width), top, width, bottom - top);
  }

  private void UpdateEditorWindow()
  {
    if (!_editorsAttached || _disposed || _placingEditor || _exitReady) return;
    if (!_advancedOpen || _viewModel.IsSettingsPage || !IsVisible || WindowState == WindowState.Minimized)
    {
      if (!_advancedOpen) _editorOffset = null;
      if (_editorWindow?.IsVisible == true) _editorWindow.Hide();
      return;
    }
    var owner = new WindowInteropHelper(this).Handle;
    if (_editorDragStart is not null || owner == 0 || NativeWallpaperWindows.IsIconic(owner) ||
        !GetWindowRect(owner, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top) return;
    _placingEditor = true;
    try
    {
      var tool = _editorWindow ??= CreateEditorWindow();
      var handle = new WindowInteropHelper(tool).EnsureHandle();
      var bounds = Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
      var dragged = _editorOffset?.Resolve(bounds, WindowScale(owner));
      var screen = dragged is { } point ? Screen.FromPoint(point) : Screen.FromHandle(owner);
      // A maximized window can extend a few pixels beyond the monitor.
      if (dragged is null && bounds.Right >= screen.Bounds.Right - 1)
      {
        var right = Screen.FromPoint(new Drawing.Point(screen.Bounds.Right, bounds.Top + bounds.Height / 2));
        if (right.Bounds.Left == screen.Bounds.Right) screen = right;
      }
      var work = screen.WorkingArea;
      if (work.Width < 1 || work.Height < 1) return;
      void Position(double dpi)
      {
        var target = EditorBounds(bounds, work, dpi, _playlistOpen, dragged);
        if (GetWindowRect(handle, out var actual) && actual.Left == target.Left && actual.Top == target.Top &&
            actual.Right == target.Right && actual.Bottom == target.Bottom) return;
        const uint keepOrderAndFocus = 0x0004 | 0x0010 | 0x0200;
        NativeWallpaperWindows.SetWindowPos(handle, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height, keepOrderAndFocus);
      }
      var scale = WindowScale(handle);
      Position(scale);
      var showing = !tool.IsVisible;
      if (showing) tool.Show();
      // A move to another monitor can change the tool's DPI during SetWindowPos.
      var actualScale = WindowScale(handle);
      if (showing || actualScale != scale) Position(actualScale);
    }
    finally { _placingEditor = false; }
  }
}
