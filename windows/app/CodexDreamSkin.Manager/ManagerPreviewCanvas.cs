using Input = System.Windows.Input;
using Media = System.Windows.Media;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Threading = System.Windows.Threading;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  private readonly PreviewCanvasViewport _previewCanvas = new();
  private const double CanvasZoomStep = 1.25;
  private System.Drawing.Rectangle _canvasViewportPixels;
  private Wpf.Point _lastCanvasPointer;
  private Input.MouseButton? _canvasDragButton;
  private Threading.DispatcherOperation? _canvasFrame;

  private void OnCanvasHeaderSizeChanged(object sender, Wpf.SizeChangedEventArgs args)
  {
    if (!args.WidthChanged) return;
    var wrap = args.NewSize.Width < 590;
    Controls.Grid.SetRow(CanvasTools, wrap ? 1 : 0);
    Controls.Grid.SetColumn(CanvasTools, wrap ? 0 : 1);
    Controls.Grid.SetColumnSpan(CanvasTools, wrap ? 3 : 1);
    CanvasTools.Margin = wrap ? new Wpf.Thickness(0, 6, 0, 0) : new Wpf.Thickness(8, 0, 4, 0);
  }

  private void OnCanvasZoomIn(object sender, Wpf.RoutedEventArgs args) => ZoomCanvas(CanvasZoomStep);
  private void OnCanvasZoomOut(object sender, Wpf.RoutedEventArgs args) => ZoomCanvas(1 / CanvasZoomStep);
  private void OnCanvasFit(object sender, Wpf.RoutedEventArgs args)
  {
    ResetCanvasView();
    UpdateOfficialPreview();
  }

  private void ResetCanvasView()
  {
    EndCanvasDrag();
    _previewCanvas.Reset();
    RefreshCanvasTools();
  }

  private void ZoomCanvas(double factor, Wpf.Point? point = null)
  {
    if (!_expandedPreview || _canvasViewportPixels.IsEmpty) return;
    var stage = ExpandedPreviewStage;
    var anchor = point ?? new Wpf.Point(stage.ActualWidth / 2, stage.ActualHeight / 2);
    var dpi = Media.VisualTreeHelper.GetDpi(stage);
    var inClient = new System.Drawing.PointF((float)(_canvasViewportPixels.Left + anchor.X * dpi.DpiScaleX),
      (float)(_canvasViewportPixels.Top + anchor.Y * dpi.DpiScaleY));
    _previewCanvas.ZoomAt(factor, inClient);
    RefreshCanvasTools();
    QueueCanvasFrame();
  }

  private void OnCanvasWheel(object sender, Input.MouseWheelEventArgs args)
  {
    ZoomCanvas(Math.Pow(CanvasZoomStep, Math.Clamp(args.Delta / 120d, -8, 8)), args.GetPosition(ExpandedPreviewStage));
    args.Handled = true;
  }

  private void OnCanvasHandChanged(object sender, Wpf.RoutedEventArgs args)
  {
    if (ExpandedPreviewStage is null) return;
    if (CanvasHandTool.IsChecked != true && _canvasDragButton == Input.MouseButton.Left) EndCanvasDrag();
    RefreshCanvasTools();
  }

  private void OnCanvasMouseDown(object sender, Input.MouseButtonEventArgs args)
  {
    if (args.Handled || _canvasDragButton.HasValue ||
        FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(args.OriginalSource as Wpf.DependencyObject) is not null) return;
    if (args.ChangedButton != Input.MouseButton.Middle &&
        !(args.ChangedButton == Input.MouseButton.Left && CanvasHandTool.IsChecked == true)) return;
    ExpandedPreviewStage.Focus();
    if (_previewCanvas.Zoom <= 1 || !ExpandedPreviewStage.CaptureMouse()) return;
    _canvasDragButton = args.ChangedButton;
    _lastCanvasPointer = args.GetPosition(ExpandedPreviewStage);
    RefreshCanvasTools();
    args.Handled = true;
  }

  private void OnCanvasMouseMove(object sender, Input.MouseEventArgs args)
  {
    if (!_canvasDragButton.HasValue) return;
    var point = args.GetPosition(ExpandedPreviewStage);
    var delta = point - _lastCanvasPointer;
    _lastCanvasPointer = point;
    var dpi = Media.VisualTreeHelper.GetDpi(ExpandedPreviewStage);
    _previewCanvas.PanBy(delta.X * dpi.DpiScaleX, delta.Y * dpi.DpiScaleY);
    QueueCanvasFrame();
    args.Handled = true;
  }

  private void OnCanvasMouseUp(object sender, Input.MouseButtonEventArgs args)
  {
    if (_canvasDragButton != args.ChangedButton) return;
    EndCanvasDrag();
    args.Handled = true;
  }

  private void EndCanvasDrag()
  {
    if (!_canvasDragButton.HasValue) return;
    _canvasDragButton = null;
    if (ExpandedPreviewStage.IsMouseCaptured) ExpandedPreviewStage.ReleaseMouseCapture();
    RefreshCanvasTools();
  }

  private void OnCanvasCaptureLost(object sender, Input.MouseEventArgs args)
  {
    _canvasDragButton = null;
    RefreshCanvasTools();
  }

  private void OnCanvasKeyDown(object sender, Input.KeyEventArgs args)
  {
    if (!ExpandedPreviewStage.IsKeyboardFocused || Input.Keyboard.Modifiers != Input.ModifierKeys.None) return;
    switch (args.Key)
    {
      case Input.Key.Add: case Input.Key.OemPlus: ZoomCanvas(CanvasZoomStep); break;
      case Input.Key.Subtract: case Input.Key.OemMinus: ZoomCanvas(1 / CanvasZoomStep); break;
      case Input.Key.Home: case Input.Key.D0: case Input.Key.NumPad0: ResetCanvasView(); QueueCanvasFrame(); break;
      case Input.Key.Left: _previewCanvas.PanBy(48, 0); QueueCanvasFrame(); break;
      case Input.Key.Right: _previewCanvas.PanBy(-48, 0); QueueCanvasFrame(); break;
      case Input.Key.Up: _previewCanvas.PanBy(0, 48); QueueCanvasFrame(); break;
      case Input.Key.Down: _previewCanvas.PanBy(0, -48); QueueCanvasFrame(); break;
      default: return;
    }
    args.Handled = true;
  }

  private void RefreshCanvasTools()
  {
    if (CanvasHandTool is null || ExpandedPreviewStage is null) return;
    CanvasZoomLabel.Text = $"{_previewCanvas.Zoom * 100:0}%";
    CanvasZoomOut.IsEnabled = _previewCanvas.Zoom > 1;
    CanvasZoomIn.IsEnabled = _previewCanvas.Zoom < 8;
    ExpandedPreviewStage.Cursor = _canvasDragButton.HasValue ? Input.Cursors.ScrollAll :
      CanvasHandTool.IsChecked == true ? Input.Cursors.Hand : Input.Cursors.Arrow;
  }

  private void QueueCanvasFrame()
  {
    if (_canvasFrame?.Status == Threading.DispatcherOperationStatus.Pending) return;
    _canvasFrame = Dispatcher.BeginInvoke(Threading.DispatcherPriority.Render, new Action(() =>
    {
      _canvasFrame = null;
      UpdateOfficialPreview();
    }));
  }
}
