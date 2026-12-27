using Wpf = System.Windows;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Controls = System.Windows.Controls;

namespace CodexDreamSkin.Manager;

// Use the real expanded view and wallpaper surface with detached WPF visuals.
// The colored corners belong to the fixture. No official HWND or screen capture is involved.
internal static class ManagerA15PreviewSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a15-preview-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var report = new List<string>();
    try
    {
      ManagerHighlightSelfTest.Run(report);
      CheckCanvasGeometry();
      report.Add("PASS anchored zoom, clipped DWM source/wallpaper mapping, pan limits, DPI/source resize and Fit reset");
      var store = new SettingsStore(Path.Combine(root, "settings.json"));
      store.Save(new AppSettings { LibraryPath = root, AutoCheckUpdates = false, AutoDownloadUpdates = false });
      var fixture = new ManagerA14PlaylistSelfTest.FixtureHost();
      using var model = new ManagerViewModel(new DreamSkinService(runtime,
        (_, _, _) => throw new InvalidOperationException("Unexpected official-client command."),
        wallpaperHost: fixture, nativeDataRoot: Path.Combine(root, "native"), clientRunningProbe: () => false), store, enableStartupIntegration: false,
        loadLibrary: (_, _, _) => Task.FromResult<IReadOnlyList<WallpaperItem>>(Array.Empty<WallpaperItem>()));
      using var window = new ManagerWindow(model, enableTray: false, previewCacheRoot: Path.Combine(root, "media"));
      var view = window.RootView;
      window.Content = null;
      window.SetExpandedPreview(true);
      window.SetAdvancedOpen(true);
      window.SetPlaylistOpen(true);
      var stage = window.ExpandedPreviewStage;
      var host = window.ExpandedPreviewHost;
      var surface = (WallpaperPreviewSurface)host.Content;
      window.OfficialPreviewNoticePanel.Visibility = Wpf.Visibility.Collapsed;
      foreach (var (source, image, size, light) in new[] {
        (new Size(7680, 4320), new Size(160, 90), new Wpf.Size(2078, 1090), true),
        (new Size(1080, 2400), new Size(72, 160), new Wpf.Size(1040, 680), false),
        (new Size(5120, 1440), new Size(160, 45), new Wpf.Size(1320, 840), true),
      })
      {
        model.IsLightTheme = light;
        Require(surface.TrySetStaticPreview(CornerImage(image)), "Missing synthetic preview.");
        Arrange(view, size);
        var initial = new Rectangle(43, 61, (int)stage.ActualWidth, (int)stage.ActualHeight);
        window.ArrangeExpandedPreview(new(true, source, OfficialWindowPreview.FitBounds(initial, source), ""), initial, new Wpf.DpiScale(1, 1));
        Arrange(view, size);
        var viewport = new Rectangle(43, 61, (int)stage.ActualWidth, (int)stage.ActualHeight);
        var frame = OfficialWindowPreview.FitBounds(viewport, source);
        window.ArrangeExpandedPreview(new(true, source, frame, ""), viewport, new Wpf.DpiScale(1, 1));
        Arrange(view, size);
        var actual = host.TransformToAncestor(stage).TransformBounds(new Wpf.Rect(host.RenderSize));
        var target = new Rectangle(frame.X - viewport.X, frame.Y - viewport.Y, frame.Width, frame.Height);
        Require(actual == new Wpf.Rect(target.Left, target.Top, target.Width, target.Height) &&
          surface.ReferencePixelSize == source && (target.Width == viewport.Width || target.Height == viewport.Height),
          "The fitted wallpaper and the live-window frame differ or leave usable space unused.");
        var fullView = new Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, Media.PixelFormats.Pbgra32);
        fullView.Render(view);
        var stageOrigin = stage.TranslatePoint(new Wpf.Point(), view);
        var rendered = new Imaging.CroppedBitmap(fullView, new Wpf.Int32Rect((int)Math.Round(stageOrigin.X), (int)Math.Round(stageOrigin.Y), viewport.Width, viewport.Height));
        var encoder = new Imaging.PngBitmapEncoder();
        encoder.Frames.Add(Imaging.BitmapFrame.Create(rendered));
        using (var output = File.Create(Path.Combine(Path.GetTempPath(), $"codex-a15-preview-{source.Width}x{source.Height}.png"))) encoder.Save(output);
        CheckCorners(rendered, target);
        if (target.Left > 1 || target.Top > 1)
        {
          var gutter = target.Left > 1 ? new Point(target.Left / 2, viewport.Height / 2) : new Point(viewport.Width / 2, target.Top / 2);
          Require(!target.Contains(gutter) && Pixel(rendered, gutter) == ((Media.SolidColorBrush)stage.FindResource("CanvasBrush")).Color,
            "Space outside a mismatched frame did not blend into the page.");
        }
        else
        {
          for (var corner = 0; corner < 4; corner++)
          {
            var point = new Point(corner % 2 == 0 ? 2 : viewport.Width - 3, corner < 2 ? 2 : viewport.Height - 3);
            Require(Pixel(rendered, point) == Colors[corner], "Equal-aspect preview has a border at corner " + corner);
          }
        }
        report.Add($"PASS whole {source.Width}x{source.Height} client in {viewport.Width}x{viewport.Height}: {target}; four corners and stage edges verified");
      }
      // Lose the official window while the last selected wallpaper has another aspect.
      var natural = new Size(54, 96);
      Require(surface.TrySetStaticPreview(CornerImage(natural)), "Missing fallback wallpaper.");
      var offline = new Rectangle(0, 0, (int)stage.ActualWidth, (int)stage.ActualHeight);
      window.ArrangeExpandedPreview(OfficialWindowPreviewStatus.Hidden, offline, new Wpf.DpiScale(1, 1));
      Arrange(view, new Wpf.Size(1320, 840));
      offline = new Rectangle(0, 0, (int)stage.ActualWidth, (int)stage.ActualHeight);
      window.ArrangeExpandedPreview(OfficialWindowPreviewStatus.Hidden, offline, new Wpf.DpiScale(1, 1));
      Arrange(view, new Wpf.Size(1320, 840));
      var fallback = OfficialWindowPreview.FitBounds(offline, natural);
      Require(surface.ReferencePixelSize == natural && host.ActualWidth == fallback.Width && host.ActualHeight == fallback.Height,
        "Offline fallback cropped the artwork into the previous window aspect.");
      var dpi = new Wpf.DpiScale(1.5, 1.5);
      var parentPixels = new Rectangle(-4, 11, 967, 643);
      var clipped = OfficialWindowPreview.FitBounds(Rectangle.Intersect(new Rectangle(0, 0, 720, 640), parentPixels), natural);
      window.ArrangeExpandedPreview(new(true, natural, clipped, ""), parentPixels, dpi);
      Require(Math.Abs(Controls.Canvas.GetLeft(host) * dpi.DpiScaleX - (clipped.Left - parentPixels.Left)) < .01 &&
        Math.Abs(Controls.Canvas.GetTop(host) * dpi.DpiScaleY - (clipped.Top - parentPixels.Top)) < .01 &&
        Math.Abs(host.Width * dpi.DpiScaleX - clipped.Width) < .01 && Math.Abs(host.Height * dpi.DpiScaleY - clipped.Height) < .01,
        "Fractional DPI or a clipped on-screen viewport displaced the two layers.");
      ManagerA15CanvasControlsSelfTest.Verify(window);
      report.Add("PASS aspect-matched canvas, pointer zoom controls, hand tool and rendered high-zoom crops");
      window.SetExpandedPreview(false);
      Require(ReferenceEquals(window.SmallPreviewHost.Content, surface) && surface.ReferencePixelSize.IsEmpty &&
        new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero,
        "Leaving the expanded preview lost the shared surface, retained large-canvas geometry or created an HWND.");
      report.Add("PASS fallback uses the selected wallpaper's aspect; fractional DPI and partial clipping preserve the physical overlay; shared player retained");
      foreach (var viewport in new[] { new Size(1100, 1650), new Size(3440, 1440), Size.Empty })
      {
        fixture.PlaybackStatus = viewport.IsEmpty ? null : new WallpaperAdaptiveStatus(false, "", false, null) { Viewport = viewport };
        model.RefreshPlaybackDecision();
        Require(surface.ReferencePixelSize == viewport && window.CompactPreviewAspect.ReferencePixels == viewport,
          "The compact preview did not follow a change in the active wallpaper window.");
      }
      Require(surface.TrySetStaticPreview(CornerImage(new Size(120, 60))), "Missing fit label fixture.");
      surface.SetPresentation(WallpaperPresentation.Default with { CropLeftPercent = 10 });
      Require(window.FramingHint.Text.Contains("108 × 60") && window.FramingHint.Text == window.ExpandedFramingHint.Text &&
        window.FramingHint.Visibility == Wpf.Visibility.Visible, "Framing hints disagree across preview modes.");
      surface.SetPresentation(WallpaperPresentation.Default);
      Require(window.FramingHint.Visibility == Wpf.Visibility.Collapsed &&
        window.ExpandedFramingHint.Visibility == Wpf.Visibility.Collapsed, "Stale framing hint after reset.");
      report.Add("PASS physical client dimensions in compact preview and manual crop labels across both previews");
      ManagerEditorWindowSelfTest.Verify(window);
      report.Add("PASS independent editor, stable library and enlarged canvas, right-side playback, dragging, DPI, hiding and restoring");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a15-preview-self-test.log"), report);
      var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (!Path.GetFullPath(root).StartsWith(temp, StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected preview fixture path.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var item in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(item);
      Directory.Delete(root, true);
    }
  }

  internal static void CheckCanvasGeometry()
  {
    var canvas = new PreviewCanvasViewport();
    var view = new Rectangle(31, 47, 960, 540);
    var source = new Size(3840, 2160);
    var full = new Rectangle(Point.Empty, source);
    var fit = canvas.Layout(view, source);
    Require(fit.SourceCrop == full && fit.ImageBounds == (RectangleF)view && fit.VisibleBounds == view,
      "Fit must fill a matching frame and include the entire source.");
    var anchor = new PointF(view.Left + 727, view.Top + 133);
    PointF SourceAt(PreviewCanvasLayout layout, PointF pixel) =>
      new((pixel.X - layout.ImageBounds.X) / layout.ImageBounds.Width * source.Width,
        (pixel.Y - layout.ImageBounds.Y) / layout.ImageBounds.Height * source.Height);
    var before = SourceAt(fit, anchor);
    Require(canvas.ZoomAt(2.3, anchor), "Zoom did not change.");
    var zoomed = canvas.Layout(view, source);
    var after = SourceAt(zoomed, anchor);
    Require(Math.Abs(before.X - after.X) <= 1 && Math.Abs(before.Y - after.Y) <= 1, "Zoom did not preserve the source point under the pointer.");
    var a = SourceAt(zoomed, zoomed.VisibleBounds.Location);
    var b = SourceAt(zoomed, new Point(zoomed.VisibleBounds.Right, zoomed.VisibleBounds.Bottom));
    Require(zoomed.VisibleBounds == view && Math.Abs(a.X - zoomed.SourceCrop.Left) < .01 && Math.Abs(a.Y - zoomed.SourceCrop.Top) < .01 &&
      Math.Abs(b.X - zoomed.SourceCrop.Right) < .01 && Math.Abs(b.Y - zoomed.SourceCrop.Bottom) < .01,
      "The clipped source rectangle and full wallpaper transform are not aligned.");
    canvas.PanBy(-1e7, -1e7);
    var bottomRight = canvas.Layout(view, source);
    Require(bottomRight.SourceCrop.Right == source.Width && bottomRight.SourceCrop.Bottom == source.Height && bottomRight.VisibleBounds == view,
      "Panning past the last pixel exposed empty space.");
    canvas.PanBy(1e7, 1e7);
    Require(canvas.Layout(view, source).SourceCrop.Location == Point.Empty, "Panning to the top left failed.");
    canvas.ZoomAt(99, anchor);
    Require(canvas.Zoom == 8 && !canvas.ZoomAt(2, anchor), "Upper zoom limit was not stable.");
    var resized = canvas.Layout(new Rectangle(42, 82, 1440, 810), new Size(1920, 1080));
    Require(resized.VisibleBounds == new Rectangle(42, 82, 1440, 810) &&
      new Rectangle(0, 0, 1920, 1080).Contains(resized.SourceCrop) && resized.SourceCrop.Size == new Size(240, 135),
      "DPI or source resize used stale absolute pixels.");
    canvas.Reset();
    Require(canvas.Zoom == 1 && !canvas.ZoomAt(.5, anchor) && !canvas.PanBy(120, 45) && canvas.Layout(view, source) == fit,
      "Fit failed to center the source or allowed additional margins.");
    var portrait = canvas.Layout(view, new Size(600, 1200));
    Require(portrait.SourceCrop == new Rectangle(0, 0, 600, 1200) && portrait.VisibleBounds.Height == view.Height && portrait.VisibleBounds.Width == 270,
      "A portrait fallback was cropped to fit a wider viewport.");
    var fractionalViewport = new Rectangle(-153, 37, 1174, 661);
    var fractional = canvas.Layout(fractionalViewport, new Size(1919, 1080));
    Require(fractional.SourceCrop == new Rectangle(0, 0, 1919, 1080) && fractionalViewport.Contains(fractional.VisibleBounds) &&
      fractional.VisibleBounds.Width == fractionalViewport.Width && fractionalViewport.Height - fractional.VisibleBounds.Height <= 1,
      "Fit lost content at a fractional pixel ratio.");
  }

  private static readonly Media.Color[] Colors = [Media.Colors.OrangeRed, Media.Colors.LimeGreen, Media.Colors.DodgerBlue, Media.Colors.Gold];
  private static Imaging.BitmapSource CornerImage(Size size)
  {
    var colors = new byte[size.Width * size.Height * 4];
    for (var y = 0; y < size.Height; y++)
    for (var x = 0; x < size.Width; x++)
    {
      var side = x < size.Width / 8 ? 0 : x >= size.Width * 7 / 8 ? 1 : -1;
      var row = y < size.Height / 8 ? 0 : y >= size.Height * 7 / 8 ? 1 : -1;
      var color = side >= 0 && row >= 0 ? Colors[row * 2 + side] : Media.Colors.SlateGray;
      var index = (y * size.Width + x) * 4;
      colors[index] = color.B; colors[index + 1] = color.G; colors[index + 2] = color.R; colors[index + 3] = 255;
    }
    var bitmap = Imaging.BitmapSource.Create(size.Width, size.Height, 96, 96, Media.PixelFormats.Bgra32, null, colors, size.Width * 4);
    bitmap.Freeze();
    return bitmap;
  }
  private static void CheckCorners(Imaging.BitmapSource bitmap, Rectangle frame)
  {
    for (var i = 0; i < 4; i++)
    {
      var x = frame.Left + (int)(frame.Width * (i % 2 == 0 ? .06 : .94));
      var y = frame.Top + (int)(frame.Height * (i < 2 ? .06 : .94));
      var actual = Pixel(bitmap, new Point(x, y));
      Require(actual == Colors[i], $"Window preview corner {i} was cropped or shifted: {actual}.");
    }
  }
  private static Media.Color Pixel(Imaging.BitmapSource bitmap, Point point)
  {
    var bytes = new byte[4];
    bitmap.CopyPixels(new Wpf.Int32Rect(point.X, point.Y, 1, 1), bytes, 4, 0);
    return Media.Color.FromArgb(bytes[3], bytes[2], bytes[1], bytes[0]);
  }
  private static void Arrange(Wpf.FrameworkElement view, Wpf.Size size)
  { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); }
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException("A15 window preview: " + message); }
}
