using System.ComponentModel;
using System.Drawing.Imaging;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

public sealed class StatusbarSettingsPreview : Controls.Border
{
  public static readonly Wpf.DependencyProperty ReadingProperty = Wpf.DependencyProperty.Register(nameof(Reading),
    typeof(object), typeof(StatusbarSettingsPreview), new Wpf.PropertyMetadata(null, Changed));
  public static readonly Wpf.DependencyProperty AppearanceProperty = Wpf.DependencyProperty.Register(nameof(Appearance),
    typeof(object), typeof(StatusbarSettingsPreview), new Wpf.PropertyMetadata(null, Changed));
  public static readonly Wpf.DependencyProperty TransparentBackgroundProperty = Wpf.DependencyProperty.Register(nameof(TransparentBackground),
    typeof(bool), typeof(StatusbarSettingsPreview), new Wpf.PropertyMetadata(false, Changed));
  public static readonly Wpf.DependencyProperty LightThemeProperty = Wpf.DependencyProperty.Register(nameof(LightTheme),
    typeof(bool), typeof(StatusbarSettingsPreview), new Wpf.PropertyMetadata(false, Changed));

  public object? Reading { get => GetValue(ReadingProperty); set => SetValue(ReadingProperty, value); }
  public object? Appearance { get => GetValue(AppearanceProperty); set => SetValue(AppearanceProperty, value); }
  public bool TransparentBackground { get => (bool)GetValue(TransparentBackgroundProperty); set => SetValue(TransparentBackgroundProperty, value); }
  public bool LightTheme { get => (bool)GetValue(LightThemeProperty); set => SetValue(LightThemeProperty, value); }

  private sealed record PreviewFrame(string Speed, string Cache, double? Percent, StatusbarPalette Palette,
    bool Transparent, uint Dpi, double DpiY);
  private readonly Controls.Image _image = new() { Stretch = Media.Stretch.None, SnapsToDevicePixels = true,
    UseLayoutRounding = true, HorizontalAlignment = Wpf.HorizontalAlignment.Center, VerticalAlignment = Wpf.VerticalAlignment.Center };
  private DispatcherOperation? _pending;
  private PreviewFrame? _appearance;
  private BitmapSource? _natural;
  private int _displayedWidth = -1;
  private bool _watchingContrast;
  private Wpf.Window? _window;
  private Controls.ScrollViewer? _scroll;

  public StatusbarSettingsPreview()
  {
    CornerRadius = new Wpf.CornerRadius(5);
    BorderThickness = new Wpf.Thickness(1);
    Padding = new Wpf.Thickness(8, 0, 8, 0);
    ClipToBounds = true;
    Child = _image;
    Media.RenderOptions.SetBitmapScalingMode(_image, Media.BitmapScalingMode.NearestNeighbor);
    Loaded += (_, _) =>
    {
      _window = Wpf.Window.GetWindow(this);
      if (_window != null) _window.StateChanged += WindowChanged;
      for (Wpf.DependencyObject? parent = this; parent != null; parent = Media.VisualTreeHelper.GetParent(parent))
        if (parent is Controls.ScrollViewer scroll) { _scroll = scroll; _scroll.ScrollChanged += Scrolled; break; }
      Refresh();
    };
    IsVisibleChanged += (_, _) => Refresh();
    SizeChanged += (_, _) => Refresh();
    Unloaded += (_, _) =>
    {
      if (_window != null) _window.StateChanged -= WindowChanged;
      if (_scroll != null) _scroll.ScrollChanged -= Scrolled;
      _window = null;
      _scroll = null;
      Release();
    };
  }

  private static void Changed(Wpf.DependencyObject element, Wpf.DependencyPropertyChangedEventArgs _) =>
    ((StatusbarSettingsPreview)element).Refresh();

  protected override void OnDpiChanged(Wpf.DpiScale oldDpi, Wpf.DpiScale newDpi)
  {
    base.OnDpiChanged(oldDpi, newDpi);
    Refresh();
  }

  private void ContrastChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(Wpf.SystemParameters.HighContrast)) Refresh();
  }

  private void WindowChanged(object? sender, EventArgs _) => Refresh();
  private void Scrolled(object sender, Controls.ScrollChangedEventArgs _) => Refresh();
  private bool OnScreen => IsLoaded && IsVisible && _window?.WindowState != Wpf.WindowState.Minimized &&
    (_scroll == null || _scroll.IsAncestorOf(this) && TransformToAncestor(_scroll).TransformBounds(new Wpf.Rect(RenderSize))
      .IntersectsWith(new Wpf.Rect(_scroll.RenderSize)));

  private void Refresh()
  {
    if (!OnScreen) { Release(); return; }
    if (!_watchingContrast) { Wpf.SystemParameters.StaticPropertyChanged += ContrastChanged; _watchingContrast = true; }
    _pending ??= Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(Draw));
  }

  private void Release()
  {
    if (_watchingContrast) { Wpf.SystemParameters.StaticPropertyChanged -= ContrastChanged; _watchingContrast = false; }
    _pending?.Abort();
    _pending = null;
    _natural = null;
    _image.Source = null;
    _appearance = null;
    _displayedWidth = -1;
  }

  private void Draw()
  {
    _pending = null;
    if (!OnScreen) { Release(); return; }
    var reading = Reading as StatusbarPreviewReading ?? StatusbarPreviewReading.Example;
    var scale = Media.VisualTreeHelper.GetDpi(this);
    var palette = reading.Palette ?? StatusbarPalette.ForTheme(LightTheme);
    if (Appearance is StatusbarAppearance custom) palette = custom.ApplyTo(palette);
    var next = new PreviewFrame(reading.Speed, reading.Cache, reading.CachePercent, palette, TransparentBackground,
      (uint)Math.Round(96 * scale.DpiScaleX), 96 * scale.DpiScaleY);
    if (next != _appearance)
    {
      if (_appearance?.Palette != palette)
      {
        Background = Brush(palette.Surface, 255);
        BorderBrush = Brush(palette.Border, 130);
      }
      _appearance = next;
      _natural = RenderPills(next, int.MaxValue);
      _displayedWidth = -1;
    }
    int width = Math.Max(0, (int)Math.Floor((ActualWidth - Padding.Left - Padding.Right -
      BorderThickness.Left - BorderThickness.Right) * scale.DpiScaleX));
    width = Math.Min(width, _natural?.PixelWidth ?? 0);
    if (width == _displayedWidth) return;
    _displayedWidth = width;
    _image.Source = width == 0 ? null : width == _natural?.PixelWidth ? _natural : RenderPills(next, width);
  }

  private static Media.Brush Brush(System.Drawing.Color color, byte alpha)
  {
    var brush = new Media.SolidColorBrush(Media.Color.FromArgb(alpha, color.R, color.G, color.B));
    brush.Freeze();
    return brush;
  }

  private static BitmapSource? RenderPills(PreviewFrame next, int width)
  {
    using var bitmap = StatusbarPillRenderer.CreatePreview(next.Dpi, next.Palette, next.Transparent,
      next.Speed, next.Cache, next.Percent, width);
    if (bitmap == null) return null;
    var bits = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
    try
    {
      var source = BitmapSource.Create(bitmap.Width, bitmap.Height, next.Dpi, next.DpiY, Media.PixelFormats.Pbgra32,
        null, bits.Scan0, checked(bits.Stride * bitmap.Height), bits.Stride);
      source.Freeze();
      return source;
    }
    finally { bitmap.UnlockBits(bits); }
  }
}
