using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal static class ManagerA24StatusbarPreviewSelfTest
{
  internal static void Run(string? evidenceDirectory = null)
  {
    var model = new PreviewModel();
    var panel = new CodexStatusbarSettingsPanel { DataContext = model };
    var host = new Controls.Border { Child = panel, Padding = new Wpf.Thickness(10), Width = 400 };
    host.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary
      { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
    ManagerTheme.WriteBrushes(host.Resources, false);
    host.SetResourceReference(Controls.Border.BackgroundProperty, "SurfaceBrush");
    panel.SetResourceReference(Controls.Control.ForegroundProperty, "TextBrush");
    // Connected WPF controls receive real visibility and monitor DPI without showing a window.
    using var source = new HwndSource(new HwndSourceParameters("Codex Dream Skin preview fixture")
      { Width = 600, Height = 550, WindowStyle = unchecked((int)0x80000000) });
    source.RootVisual = host;
    void Layout()
    {
      var size = new Wpf.Size(host.Width, 540);
      host.Measure(size); host.Arrange(new Wpf.Rect(size)); host.UpdateLayout();
      Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
      host.UpdateLayout();
    }
    void Save(string name)
    {
      if (evidenceDirectory == null) return;
      var dpi = Media.VisualTreeHelper.GetDpi(host);
      var bmp = new Imaging.RenderTargetBitmap((int)Math.Ceiling(host.ActualWidth * dpi.DpiScaleX),
        (int)Math.Ceiling(host.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, Media.PixelFormats.Pbgra32);
      bmp.Render(host);
      var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bmp));
      using var target = File.Create(Path.Combine(evidenceDirectory, name + ".png"));
      encoder.Save(target);
    }
    Layout();
    var image = (Controls.Image)panel.PreviewPills.Child;
    Require(panel.OpaqueFill.IsChecked == true && panel.TransparentFill.IsChecked == false && panel.PreviewSource.Text == "示例数据",
      "Opaque is the default and idle data is visibly identified");
    int opaque = VerifyPixels(image, model.StatusbarPreview, StatusbarPalette.ForTheme(false), false);
    Save("dark-opaque-example");
    panel.TransparentFill.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, true);
    Layout();
    Require(model.StatusbarTransparentBackground && panel.OpaqueFill.IsChecked == false && !model.StatusbarEnabled &&
      model.StatusbarFirstToken && !model.StatusbarCache, "The fill selector works independently of the overlay and optional metrics");
    int transparent = VerifyPixels(image, model.StatusbarPreview, StatusbarPalette.ForTheme(false), true);
    Require(transparent > opaque + 50, "Transparent preview exposes the host background behind the unchanged ink");
    Save("dark-transparent-example");
    var initialDpi = Media.VisualTreeHelper.GetDpi(host);
    Media.VisualTreeHelper.SetRootDpi(host, new Wpf.DpiScale(1.5, 1.5));
    Layout();
    Require(Math.Abs(Media.VisualTreeHelper.GetDpi(image).DpiScaleX - 1.5) < 0.001, "150% monitor DPI reached the production image");
    VerifyPixels(image, model.StatusbarPreview, StatusbarPalette.ForTheme(false), true);
    Save("dark-transparent-150dpi");
    Media.VisualTreeHelper.SetRootDpi(host, initialDpi);
    Layout();
    model.Update(StatusbarPreviewReading.Example, true);
    ManagerTheme.WriteBrushes(host.Resources, true);
    Layout();
    VerifyPixels(image, model.StatusbarPreview, StatusbarPalette.ForTheme(true), true);
    Save("light-transparent-example");
    panel.OpaqueFill.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, true);
    Layout();
    VerifyPixels(image, model.StatusbarPreview, StatusbarPalette.ForTheme(true), false);
    Save("light-opaque-example");
    model.StatusbarEnabled = true;
    model.Update(StatusbarPreviewReading.From(null, null, enabled: true), true);
    Layout();
    Require(panel.PreviewSource.Text == "等待读数" && model.StatusbarPreview is { Speed: "— tok/s", Cache: "—%" },
      "Enabled but unverified readings must not display the example values");
    model.Update(new("52.4 tok/s", "99.5%", 99.5, true, StatusbarPalette.ForTheme(true)), true);
    Layout();
    Require(panel.EnableStatusbar.IsChecked == true && panel.RefreshPricesButton.IsEnabled, "The enabled preview exposes manual pricing refresh");
    Save("a6-live-switch");
    model.Update(model.StatusbarPreview with { Held = true }, true);
    Layout();
    Require(panel.PreviewSource.Text == "上次读数", "A short file lock cannot advertise a live measurement");
    panel.TransparentFill.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, true);
    model.Update(new("— tok/s", "78.6%", 78.6, true, StatusbarPalette.Dark), true);
    Layout();
    Require(panel.PreviewSource.Text == "实时数据", "Partially measured data remains live including its unknown speed");
    VerifyPixels(image, model.StatusbarPreview, StatusbarPalette.Dark, true);
    panel.OpaqueFill.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, true);
    Layout();
    Require(!model.StatusbarTransparentBackground && panel.TransparentFill.IsChecked == false, "Opaque can be reselected");
    VerifyPixels(image, model.StatusbarPreview, StatusbarPalette.Dark, false);
    Save("light-manager-live-dark-target");
    host.Width = 220;
    Layout();
    Require(panel.TransparentFill.TranslatePoint(new Wpf.Point(panel.TransparentFill.ActualWidth, 0), panel).X <= panel.ActualWidth &&
      panel.PreviewPills.ActualWidth > 0 && panel.PreviewSource.IsVisible, "Preview controls remain reachable in a narrow settings column");
    Save("narrow-live");
    panel.Visibility = Wpf.Visibility.Collapsed;
    Layout();
    Require(image.Source == null, "A hidden settings panel releases its rendered image");
    model.Update(StatusbarPreviewReading.Example, false);
    Layout();
    Require(image.Source == null, "Incoming values do not render hidden settings");
    panel.Visibility = Wpf.Visibility.Visible;
    host.Width = 400;
    Layout();
    Require(panel.PreviewSource.Text == "示例数据", "Reopening shows the latest source");
    VerifyPixels(image, model.StatusbarPreview, StatusbarPalette.ForTheme(false), false);
    source.RootVisual = null;
    var stack = new Controls.StackPanel();
    stack.Children.Add(host);
    stack.Children.Add(new Controls.Border { Height = 800 });
    var scroll = new Controls.ScrollViewer { Content = stack, Width = 400, Height = 280 };
    source.RootVisual = scroll;
    var viewport = new Wpf.Size(400, 280);
    scroll.Measure(viewport); scroll.Arrange(new Wpf.Rect(viewport)); scroll.UpdateLayout();
    Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
    scroll.ScrollToBottom();
    Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
    Require(image.Source == null, "An off-screen settings section releases its preview");
    scroll.ScrollToTop();
    Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
    VerifyPixels(image, model.StatusbarPreview, StatusbarPalette.ForTheme(false), false);
  }

  internal static int VerifyPixels(Controls.Image image, StatusbarPreviewReading reading, StatusbarPalette palette, bool transparent)
  {
    var actual = image.Source as Imaging.BitmapSource ?? throw new InvalidOperationException("The production settings panel did not render.");
    var dpi = Media.VisualTreeHelper.GetDpi(image);
    using var expected = StatusbarPillRenderer.CreatePreview((uint)Math.Round(96 * dpi.DpiScaleX), palette, transparent,
      reading.Speed, reading.Cache, reading.CachePercent) ?? throw new InvalidOperationException("The native reference could not render.");
    Require(actual.Format == Media.PixelFormats.Pbgra32 && actual.PixelWidth == expected.Width && actual.PixelHeight == expected.Height &&
      Math.Abs(actual.DpiX - 96 * dpi.DpiScaleX) < 0.6, "Preview uses native pixel dimensions and the monitor DPI");
    var pixels = new byte[actual.PixelWidth * actual.PixelHeight * 4];
    var reference = new byte[pixels.Length];
    actual.CopyPixels(pixels, actual.PixelWidth * 4, 0);
    var bits = expected.LockBits(new Rectangle(Point.Empty, expected.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
    try { Marshal.Copy(bits.Scan0, reference, 0, reference.Length); }
    finally { expected.UnlockBits(bits); }
    Require(pixels.AsSpan().SequenceEqual(reference), "Displayed premultiplied pixels must match the native capsule renderer");
    int empty = 0;
    for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] == 0) empty++;
    return empty;
  }

  private sealed class PreviewModel : INotifyPropertyChanged
  {
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool StatusbarEnabled { get; set; }
    public bool StatusbarFirstToken { get; set; } = true;
    public bool StatusbarFirstText { get; set; }
    public bool StatusbarCache { get; set; }
    public bool StatusbarTotal { get; set; } = true;
    public StatusbarAppearance StatusbarAppearance => StatusbarAppearance.Default;
    public StatusbarAppearance LiveStatusbarAppearance => StatusbarAppearance;
    public string StatusbarState => StatusbarEnabled ? "当前会话" : "";
    public string StatusbarPriceLabel => StatusbarEnabled ? "每天自动更新" : "开启状态栏后，每天自动核对一次 OpenAI 公开价格。";
    public bool CanRefreshStatusbarPrices => StatusbarEnabled;
    public string StatusbarSummary => "";
    public bool IsLightTheme { get; private set; }
    public StatusbarPreviewReading StatusbarPreview { get; private set; } = StatusbarPreviewReading.Example;
    private bool _transparent;
    public bool StatusbarTransparentBackground
    {
      get => _transparent;
      set { if (value == _transparent) return; _transparent = value; PropertyChanged?.Invoke(this, new(nameof(StatusbarTransparentBackground))); }
    }
    public void Update(StatusbarPreviewReading next, bool light)
    {
      StatusbarPreview = next;
      IsLightTheme = light;
      PropertyChanged?.Invoke(this, new(string.Empty));
    }
  }

  private static void Require(bool condition, string name)
  { if (!condition) throw new InvalidOperationException("A24 settings preview: " + name); }
}
