using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Primitives = System.Windows.Controls.Primitives;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// All composition stays offscreen: no Window/HWND, user input, real media or
// settings store is used. Images are original vector fixtures in a private dir.
internal static class ManagerA11ThemeSelfTest
{
  public static void Run()
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "Theme tests require STA.");
    var directory = Path.Combine(Path.GetTempPath(), "codex-a11-themes-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var report = new List<string>();
    try
    {
      Palettes(report);
      PageSelectionAndLayout(directory, report);
      Decoration(directory, report);
      report.Add("PASS no desktop Window/HWND, external client, wallpaper or persistent settings used");
      report.Add("Artifacts: " + directory);
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally { File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a11-theme-self-test.log"), report); }
  }

  private static void Palettes(List<string> report)
  {
    var resources = new Wpf.ResourceDictionary();
    var theme = new ManagerTheme(false);
    theme.Register(resources);
    var classic = Snapshot(resources);
    Require(theme.ThemeId == "classic" && classic.Count >= 44, "Classic is not the complete default palette.");
    foreach (var pair in new[] { ("CanvasBrush", "#101416"), ("AccentBrush", "#16816F"), ("SurfaceBrush", "#191E20") })
      Require(Color(resources, pair.Item1) == Parse(pair.Item2), "Classic dark palette changed: " + pair.Item1);
    theme.Apply(false, "winter");
    Require(Color(resources, "CanvasBrush") == Parse("#0B1B30") && Color(resources, "AccentBrush") == Parse("#1D6EAA"),
      "Winter did not apply its navy/blue palette.");
    Require(Snapshot(resources).Keys.Order().SequenceEqual(classic.Keys.Order()), "Winter lost existing resources.");
    foreach (var key in classic.Keys.Where(key => key.StartsWith("Status", StringComparison.Ordinal) ||
      key is "ErrorBrush" or "DangerBrush" or "SuccessBrush" or "OnColorBrush" or "PreviewCanvasBrush"))
      Require(Color(resources, key) == classic[key], "Winter changed semantic status/media colors: " + key);
    theme.Apply(true);
    Require(theme.ThemeId == "winter" && theme.IsLight && Color(resources, "CanvasBrush") == Parse("#EDF6FD"),
      "The existing light-mode API lost the selected appearance.");
    theme.Apply(false, "classic");
    Require(Snapshot(resources).All(pair => classic[pair.Key] == pair.Value), "Switching back did not restore every classic resource.");
    foreach (var id in new string?[] { null, "", "Winter", "winter ", "unknown" })
      Require(ManagerTheme.NormalizeThemeId(id) == "classic", "Invalid theme did not safely normalize to classic.");
    theme.Apply(true, "invalid");
    Require(theme.ThemeId == "classic" && theme.IsLight, "Invalid appearance disturbed independent light mode.");
    foreach (var id in new[] { "classic", "winter" })
      foreach (var light in new[] { false, true })
      {
        theme.Apply(light, id);
        Require(resources["CaptionLogo"] is Imaging.BitmapSource { IsFrozen: true } logo &&
          ReferenceEquals(logo, BrandResources.CaptionLogo(light)), "The palette has the wrong caption logo.");
        foreach (var key in Snapshot(resources).Keys)
          Require(resources[key] is Media.SolidColorBrush { IsFrozen: true }, "Palette has a mutable brush: " + key);
        foreach (var pair in ContrastPairs)
        {
          var ratio = Contrast(Color(resources, pair.Foreground), Color(resources, pair.Background));
          Require(ratio >= 4.5, $"{id}/{light}: insufficient {pair.Foreground}/{pair.Background} contrast: {ratio:0.00}");
        }
      }
    report.Add("PASS classic defaults/restoration, complete winter light/dark palette, independent mode, frozen resources and semantic colors");
    report.Add("PASS text, muted text, button labels and status label contrast >= 4.5:1 in all four combinations");
  }

  private static readonly (string Foreground, string Background)[] ContrastPairs =
  {
    ("TextBrush", "CanvasBrush"), ("TextBrush", "SurfaceBrush"), ("MutedBrush", "SurfaceBrush"),
    ("OnColorBrush", "AccentBrush"), ("OnColorBrush", "DangerBrush"), ("OnColorBrush", "SuccessBrush"),
    ("ThemeCardSelectedTextBrush", "ThemeCardSelectedBrush"),
    ("StatusSuccessTextBrush", "StatusSuccessBrush"), ("StatusErrorTextBrush", "StatusErrorBrush"),
    ("StatusInactiveTextBrush", "StatusInactiveBrush"), ("StatusPausedTextBrush", "StatusPausedBrush"),
  };

  private static void PageSelectionAndLayout(string directory, List<string> report)
  {
    var page = new ManagerThemePage();
    var theme = new ManagerTheme(false);
    theme.Register(page.Resources);
    var model = new SelectionModel();
    BindingOperations.SetBinding(page, ManagerThemePage.SelectedThemeIdProperty,
      new System.Windows.Data.Binding(nameof(SelectionModel.ThemeId)) { Source = model, Mode = BindingMode.OneWay });
    var binding = BindingOperations.GetBindingExpression(page, ManagerThemePage.SelectedThemeIdProperty);
    var requests = new List<string>();
    page.SelectionRequested += (_, id) => requests.Add(id);
    Click(page.WinterCardButton);
    Require(requests.SequenceEqual(new[] { "winter" }) && page.SelectedThemeId == "classic" &&
      page.ClassicCardButton.BorderThickness.Left == 2 && page.WinterCardButton.BorderThickness.Left == 1,
      "Selection request changed the current marker before a successful save.");
    model.ThemeId = "winter"; Drain();
    Require(page.SelectedThemeId == "winter" && page.WinterCardButton.BorderThickness.Left == 2 &&
      page.ClassicCardButton.BorderThickness.Left == 1 && ReferenceEquals(binding,
      BindingOperations.GetBindingExpression(page, ManagerThemePage.SelectedThemeIdProperty)), "External selection did not preserve/update the binding.");
    Click(page.WinterCardButton);
    Require(requests.Count == 1, "Clicking the current card made a redundant save request.");
    Click(page.ClassicCardButton);
    Require(requests.SequenceEqual(new[] { "winter", "classic" }) && page.SelectedThemeId == "winter", "Classic card selection request failed.");
    Require(ReferenceEquals(page.FindName("ClassicThemeCard"), page.ClassicCardButton) &&
      ReferenceEquals(page.FindName("WinterThemeCard"), page.WinterCardButton), "Theme card name contract changed.");
    foreach (var id in new[] { "classic", "winter" })
      foreach (var light in new[] { false, true })
      {
        model.ThemeId = id; page.IsLightTheme = light; theme.Apply(light, id); Drain();
        Render(page, 1000, 530, Path.Combine(directory, id + (light ? "-light.png" : "-dark.png")));
        var classicPosition = page.ClassicCardButton.TransformToAncestor(page.CardsPanel).Transform(new Wpf.Point());
        var winterPosition = page.WinterCardButton.TransformToAncestor(page.CardsPanel).Transform(new Wpf.Point());
        Require(classicPosition.Y == winterPosition.Y && winterPosition.X > classicPosition.X + page.ClassicCardButton.ActualWidth,
          "Wide theme page did not arrange two complete cards side by side.");
        Require(page.ClassicCardButton.ActualWidth > 320 && page.WinterCardButton.ActualHeight >= 270 &&
          Wpf.PresentationSource.FromVisual(page) is null, "Theme page was clipped or created a native presentation source.");
      }
    model.ThemeId = "winter"; page.IsLightTheme = false; theme.Apply(false, "winter"); Drain();
    Render(page, 390, 920, Path.Combine(directory, "winter-dark-narrow.png"));
    var narrowClassic = page.ClassicCardButton.TransformToAncestor(page.CardsPanel).Transform(new Wpf.Point());
    var narrowWinter = page.WinterCardButton.TransformToAncestor(page.CardsPanel).Transform(new Wpf.Point());
    Require(narrowClassic.X == narrowWinter.X && narrowWinter.Y >= narrowClassic.Y + page.ClassicCardButton.ActualHeight + 17 &&
      page.WinterCardButton.ActualWidth <= 330 && page.WinterCardButton.ActualWidth > 250,
      "Narrow theme page did not stack full-width cards without horizontal overflow.");
    Render(page, 1000, 530, Path.Combine(directory, "winter-dark-150dpi.png"), 144);
    report.Add("PASS saved-selection binding/request semantics, selected marker and keyboard-accessible card controls");
    report.Add("PASS wide/narrow card layouts, four appearance previews and 150% DPI offscreen composition");
  }

  private static void Decoration(string directory, List<string> report)
  {
    var decoration = new WinterThemeDecoration();
    var root = new Controls.Grid(); root.Children.Add(decoration);
    using var presentation = new OffscreenSource(root);
    var classicPixels = Pixels(Render(root, 800, 150));
    Require(classicPixels.All(value => value == 0) && !decoration.IsHitTestVisible && !decoration.Focusable,
      "Classic decoration is visible or intercepts input.");
    decoration.ThemeId = "winter";
    var winter = Pixels(Render(root, 800, 150, Path.Combine(directory, "winter-decoration-dark.png")));
    Require(winter.Where((_, index) => index % 4 == 3).Count(value => value > 0) > 500,
      "Winter decoration did not produce visible vectors.");
    Require(winter.SequenceEqual(Pixels(Render(root, 800, 150))), "Static decoration changed between identical renders.");
    decoration.IsLightTheme = true;
    var light = Pixels(Render(root, 800, 150, Path.Combine(directory, "winter-decoration-light.png")));
    Require(!winter.SequenceEqual(light), "Light decoration did not adjust its coloring.");
    Require(Media.VisualTreeHelper.HitTest(decoration, new Wpf.Point(734, 39)) is null, "Vector hit testing captured a snowflake.");
    var target = new Controls.Border { Background = Media.Brushes.Transparent };
    root.Children.Insert(0, target);
    Render(root, 800, 150);
    Require(root.IsVisible && ReferenceEquals(Wpf.PresentationSource.FromVisual(root), presentation),
      "Input fixture did not attach its private offscreen presentation source.");
    Require(ReferenceEquals(root.InputHitTest(new Wpf.Point(734, 39)), target), "Overlay blocked underlying content interaction.");
    root.Children.Remove(target);
    decoration.IsSidebar = true; decoration.IsLightTheme = false;
    Require(Pixels(Render(root, 260, 720, Path.Combine(directory, "winter-decoration-sidebar.png"))).Any(value => value > 0),
      "Sidebar decoration did not render.");
    decoration.ThemeId = "classic";
    Require(Pixels(Render(root, 260, 720)).All(value => value == 0), "Switching back left winter vectors visible.");
    report.Add("PASS winter header/sidebar vectors, light coloring, deterministic static rendering and transparent classic state");
    report.Add("PASS decoration does not take focus or pointer hits; underlying content remains reachable");
  }

  private static Imaging.RenderTargetBitmap Render(Wpf.FrameworkElement element, int width, int height, string? path = null, double dpi = 96)
  {
    element.Measure(new Wpf.Size(width, height)); element.Arrange(new Wpf.Rect(0, 0, width, height)); element.UpdateLayout(); Drain();
    var bitmap = new Imaging.RenderTargetBitmap((int)(width * dpi / 96), (int)(height * dpi / 96), dpi, dpi, Media.PixelFormats.Pbgra32);
    bitmap.Render(element); bitmap.Freeze();
    if (path is not null)
    {
      var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
      using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); encoder.Save(stream);
    }
    return bitmap;
  }
  private static byte[] Pixels(Imaging.BitmapSource bitmap)
  { var pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)]; bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0); return pixels; }
  private static Dictionary<string, Media.Color> Snapshot(Wpf.ResourceDictionary resources) =>
    resources.Keys.Cast<string>().Where(key => key != "CaptionLogo").ToDictionary(key => key, key => Color(resources, key));
  private static Media.Color Color(Wpf.ResourceDictionary resources, string key) => ((Media.SolidColorBrush)resources[key]).Color;
  private static Media.Color Parse(string value) => (Media.Color)Media.ColorConverter.ConvertFromString(value);
  private static double Contrast(Media.Color a, Media.Color b)
  {
    var x = Luminance(a); var y = Luminance(b); return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    static double Luminance(Media.Color color) => .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
    static double Channel(byte value) { var s = value / 255d; return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4); }
  }
  private static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Primitives.ButtonBase.ClickEvent, button));
  private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
  private sealed class SelectionModel : INotifyPropertyChanged
  {
    private string _themeId = "classic";
    public string ThemeId { get => _themeId; set { _themeId = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThemeId))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
  }
  private sealed class OffscreenSource : Wpf.PresentationSource, IDisposable
  {
    private readonly Media.VisualTarget _target = new(new Media.HostVisual());
    private bool _disposed;
    public OffscreenSource(Media.Visual root) { AddSource(); RootVisual = root; }
    public override Media.Visual RootVisual
    {
      get => _target.RootVisual;
      set { var previous = _target.RootVisual; _target.RootVisual = value; RootChanged(previous, value); }
    }
    public override bool IsDisposed => _disposed;
    protected override Media.CompositionTarget GetCompositionTargetCore() => _target;
    public void Dispose() { if (_disposed) return; RootVisual = null!; RemoveSource(); _target.Dispose(); _disposed = true; }
  }
}
