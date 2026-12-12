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
    ("CanvasBrush", "#101419", "#F3F6F9"),
    ("SurfaceBrush", "#161D24", "#FFFFFF"),
    ("RaisedBrush", "#202A34", "#F3F6F8"),
    ("HoverBrush", "#26333F", "#EAF0F4"),
    ("LineBrush", "#303C47", "#DBE3E9"),
    ("TextBrush", "#F0F6FA", "#172932"),
    ("MutedBrush", "#A7B7C4", "#526675"),
    ("AccentBrush", "#55D9BE", "#007863"),
    ("SelectionBrush", "#153F3D", "#DCF4ED"),
    ("BrandTextBrush", "#86EBD5", "#005F50"),
    ("CaptionBrush", "#161D24", "#FFFFFF"),
    ("CardBorderBrush", "#313D48", "#DCE4E9"),
    ("ErrorBrush", "#F49B95", "#A62626"),
    ("DangerBrush", "#AA3D51", "#B63550"),
    ("SuccessBrush", "#217850", "#207451"),
    ("OnAccentBrush", "#052721", "#FFFFFF"),
    ("FocusBrush", "#83EBDA", "#007863"),
    ("CardSurfaceBrush", "#1A222B", "#FFFFFF"),
    ("ImportLocalBorderBrush", "#285952", "#BBE3D9"),
    ("ImportWorkshopBorderBrush", "#4A4569", "#DCD6F7"),
    ("OnColorBrush", "#FFFFFF", "#FFFFFF"),
    ("StatusSuccessBrush", "#14372F", "#E7F7EF"),
    ("StatusSuccessTextBrush", "#98E4B7", "#17613B"),
    ("StatusSuccessDotBrush", "#42D47E", "#20AC62"),
    ("StatusErrorBrush", "#542832", "#FADDE2"),
    ("StatusErrorTextBrush", "#FFC5CD", "#8D1F31"),
    ("StatusErrorDotBrush", "#FF657D", "#E13F57"),
    ("StatusInactiveBrush", "#252F3B", "#EDF2F6"),
    ("StatusInactiveTextBrush", "#B6BFCD", "#5A6677"),
    ("StatusInactiveDotBrush", "#8994A6", "#7A8798"),
    ("StatusPausedBrush", "#4A3C20", "#FFF0CB"),
    ("StatusPausedTextBrush", "#EEC875", "#845B14"),
    ("StatusPausedDotBrush", "#F6C75B", "#D79B1F"),
    ("ImportLocalBrush", "#153631", "#DFF5F0"),
    ("ImportLocalTextBrush", "#92EBD7", "#065F51"),
    ("ImportWorkshopBrush", "#292743", "#EFEAFC"),
    ("ImportWorkshopTextBrush", "#CDC3FF", "#54429C"),
    ("ProgressBrush", "#6BA4F8", "#2458C4"),
    ("ProgressTrackBrush", "#303F4D", "#DDE6EE"),
    ("ScrollThumbBrush", "#556879", "#ACBBC6"),
    ("ThumbOutlineBrush", "#141517", "#FFFFFF"),
    ("PreviewCanvasBrush", "#0E141A", "#E6EBF0"),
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
