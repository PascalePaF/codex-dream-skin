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
  public ManagerTheme(bool isLight) => IsLight = isLight;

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

  public void Apply(bool isLight)
  {
    if (IsLight == isLight) return;
    IsLight = isLight;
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
    WriteBrushes(resources, IsLight);
  }

  internal static void WriteBrushes(ResourceDictionary resources, bool light)
  {
    foreach (var (key, brush) in light ? LightBrushes : DarkBrushes) resources[key] = brush;
  }

  private static readonly (string Key, string Dark, string Light)[] Colors =
  {
    ("CanvasBrush", "#141517", "#F4F3F0"),
    ("SurfaceBrush", "#1B1D20", "#EBE9E4"),
    ("RaisedBrush", "#23262A", "#FFFFFF"),
    ("HoverBrush", "#2C3037", "#E3E4E7"),
    ("LineBrush", "#343840", "#D4D1C9"),
    ("TextBrush", "#F1F2F4", "#1B1C1E"),
    ("MutedBrush", "#A3A8B2", "#55585E"),
    ("AccentBrush", "#6BA4F8", "#1E40AF"),
    ("SelectionBrush", "#23334B", "#E4EBFB"),
    ("BrandTextBrush", "#B9D3FF", "#233E8E"),
    ("CaptionBrush", "#181A1D", "#F4F3F0"),
    ("CardBorderBrush", "#353941", "#D5D3CD"),
    ("ErrorBrush", "#F49B95", "#A62626"),
    ("DangerBrush", "#A23C43", "#A52D35"),
    ("SuccessBrush", "#24784E", "#256B48"),
    ("OnAccentBrush", "#0E141F", "#FFFFFF"),
    ("FocusBrush", "#A9C9FF", "#1E40AF"),
    ("CardSurfaceBrush", "#202226", "#FFFFFF"),
    ("ImportLocalBorderBrush", "#2B5448", "#B3D6CB"),
    ("ImportWorkshopBorderBrush", "#454169", "#C5BFE3"),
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
    ("ImportLocalBrush", "#162924", "#E6F2EE"),
    ("ImportLocalTextBrush", "#7DD3BC", "#165B4C"),
    ("ImportWorkshopBrush", "#1F1D33", "#ECEAF7"),
    ("ImportWorkshopTextBrush", "#C0BAFF", "#43388A"),
    ("ProgressBrush", "#6BA4F8", "#2458C4"),
    ("ProgressTrackBrush", "#2D3543", "#DAE0EC"),
    ("ScrollThumbBrush", "#626873", "#92959A"),
    ("ThumbOutlineBrush", "#141517", "#FFFFFF"),
    ("PreviewCanvasBrush", "#101113", "#101113"),
    ("ResourceNormalBrush", "#6EE7A0", "#157347"),
    ("ResourceElevatedBrush", "#7BB3FF", "#1D56B8"),
    ("ResourceHighBrush", "#F7B267", "#A84B08"),
    ("ResourceCriticalBrush", "#FF8A93", "#C42432"),
  };

  // Main windows, dialogs and controls share immutable brushes in each mode.
  internal static readonly IReadOnlyDictionary<string, SolidColorBrush> DarkBrushes = CreateBrushes(false);
  private static readonly Dictionary<string, SolidColorBrush> LightBrushes = CreateBrushes(true);

  private static Dictionary<string, SolidColorBrush> CreateBrushes(bool light) => Colors.ToDictionary(entry => entry.Key, entry =>
  {
    var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(light ? entry.Light : entry.Dark);
    var brush = new SolidColorBrush(color);
    brush.Freeze();
    return brush;
  });
}

// Standalone controls get the same default palette as the manager at runtime.
public sealed class ManagerDefaultColors : ResourceDictionary
{
  public ManagerDefaultColors() => ManagerTheme.WriteBrushes(this, false);
}
