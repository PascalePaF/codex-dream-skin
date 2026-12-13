using Controls = System.Windows.Controls;
using Imaging = System.Windows.Media.Imaging;
using Media = System.Windows.Media;
using Wpf = System.Windows;

namespace CodexDreamSkin.Manager;

internal static class ManagerA15CanvasControlsSelfTest
{
  internal static void Verify(ManagerWindow window)
  {
    VerifyArtboardLayout();
    VerifyWallpaperCrop();
    var draft = window.ViewModel.DraftPresentation;
    var viewport = new System.Drawing.Rectangle(10, 25, 640, 360);
    window.ArrangeExpandedPreview(OfficialWindowPreviewStatus.Hidden, viewport, new Wpf.DpiScale(1, 1));
    Click(window.CanvasFitButton);
    Require(window.CanvasZoomLabel.Text == "100%" && !window.CanvasZoomOut.IsEnabled, "Fit must be the minimum zoom.");
    Click(window.CanvasZoomIn);
    Require(window.CanvasZoomLabel.Text == "125%" && window.CanvasZoomOut.IsEnabled, "The zoom-in control did not update the canvas.");
    for (var i = 0; i < 12 && window.CanvasZoomIn.IsEnabled; i++) Click(window.CanvasZoomIn);
    Require(window.CanvasZoomLabel.Text == "800%" && !window.CanvasZoomIn.IsEnabled, "The zoom range was not enforced.");
    Click(window.CanvasZoomOut);
    Require(window.CanvasZoomLabel.Text == "640%", "The zoom-out control did not move one step.");
    window.CanvasHandTool.IsChecked = false;
    Require(window.ExpandedPreviewStage.Cursor == System.Windows.Input.Cursors.Arrow, "The hand tool cannot be deselected.");
    window.CanvasHandTool.IsChecked = true;
    Require(window.ExpandedPreviewStage.Cursor == System.Windows.Input.Cursors.Hand, "The hand tool cannot be selected.");
    var stage = window.ExpandedPreviewStage;
    var key = System.Windows.Input.Key.M;
    var none = System.Windows.Input.ModifierKeys.None;
    Require(!window.HandleShortcut(key, none, new Controls.TextBox()) &&
      !window.HandleShortcut(key, none, window.PlaylistPanel.IntervalEditor) &&
      !window.HandleShortcut(key, none, new Controls.ComboBox()) &&
      !window.HandleShortcut(key, System.Windows.Input.ModifierKeys.Control, stage) &&
      window.CanvasHandTool.IsChecked == true, "M intercepted text or a modified shortcut.");
    Require(window.HandleShortcut(key, none, stage) && window.HandleShortcut(key, none, stage, repeat: true) &&
      window.CanvasHandTool.IsChecked == false && stage.Cursor == System.Windows.Input.Cursors.Arrow &&
      window.HandleShortcut(key, none, stage) && window.CanvasHandTool.IsChecked == true &&
      stage.Cursor == System.Windows.Input.Cursors.Hand, "M must select or deselect the hand once per press.");
    Click(window.CanvasFitButton);
    Require(!window.CanvasZoomOut.IsEnabled && window.CanvasZoomIn.IsEnabled && window.CanvasZoomLabel.Text == "100%" &&
      draft == window.ViewModel.DraftPresentation, "Canvas navigation changed wallpaper parameters or failed to restore fit.");
  }

  private static void VerifyArtboardLayout()
  {
    foreach (var dpi in new[] { 1d, 1.25, 1.5, 1.75, 2d, 2.5 })
    foreach (var image in new[] { new System.Drawing.Size(3840, 2160), new(5120, 1440), new(1440, 3200) })
    foreach (var available in new[] { new Wpf.Size(1151, 719), new(682, 737), new(347, 405) })
    {
      var panel = new PreviewWorkspacePanel { ReferencePixels = image, UseLayoutRounding = true };
      var stage = new Controls.Border();
      var actions = new Controls.Border { Height = 48 };
      var progress = new Controls.Border { Height = 24 };
      panel.Children.Add(stage); panel.Children.Add(actions); panel.Children.Add(progress);
      // Detached visuals added after SetRootDpi can retain the test machine's DPI.
      Media.VisualTreeHelper.SetRootDpi(panel, new Wpf.DpiScale(dpi, dpi));
      panel.Measure(available); panel.Arrange(new Wpf.Rect(available)); panel.UpdateLayout();
      Require(panel.Children.Cast<Wpf.UIElement>().All(child => Media.VisualTreeHelper.GetDpi(child).DpiScaleX == dpi),
        $"The detached artboard did not inherit the fixture DPI ({dpi}).");
      var art = stage.TransformToAncestor(panel).TransformBounds(new Wpf.Rect(stage.RenderSize));
      var next = actions.TranslatePoint(new Wpf.Point(), panel).Y;
      // WPF rounds the root's arranged slot before the panel lays out its children.
      var widthPixels = panel.RenderSize.Width * dpi;
      var heightPixels = (panel.RenderSize.Height - actions.ActualHeight - progress.ActualHeight) * dpi;
      var scale = Math.Min(widthPixels / image.Width, heightPixels / image.Height);
      var widthError = Math.Abs(art.Width * dpi - image.Width * scale);
      var heightError = Math.Abs(art.Height * dpi - image.Height * scale);
      var centerError = Math.Abs((art.Left + art.Right) * dpi - widthPixels);
      var gap = Math.Abs(next - art.Bottom) * dpi;
      const double onePixel = 1.000001;
      Require(widthError <= onePixel && heightError <= onePixel && Math.Abs(art.Top) * dpi <= onePixel &&
        centerError <= 2 * onePixel && gap <= onePixel,
        $"Artwork layout at {dpi:P0}, source {image}, slot {available}, arranged {panel.RenderSize}: " +
        $"size error {widthError:F3} × {heightError:F3} px, centering error {centerError:F3} px, controls gap {gap:F3} px.");
    }
  }

  private static void VerifyWallpaperCrop()
  {
    var ink = new[] { Media.Colors.Crimson, Media.Colors.Gold, Media.Colors.Turquoise, Media.Colors.SteelBlue };
    var pixels = new byte[64 * 64 * 4];
    for (var y = 0; y < 64; y++)
    for (var x = 0; x < 64; x++)
    {
      var index = 4 * (64 * y + x);
      var color = ink[(y / 32) * 2 + x / 32];
      pixels[index] = color.B; pixels[index + 1] = color.G; pixels[index + 2] = color.R; pixels[index + 3] = 255;
    }
    var bitmap = Imaging.BitmapSource.Create(64, 64, 96, 96, Media.PixelFormats.Bgra32, null, pixels, 64 * 4);
    using var surface = new WallpaperPreviewSurface();
    Require(surface.TrySetStaticPreview(bitmap), "Could not set the canvas test image.");
    surface.ReferencePixelSize = new System.Drawing.Size(64, 64);
    surface.SetPresentation(WallpaperPresentation.Default with { Fit = WallpaperFitMode.Stretch });
    var size = new Wpf.Size(112, 64);
    surface.Measure(size); surface.Arrange(new Wpf.Rect(size)); surface.UpdateLayout();
    for (var i = 0; i < ink.Length; i++)
    {
      // One eighth of the frame at the outside corner, equivalent to 800% zoom.
      surface.CanvasRegion = new Wpf.Rect(i % 2 == 0 ? 0 : .875, i < 2 ? 0 : .875, .125, .125);
      var rendered = new Imaging.RenderTargetBitmap(112, 64, 96, 96, Media.PixelFormats.Pbgra32);
      surface.UpdateLayout(); rendered.Render(surface);
      foreach (var point in new[] { new System.Drawing.Point(3, 3), new(108, 60), new(56, 32) })
      {
        var pixel = new byte[4];
        rendered.CopyPixels(new Wpf.Int32Rect(point.X, point.Y, 1, 1), pixel, 4, 0);
        Require(surface.MediaVisual.RenderSize == size && pixel[0] == ink[i].B && pixel[1] == ink[i].G &&
          pixel[2] == ink[i].R && pixel[3] == 255, "Zoomed wallpaper pixels did not match the visible area of the source.");
      }
    }
  }

  private static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Button.ClickEvent));
  private static void Require(bool condition, string error)
  {
    if (!condition) throw new InvalidOperationException("Preview canvas: " + error);
  }
}
