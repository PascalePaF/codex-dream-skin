using System.Windows;
using System.Windows.Media;
using System.Windows.Interop;
using System.Runtime.InteropServices;

namespace CodexDreamSkin.Manager;

// One palette belongs to one manager window and its dialogs. It never changes
// the official client's appearance or the operating-system theme.
internal sealed class ManagerTheme
{
  private readonly List<WeakReference<ResourceDictionary>> _resources = new();
  private readonly List<WeakReference<System.Windows.Window>> _windows = new();
  public bool IsLight { get; private set; }
  public string ThemeId { get; private set; }
  public const string ClassicId = "classic";
  public const string WinterId = "winter";

  public ManagerTheme(bool isLight, string themeId = ClassicId)
  { IsLight = isLight; ThemeId = NormalizeThemeId(themeId); }

  public static string NormalizeThemeId(string? themeId) =>
    string.Equals(themeId, WinterId, StringComparison.Ordinal) ? WinterId : ClassicId;

  public void Register(System.Windows.Window window)
  {
    Register(window.Resources);
    _windows.RemoveAll(reference => !reference.TryGetTarget(out _));
    if (_windows.Any(reference => reference.TryGetTarget(out var existing) && ReferenceEquals(existing, window))) return;
    _windows.Add(new WeakReference<System.Windows.Window>(window));
    window.SourceInitialized += (_, _) => UpdateTitleBar(window);
    UpdateTitleBar(window);
  }

  public void Register(ResourceDictionary resources)
  {
    _resources.RemoveAll(reference => !reference.TryGetTarget(out _));
    if (!_resources.Any(reference => reference.TryGetTarget(out var existing) && ReferenceEquals(existing, resources)))
      _resources.Add(new WeakReference<ResourceDictionary>(resources));
    WritePalette(resources);
  }

  public void Apply(bool isLight) => Apply(isLight, ThemeId);

  public void Apply(bool isLight, string themeId)
  {
    IsLight = isLight;
    ThemeId = NormalizeThemeId(themeId);
    _resources.RemoveAll(reference => !reference.TryGetTarget(out _));
    foreach (var reference in _resources)
      if (reference.TryGetTarget(out var resources)) WritePalette(resources);
    _windows.RemoveAll(reference => !reference.TryGetTarget(out _));
    foreach (var reference in _windows)
      if (reference.TryGetTarget(out var window)) UpdateTitleBar(window);
  }

  private void UpdateTitleBar(System.Windows.Window window)
  {
    // Reading Handle never creates a native window; hidden layout fixtures stay
    // completely off screen, and an unopened dialog does not allocate a handle.
    var handle = new WindowInteropHelper(window).Handle;
    if (handle == IntPtr.Zero) return;
    var dark = IsLight ? 0 : 1;
    DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
  }

  [DllImport("dwmapi.dll")]
  private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

  private void WritePalette(ResourceDictionary resources)
  {
    resources["CaptionLogo"] = BrandResources.CaptionLogo(IsLight);
    Write(Colors);
    if (ThemeId == WinterId) Write(WinterColors);
    Write(ThemeId == WinterId ? WinterExtras : ClassicExtras);
    void Write((string Key, string Dark, string Light)[] colors)
    {
      foreach (var (key, dark, light) in colors)
      {
        var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(IsLight ? light : dark);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
      }
    }
  }

  private static readonly (string Key, string Dark, string Light)[] Colors =
  {
    ("CanvasBrush", "#101416", "#F4F6F5"),
    ("SurfaceBrush", "#191E20", "#FFFFFF"),
    ("RaisedBrush", "#232B2D", "#EDF1EF"),
    ("HoverBrush", "#2C3739", "#E1EAE6"),
    ("LineBrush", "#303B3D", "#D8E1DD"),
    ("TextBrush", "#F0F5F3", "#202C28"),
    ("MutedBrush", "#A2B2AD", "#586C64"),
    ("AccentBrush", "#16816F", "#087A68"),
    ("SelectionBrush", "#1D3B33", "#E0F1EA"),
    ("BrandTextBrush", "#8CDEC7", "#116B58"),
    ("CaptionBrush", "#141A1C", "#FFFFFF"),
    ("CardBorderBrush", "#263133", "#E2E8E4"),
    ("ErrorBrush", "#FF9AA5", "#B62F42"),
    ("DangerBrush", "#A93446", "#BD3045"),
    ("SuccessBrush", "#278458", "#20814E"),
    ("OnColorBrush", "#FFFFFF", "#FFFFFF"),
    ("StatusSuccessBrush", "#173E2E", "#DCF2E5"),
    ("StatusSuccessTextBrush", "#98E4B7", "#17613B"),
    ("StatusSuccessDotBrush", "#42D47E", "#20AC62"),
    ("StatusErrorBrush", "#542832", "#FADDE2"),
    ("StatusErrorTextBrush", "#FFC5CD", "#8D1F31"),
    ("StatusErrorDotBrush", "#FF657D", "#E13F57"),
    ("StatusInactiveBrush", "#2B303A", "#E5EAF1"),
    ("StatusInactiveTextBrush", "#B6BFCD", "#5A6677"),
    ("StatusInactiveDotBrush", "#8994A6", "#7A8798"),
    ("StatusPausedBrush", "#4A3C20", "#FFF0CB"),
    ("StatusPausedTextBrush", "#EEC875", "#845B14"),
    ("StatusPausedDotBrush", "#F6C75B", "#D79B1F"),
    ("ImportLocalBrush", "#274B70", "#DCEBFB"),
    ("ImportLocalTextBrush", "#BEDCFF", "#214F7C"),
    ("ImportWorkshopBrush", "#4E3C68", "#EAE0FA"),
    ("ImportWorkshopTextBrush", "#E5CBFF", "#63428F"),
    ("ProgressBrush", "#4799F6", "#2578D7"),
    ("ProgressTrackBrush", "#283140", "#DCE5F0"),
    ("ScrollThumbBrush", "#526560", "#9AACA3"),
    ("ThumbOutlineBrush", "#F0F5F3", "#FFFFFF"),
    ("PreviewCanvasBrush", "#080D0E", "#080D0E"),
  };

  // Semantic success/error/warning colors deliberately retain the classic
  // palette. The winter accent is blue, not a replacement for status meaning.
  private static readonly (string Key, string Dark, string Light)[] WinterColors =
  {
    ("CanvasBrush", "#0B1B30", "#EDF6FD"),
    ("SurfaceBrush", "#102941", "#FCFEFF"),
    ("RaisedBrush", "#183A54", "#E1EFF9"),
    ("HoverBrush", "#224C69", "#D4E8F7"),
    ("LineBrush", "#2C536D", "#BACFDF"),
    ("TextBrush", "#F0F7FE", "#142F47"),
    ("MutedBrush", "#ADC6DB", "#4D6780"),
    ("AccentBrush", "#1D6EAA", "#156BA2"),
    ("SelectionBrush", "#214F6D", "#D3EAF9"),
    ("BrandTextBrush", "#A5DCFF", "#155D8B"),
    ("CaptionBrush", "#0D2238", "#F7FBFF"),
    ("CardBorderBrush", "#23445F", "#CDDFEC"),
    ("ProgressBrush", "#68C5F6", "#217DB9"),
    ("ProgressTrackBrush", "#1B3D59", "#CCDFEE"),
    ("ScrollThumbBrush", "#628DA9", "#8DAAC0"),
  };

  private static readonly (string Key, string Dark, string Light)[] ClassicExtras =
  {
    ("ThemeDecorationBrush", "#00000000", "#00000000"),
    ("ThemeDecorationSoftBrush", "#00000000", "#00000000"),
    ("ThemeCardBrush", "#191E20", "#FFFFFF"),
    ("ThemeCardBorderBrush", "#303B3D", "#D8E1DD"),
    ("ThemeCardSelectedBrush", "#1D3B33", "#E0F1EA"),
    ("ThemeCardSelectedTextBrush", "#8CDEC7", "#116B58"),
    ("ThemePreviewSkyBrush", "#304D48", "#A5CDBF"),
    ("ThemePreviewSnowBrush", "#738F80", "#E0EBDF"),
  };

  private static readonly (string Key, string Dark, string Light)[] WinterExtras =
  {
    ("ThemeDecorationBrush", "#629AD7F5", "#6678AFCB"),
    ("ThemeDecorationSoftBrush", "#24569FCC", "#227AB9DF"),
    ("ThemeCardBrush", "#102941", "#FCFEFF"),
    ("ThemeCardBorderBrush", "#2C536D", "#BACFDF"),
    ("ThemeCardSelectedBrush", "#153D5C", "#DDEFFB"),
    ("ThemeCardSelectedTextBrush", "#B3E3FF", "#155D8B"),
    ("ThemePreviewSkyBrush", "#24537A", "#9FCFEA"),
    ("ThemePreviewSnowBrush", "#A9D3E8", "#F5FBFF"),
  };
}
