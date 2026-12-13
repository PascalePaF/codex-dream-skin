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
  private Drawing.Point? _draggedEditor;

  // Move the existing controls before the owner's first layout. Both keep
  // the same view model, history, scroll offsets and pending edits.
  private void AttachEditorPanels(object? sender, EventArgs args)
  {
    RootGrid.Children.Remove(EditorPanels);
    EditorPanels.DataContext = _viewModel;
    EditorPanels.Resources.MergedDictionaries.Add(RootGrid.Resources);
    _editorsAttached = true;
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
    tool.LocationChanged += (_, _) =>
    {
      if (!_placingEditor && tool.IsVisible && GetWindowRect(new WindowInteropHelper(tool).Handle, out var rect))
        _draggedEditor = new Drawing.Point(rect.Left, rect.Top);
    };
    tool.DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateEditorWindow));
    return tool;
  }

  private void OnEditorOwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => UpdateEditorWindow();
  private void FollowEditorOwner(object? sender, EventArgs args)
  {
    _draggedEditor = null;
    UpdateEditorWindow();
  }

  internal static Drawing.Rectangle EditorBounds(Drawing.Rectangle owner, Drawing.Rectangle work,
    double scale, bool playlist, Drawing.Point? dragged = null)
  {
    var width = Math.Min(work.Width, (int)Math.Round((EditorWidth + (playlist ? PlaylistExtent : 0) + 2) * scale));
    var height = Math.Min(work.Height, owner.Height);
    var x = dragged?.X ?? owner.Right + (int)Math.Round(6 * scale);
    var y = dragged?.Y ?? owner.Top;
    return new(Math.Clamp(x, work.Left, work.Right - width), Math.Clamp(y, work.Top, work.Bottom - height), width, height);
  }

  private void UpdateEditorWindow()
  {
    if (!_editorsAttached || _disposed || _placingEditor || _exitReady) return;
    if (!_advancedOpen || _viewModel.IsSettingsPage || !IsVisible || WindowState == WindowState.Minimized)
    {
      if (!_advancedOpen) _draggedEditor = null;
      if (_editorWindow?.IsVisible == true) _editorWindow.Hide();
      return;
    }
    var owner = new WindowInteropHelper(this).Handle;
    if (owner == 0 || !GetWindowRect(owner, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top) return;
    _placingEditor = true;
    try
    {
      var tool = _editorWindow ??= CreateEditorWindow();
      var handle = new WindowInteropHelper(tool).EnsureHandle();
      var bounds = Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
      var screen = _draggedEditor is { } point ? Screen.FromPoint(point) : Screen.FromHandle(owner);
      // A maximized window can extend a few pixels beyond the monitor.
      if (_draggedEditor is null && bounds.Right >= screen.Bounds.Right - 1)
      {
        var right = Screen.FromPoint(new Drawing.Point(screen.Bounds.Right, bounds.Top + bounds.Height / 2));
        if (right.Bounds.Left == screen.Bounds.Right) screen = right;
      }
      var work = screen.WorkingArea;
      if (work.Width < 1 || work.Height < 1) return;
      void Position(double dpi)
      {
        var target = EditorBounds(bounds, work, dpi, _playlistOpen, _draggedEditor);
        if (GetWindowRect(handle, out var actual) && actual.Left == target.Left && actual.Top == target.Top &&
            actual.Right == target.Right && actual.Bottom == target.Bottom) return;
        const uint keepOrderAndFocus = 0x0004 | 0x0010 | 0x0200;
        NativeWallpaperWindows.SetWindowPos(handle, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height, keepOrderAndFocus);
      }
      Position(WindowScale(handle));
      if (!tool.IsVisible) tool.Show();
      // A move to another monitor can change the tool's DPI during SetWindowPos.
      Position(WindowScale(handle));
    }
    finally { _placingEditor = false; }
  }
}
