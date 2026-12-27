using System.Globalization;
using System.Reflection;
using System.Windows.Data;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Primitives = System.Windows.Controls.Primitives;
using Input = System.Windows.Input;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Real controls, bindings and offscreen composition only: this fixture never
// creates a Window/HWND, sends desktop input or starts a wallpaper renderer.
internal static class ManagerA10ControlsSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "STA is required.");
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var directory = Path.Combine(Path.GetTempPath(), "codex-a10-controls-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var report = new List<string>();
    try
    {
      using var fixture = new Fixture(runtime, directory);
      BindingsAndSteps(fixture, report);
      BoundsAndPendingInput(fixture, report);
      ValidationAndReset(fixture, report);
      LayoutAndThemes(fixture, report);
      Require(fixture.Model.SelectedWallpaper is not null && fixture.Model.CanApply &&
        fixture.Host.Applies == 0 && fixture.ScriptCalls == 0, "Editing advanced settings implicitly applied or started external work.");
      Require(ReferenceEquals(Wpf.PresentationSource.FromVisual(fixture.Root), fixture.Presentation),
        "The fixture left its private offscreen presentation source.");
      report.Add("PASS all advanced edits remained drafts, no client script/native apply/desktop HWND");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a10-controls-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(directory).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(directory).StartsWith("codex-a10-controls-", StringComparison.Ordinal) &&
        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0 &&
        !Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
          .Any(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0), "Unexpected fixture cleanup path.");
      Directory.Delete(directory, recursive: true);
    }
  }

  private sealed record EditorSpec(string Name, string Property, double Minimum, double Maximum, double Step, int Decimals, double Initial = 0);
  private static readonly EditorSpec[] Editors =
  {
    new("TemperatureEditor", "Temperature", -100, 100, 1, 0), new("TintEditor", "Tint", -100, 100, 1, 0),
    new("ExposureEditor", "Exposure", -5, 5, .1, 1), new("BrightnessEditor", "Brightness", -100, 100, 1, 0),
    new("ContrastEditor", "Contrast", -100, 100, 1, 0), new("HighlightsEditor", "Highlights", -100, 100, 1, 0),
    new("ShadowsEditor", "Shadows", -100, 100, 1, 0), new("WhitesEditor", "Whites", -100, 100, 1, 0),
    new("BlacksEditor", "Blacks", -100, 100, 1, 0), new("GammaEditor", "Gamma", .2, 3, .01, 2, 1),
    new("VibranceEditor", "Vibrance", -100, 100, 1, 0), new("SaturationEditor", "Saturation", -100, 100, 1, 0),
    new("HueEditor", "Hue", -180, 180, 1, 0), new("ZoomEditor", "ZoomPercent", 25, 300, 1, 1, 100),
    new("OffsetXEditor", "OffsetXPercent", -100, 100, 1, 1), new("OffsetYEditor", "OffsetYPercent", -100, 100, 1, 1),
    new("CropLeftEditor", "CropLeftPercent", 0, 45, .5, 1), new("CropRightEditor", "CropRightPercent", 0, 45, .5, 1),
    new("CropTopEditor", "CropTopPercent", 0, 45, .5, 1), new("CropBottomEditor", "CropBottomPercent", 0, 45, .5, 1),
    new("SpeedEditor", "PlaybackSpeed", .25, 3, .01, 2, 1),
  };

  private static void BindingsAndSteps(Fixture fixture, List<string> report)
  {
    foreach (var spec in Editors)
    {
      var editor = fixture.Editor(spec.Name);
      var property = typeof(ManagerViewModel).GetProperty(spec.Property)!;
      void Set(double value) { property.SetValue(fixture.Model, Convert.ChangeType(value, property.PropertyType, CultureInfo.InvariantCulture)); Drain(); }
      double Read() => Convert.ToDouble(property.GetValue(fixture.Model), CultureInfo.InvariantCulture);
      Set(spec.Initial);
      Require(editor.Minimum == spec.Minimum && editor.Maximum == spec.Maximum && editor.Step == spec.Step &&
        editor.DecimalPlaces == spec.Decimals, spec.Name + " lost its range/precision contract.");
      var binding = BindingOperations.GetBindingExpression(editor, DraftNumberSlider.ValueProperty);
      Require(binding is not null && ReferenceEquals(binding.DataItem, fixture.Model) &&
        binding.ParentBinding.Mode == BindingMode.TwoWay, spec.Name + " is not bound to the actual draft model.");
      Click(editor.IncreaseButton); Drain();
      var expected = Math.Round(spec.Initial + spec.Step, spec.Decimals, MidpointRounding.AwayFromZero);
      Require(editor.Value == expected && Read() == expected, spec.Name + " plus did not update the bound draft by one step.");
      Click(editor.DecreaseButton); Drain();
      Require(editor.Value == spec.Initial && Read() == spec.Initial, spec.Name + " minus did not reverse one step.");
      Set(spec.Initial + spec.Step * 2);
      Require(editor.Value == Math.Round(spec.Initial + spec.Step * 2, spec.Decimals, MidpointRounding.AwayFromZero) &&
        ReferenceEquals(binding, BindingOperations.GetBindingExpression(editor, DraftNumberSlider.ValueProperty)),
        spec.Name + " stepping replaced its binding or stopped external draft updates.");
      Set(spec.Initial);
    }
    var exposure = fixture.Editor("ExposureEditor");
    for (var i = 1; i <= 50; i++)
    {
      Click(exposure.IncreaseButton);
      Require(fixture.Model.Exposure == (double)(i * .1m), "Repeated 0.1 EV steps accumulated a floating tail.");
    }
    for (var i = 49; i >= 0; i--)
    {
      Click(exposure.DecreaseButton);
      Require(fixture.Model.Exposure == (double)(i * .1m), "Reverse 0.1 EV steps accumulated a floating tail.");
    }
    var gamma = fixture.Editor("GammaEditor");
    for (var i = 1; i <= 100; i++)
    {
      Click(gamma.IncreaseButton);
      Require(fixture.Model.Gamma == (double)(1m + i * .01m), "Repeated 0.01 steps accumulated a floating tail.");
    }
    for (var i = 99; i >= 0; i--)
    {
      Click(gamma.DecreaseButton);
      Require(fixture.Model.Gamma == (double)(1m + i * .01m), "Reverse 0.01 steps accumulated a floating tail.");
    }
    Controls.Slider.IncreaseSmall.Execute(null, gamma.Slider);
    Require(fixture.Model.Gamma == 1.01, "The keyboard slider command did not retain the 0.01 step.");
    Controls.Slider.DecreaseSmall.Execute(null, gamma.Slider);
    Require(fixture.Model.Gamma == 1, "The keyboard slider command did not return to the preceding draft.");
    gamma.Slider.RaiseEvent(new Input.MouseWheelEventArgs(Input.Mouse.PrimaryDevice, 0, 120)
      { RoutedEvent = Input.Mouse.MouseWheelEvent });
    Require(fixture.Model.Gamma == 1, "An unfocused advanced slider consumed the page's scroll wheel.");
    report.Add("PASS all 21 real two-way bindings, +/- click events, exact 1/0.5/0.1/0.01 steps, keyboard command and unfocused wheel");
  }

  private static void BoundsAndPendingInput(Fixture fixture, List<string> report)
  {
    var exposure = fixture.Editor("ExposureEditor");
    fixture.Model.Exposure = 5; Drain();
    Require(!exposure.IncreaseButton.IsEnabled && exposure.DecreaseButton.IsEnabled, "The upper-bound button was not disabled.");
    Edit(exposure, 4.4); Require(exposure.IncreaseButton.IsEnabled, "A pending value below the old maximum left plus unreachable.");
    Click(exposure.IncreaseButton);
    Require(fixture.Model.Exposure == 4.5 && !exposure.Editor.IsEditing, "Plus did not commit the pending value before stepping.");
    fixture.Model.Exposure = -5; Drain();
    Require(!exposure.DecreaseButton.IsEnabled, "The lower-bound button was not disabled.");
    Edit(exposure, -4.4); Click(exposure.DecreaseButton);
    Require(fixture.Model.Exposure == -4.5, "Minus did not commit a legal pending value above the old minimum.");
    fixture.Model.Exposure = 5; Drain(); Edit(exposure, 4.4);
    Key(exposure.Editor.Editor, fixture.Presentation, Input.Key.Escape);
    Require(fixture.Model.Exposure == 5 && !exposure.Editor.IsEditing && !exposure.IncreaseButton.IsEnabled,
      "Cancelling a pending edit retained stale step-button availability.");
    var gamma = fixture.Editor("GammaEditor");
    fixture.Model.Gamma = 2.99; Drain(); Click(gamma.IncreaseButton);
    Require(fixture.Model.Gamma == 3 && !gamma.IncreaseButton.IsEnabled, "Gamma did not stop cleanly at the maximum.");
    Click(gamma.IncreaseButton);
    Require(fixture.Model.Gamma == 3, "A disabled upper-bound step changed the draft.");
    var speed = fixture.Editor("SpeedEditor");
    fixture.Model.PlaybackSpeed = .25; Drain();
    Require(!speed.DecreaseButton.IsEnabled, "Playback speed below its supported minimum remained reachable.");
    Edit(speed, .26); Click(speed.DecreaseButton);
    Require(fixture.Model.PlaybackSpeed == .25 && !speed.DecreaseButton.IsEnabled, "Playback pending input did not step to the exact lower bound.");
    report.Add("PASS exact bounds, disabled controls, pending-input-before-step and Escape button-state restoration");
  }

  private static void ValidationAndReset(Fixture fixture, List<string> report)
  {
    fixture.Model.Gamma = 1.25; Drain();
    var gamma = fixture.Editor("GammaEditor");
    Edit(gamma, 4); var errors = fixture.Errors.Count;
    Click(gamma.IncreaseButton); Click(gamma.DecreaseButton);
    Controls.Slider.IncreaseSmall.Execute(null, gamma.Slider);
    Require(fixture.Model.Gamma == 1.25 && gamma.Editor.IsEditing && gamma.Editor.Editor.Text == Number(4) &&
      fixture.Errors.Count > errors && !fixture.Panel.CommitEdits(), "Invalid input was discarded, silently applied or bypassed by keyboard stepping.");
    gamma.CancelEdit(); Edit(gamma, 1.23); Click(gamma.IncreaseButton);
    Require(fixture.Model.Gamma == 1.24, "A valid typed hundredth was not used as the micro-step baseline.");
    var brightness = fixture.Editor("BrightnessEditor");
    Edit(brightness, 3.1); Click(brightness.IncreaseButton);
    Require(fixture.Model.Brightness == 0 && brightness.Editor.IsEditing, "An integer adjustment accepted fractional input.");
    brightness.CancelEdit();
    foreach (var name in new[] { "ExposureEditor", "TemperatureEditor", "TintEditor", "HighlightsEditor", "ShadowsEditor", "WhitesEditor",
      "BlacksEditor", "VibranceEditor", "CropLeftEditor", "CropRightEditor", "CropTopEditor", "CropBottomEditor" })
    {
      var editor = fixture.Editor(name); editor.Editor.BeginEdit(); editor.Editor.Editor.Text = "invalid";
      Require(!fixture.Panel.CommitEdits() && editor.Editor.IsEditing && editor.Editor.Editor.Text == "invalid",
        name + " was omitted from the panel's apply validation.");
      fixture.Panel.CancelEdits(); Require(!editor.Editor.IsEditing, name + " was omitted from panel cancellation.");
    }
    var tint = fixture.Editor("TintEditor"); Edit(tint, 23);
    Key(tint.Editor.Editor, fixture.Presentation, Input.Key.Enter);
    Require(fixture.Model.Tint == 23 && !tint.Editor.IsEditing, "Enter did not commit a valid new integer field.");
    Edit(tint, 24); Key(tint.Editor.Editor, fixture.Presentation, Input.Key.Escape);
    Require(fixture.Model.Tint == 23 && !tint.Editor.IsEditing, "Escape changed the draft instead of cancelling the edit.");
    fixture.Model.RevealPercent = 47; fixture.Model.FitMode = WallpaperFitMode.Tile;
    fixture.Model.CropTopPercent = 45; fixture.Model.CropLeftPercent = 12.5;
    fixture.Model.Temperature = 31; fixture.Model.Exposure = 1.8; fixture.Model.Highlights = -28;
    fixture.Model.Shadows = 22; fixture.Model.Whites = 11; fixture.Model.Blacks = -12; fixture.Model.Vibrance = 41;
    fixture.Model.IsMuted = false; fixture.Model.PauseWhenFullscreen = true; fixture.Model.PauseOnBattery = true;
    gamma.Editor.BeginEdit(); gamma.Editor.Editor.Text = "invalid";
    tint.Editor.BeginEdit(); tint.Editor.Editor.Text = "invalid";
    Click((Controls.Button)fixture.Panel.FindName("ResetAdvancedButton")); Drain();
    Require(fixture.ResetCount == 1 && fixture.Model.DraftPresentation ==
      (WallpaperPresentation.Default with { RevealPercent = 47, Fit = WallpaperFitMode.Tile }) &&
      Editors.All(spec => !fixture.Editor(spec.Name).Editor.IsEditing), "Global reset retained an invalid edit or changed Reveal/Fit.");
    report.Add("PASS invalid text retained, no stale-value step, all new fields validated, Enter/Escape and advanced-only reset");
  }

  private static void LayoutAndThemes(Fixture fixture, List<string> report)
  {
    var scroll = (Controls.ScrollViewer)fixture.Panel.FindName("AdvancedScrollViewer");
    var sections = new[] { "WhiteBalanceSection", "LightSection", "ColorSection", "PositionSection", "CropSection", "PlaybackSection" };
    Layout(fixture.Root);
    Require(Media.VisualTreeHelper.GetDpi(fixture.Root).DpiScaleX == 1.5 && scroll.ScrollableHeight > 500,
      "The narrow 150-percent fixture did not exercise the scrolling content.");
    foreach (var name in sections)
    {
      var section = (Controls.Expander)fixture.Panel.FindName(name); section.ApplyTemplate();
      var toggle = (Primitives.ToggleButton)section.Template.FindName("HeaderToggle", section);
      var before = scroll.ExtentHeight;
      typeof(Primitives.ToggleButton).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(toggle, null);
      Layout(fixture.Root);
      Require(!section.IsExpanded && scroll.ExtentHeight < before - 40, name + " did not collapse through its actual header control.");
      typeof(Primitives.ToggleButton).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(toggle, null);
      Layout(fixture.Root);
      Require(section.IsExpanded && Math.Abs(scroll.ExtentHeight - before) < 2, name + " did not restore its content height.");
    }
    foreach (var light in new[] { false, true })
    {
      fixture.Theme.Apply(light); Layout(fixture.Root);
      Require(scroll.ExtentWidth <= scroll.ViewportWidth + 1 && scroll.HorizontalOffset == 0,
        "Advanced settings required horizontal scrolling in a 320-DIP column.");
      foreach (var spec in Editors)
      {
        var editor = fixture.Editor(spec.Name); editor.BringIntoView(); Layout(fixture.Root);
        var viewport = Bounds(scroll, fixture.Root); viewport.Inflate(.75, .75);
        var row = Bounds(editor, fixture.Root); var minus = Bounds(editor.DecreaseButton, fixture.Root);
        var plus = Bounds(editor.IncreaseButton, fixture.Root); var slider = Bounds(editor.Slider, fixture.Root);
        var input = Bounds(editor.Editor, fixture.Root);
        Require(viewport.Contains(row),
          $"{spec.Name} could not be scrolled completely into the narrow viewport: {row}.");
        Require(minus.Width >= 27 && plus.Width >= 27 && slider.Width >= 90 &&
          minus.Right <= slider.Left + .5 && slider.Right <= plus.Left + .5 &&
          input.Left >= row.Left && input.Right <= row.Right + 1 && input.Bottom <= minus.Top + 1,
          spec.Name + " has clipped or overlapping number/step/slider controls.");
      }
      foreach (var name in sections)
      {
        var section = (Controls.Expander)fixture.Panel.FindName(name);
        var header = (Primitives.ToggleButton)section.Template.FindName("HeaderToggle", section);
        header.BringIntoView(); Layout(fixture.Root);
        var viewport = Bounds(scroll, fixture.Root); viewport.Inflate(.75, .75);
        Require(viewport.Contains(Bounds(header, fixture.Root)), name + " header is clipped.");
      }
      scroll.ScrollToTop(); Layout(fixture.Root);
      Render(fixture, "codex-a10-advanced-" + (light ? "light" : "dark") + "-150dpi-top.png");
      var reset = (Controls.Button)fixture.Panel.FindName("ResetAdvancedButton");
      reset.BringIntoView(); Layout(fixture.Root);
      var resetBounds = Bounds(reset, fixture.Root);
      var resetViewport = Bounds(scroll, fixture.Root); resetViewport.Inflate(.75, .75);
      Require(resetBounds.Width >= 200 && resetBounds.Height >= 30 && resetViewport.Contains(resetBounds),
        "The reset action is clipped at the bottom of the narrow settings column.");
      Render(fixture, "codex-a10-advanced-" + (light ? "light" : "dark") + "-150dpi-bottom.png");
    }
    report.Add("PASS all six actual expander headers, every editor reachable in 320x440 DIP at 150%, dark/light rendered pixels and full bottom action");
  }

  private static void Render(Fixture fixture, string filename)
  {
    var bitmap = new Imaging.RenderTargetBitmap(480, 660, 144, 144, Media.PixelFormats.Pbgra32);
    bitmap.Render(fixture.Root);
    var bytes = new byte[480 * 660 * 4]; bitmap.CopyPixels(bytes, 480 * 4, 0);
    var colors = new HashSet<int>();
    for (var i = 0; i < bytes.Length; i += 4) colors.Add(bytes[i] | bytes[i + 1] << 8 | bytes[i + 2] << 16);
    Require(colors.Count > 30 && bytes.Any(value => value != 0), "Advanced settings rendered an empty or flat bitmap.");
    var background = ((Media.SolidColorBrush)fixture.Root.FindResource("SurfaceBrush")).Color;
    Require(bytes[0] == background.B && bytes[1] == background.G && bytes[2] == background.R,
      "The offscreen control did not render its current manager theme.");
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    using var stream = File.Create(Path.Combine(Path.GetTempPath(), filename)); encoder.Save(stream);
  }
  private static Wpf.Rect Bounds(Wpf.FrameworkElement child, Wpf.FrameworkElement parent) =>
    child.TransformToAncestor(parent).TransformBounds(new Wpf.Rect(0, 0, child.ActualWidth, child.ActualHeight));
  private static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Primitives.ButtonBase.ClickEvent));
  private static string Number(double value) => value.ToString(CultureInfo.CurrentCulture);
  private static void Edit(DraftNumberSlider editor, double value) { editor.Editor.BeginEdit(); editor.Editor.Editor.Text = Number(value); }
  private static void Key(Wpf.UIElement editor, Wpf.PresentationSource source, Input.Key key) =>
    editor.RaiseEvent(new Input.KeyEventArgs(Input.Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Input.Keyboard.PreviewKeyDownEvent });
  private static void Layout(Wpf.FrameworkElement root)
  {
    root.Measure(new Wpf.Size(320, 440)); root.Arrange(new Wpf.Rect(0, 0, 320, 440)); root.UpdateLayout(); Drain(); root.UpdateLayout();
  }
  private static void Drain()
  {
    var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
    Dispatcher.PushFrame(frame);
  }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

  private sealed class Fixture : IDisposable
  {
    public Controls.Border Root { get; } = new() { UseLayoutRounding = true, SnapsToDevicePixels = true };
    public AdvancedWallpaperPanel Panel { get; } = new();
    public ManagerTheme Theme { get; } = new(false);
    public ManagerViewModel Model { get; }
    public FakeHost Host { get; } = new();
    public OffscreenSource Presentation { get; }
    public List<string> Errors { get; } = new();
    public int ScriptCalls { get; private set; }
    public int ResetCount { get; private set; }
    public Fixture(RuntimeProvisioner runtime, string directory)
    {
      var library = Path.Combine(directory, "library"); Directory.CreateDirectory(library);
      var imagePath = Path.Combine(library, "selected.png");
      var image = Imaging.BitmapSource.Create(1, 1, 96, 96, Media.PixelFormats.Bgra32, null, new byte[] { 20, 110, 180, 255 }, 4); image.Freeze();
      var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(image));
      using (var file = File.Create(imagePath)) encoder.Save(file);
      var store = new SettingsStore(Path.Combine(directory, "settings.json")); store.Save(new AppSettings { LibraryPath = library });
      Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
      { ScriptCalls++; throw new InvalidOperationException("Advanced controls attempted to execute a client command."); }
      var service = new DreamSkinService(runtime, Execute, Host, Path.Combine(directory, "native-cache"), clientRunningProbe: () => true);
      Model = new ManagerViewModel(service, store, enableStartupIntegration: false, enableAutoRender: false);
      Model.SelectedWallpaper = new WallpaperCard(new WallpaperItem(imagePath, "Fixture", ".png", WallpaperKind.Image,
        new FileInfo(imagePath).Length, File.GetLastWriteTimeUtc(imagePath))) { Thumbnail = image };
      Root.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
      Theme.Register(Root.Resources); Root.SetResourceReference(Controls.Border.BackgroundProperty, "SurfaceBrush");
      Root.SetResourceReference(Wpf.Documents.TextElement.ForegroundProperty, "TextBrush");
      Wpf.Documents.TextElement.SetFontFamily(Root, new Media.FontFamily("Segoe UI Variable, Microsoft YaHei UI"));
      Wpf.Documents.TextElement.SetFontSize(Root, 13);
      Root.DataContext = Model; Root.Child = Panel;
      Panel.ValidationFailed += (_, message) => Errors.Add(message);
      Panel.ResetRequested += (_, _) => { ResetCount++; Model.ResetAdvancedSettings(); };
      Presentation = new OffscreenSource(Root);
      Media.VisualTreeHelper.SetRootDpi(Root, new Wpf.DpiScale(1.5, 1.5));
      Layout(Root);
      Require(Root.IsVisible, "The controls were not attached to their offscreen composition source.");
    }
    public DraftNumberSlider Editor(string name) => (DraftNumberSlider)Panel.FindName(name);
    public void Dispose() { Presentation.Dispose(); Model.Dispose(); Drain(); }
  }

  private sealed class FakeHost : IWallpaperHost
  {
    public bool IsActive => false;
    public bool IsPaused => false;
    public int RevealPercent => 25;
    public int Applies { get; private set; }
    public Task ApplyAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> officialExecutables,
      CancellationToken cancellationToken, WallpaperPresentation? presentation = null)
    { Applies++; throw new InvalidOperationException("Advanced controls attempted a native apply."); }
    public void SetReveal(int percent) { }
    public void Pause() { }
    public void Resume() { }
    public void Remove() { }
    public void Dispose() { }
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
