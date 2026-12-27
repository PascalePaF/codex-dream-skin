using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Primitives = System.Windows.Controls.Primitives;
using Input = System.Windows.Input;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// All input below is raised on a private control tree. No Window/HWND, OS
// input, client process or live wallpaper is created by these fixtures.
internal static class ManagerA11ControlsSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "STA is required.");
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var directory = Path.Combine(Path.GetTempPath(), "codex-a11-controls-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var report = new List<string>();
    try
    {
      using (var fixture = new Fixture(runtime, Path.Combine(directory, "buttons"))) ButtonHistory(fixture, report);
      using (var fixture = new Fixture(runtime, Path.Combine(directory, "crop"))) CropHistory(fixture, report);
      using (var fixture = new Fixture(runtime, Path.Combine(directory, "drag"))) DragHistory(fixture, report);
      using (var fixture = new Fixture(runtime, Path.Combine(directory, "interrupt"))) InterruptedGesture(fixture, report);
      using (var fixture = new Fixture(runtime, Path.Combine(directory, "layout"))) FixedFooter(fixture, report);
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a11-controls-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(directory).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(directory).StartsWith("codex-a11-controls-", StringComparison.Ordinal) &&
        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0 &&
        !Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
          .Any(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0), "Unexpected fixture cleanup path.");
      Directory.Delete(directory, recursive: true);
    }
  }

  private static void ButtonHistory(Fixture fixture, List<string> report)
  {
    Require(!fixture.Undo.IsEnabled && !fixture.Redo.IsEnabled && !fixture.Model.CanUndo && !fixture.Model.CanRedo,
      "An untouched draft already exposes undo/redo.");
    Require(fixture.Undo.ToolTip?.ToString()?.Contains("Ctrl+Z", StringComparison.Ordinal) == true &&
      fixture.Redo.ToolTip?.ToString()?.Contains("Ctrl+Y", StringComparison.Ordinal) == true,
      "The fixed history controls lost their keyboard hints.");
    var brightness = fixture.Editor("BrightnessEditor");
    Click(brightness.IncreaseButton); Drain();
    Require(fixture.Model.Brightness == 1 && fixture.Undo.IsEnabled && !fixture.Redo.IsEnabled,
      "A step did not enable the actual undo button binding.");
    Click(brightness.IncreaseButton); Drain();
    Require(fixture.Model.Brightness == 2, "A second + step did not change the draft.");
    Click(fixture.Undo); Drain();
    Require(fixture.Model.Brightness == 1 && fixture.Undo.IsEnabled && fixture.Redo.IsEnabled,
      "Undo grouped separate + clicks together or did not update both buttons.");
    Click(fixture.Undo); Drain();
    Require(fixture.Model.Brightness == 0 && !fixture.Undo.IsEnabled && fixture.Redo.IsEnabled,
      "The second undo did not return to the initial settings.");
    var undoRequests = fixture.UndoRequests; Click(fixture.Undo);
    Require(fixture.UndoRequests == undoRequests, "A disabled history control dispatched an undo request.");
    Click(fixture.Redo); Drain(); Require(fixture.Model.Brightness == 1, "Redo skipped a single adjustment.");
    Click(fixture.Redo); Drain();
    Require(fixture.Model.Brightness == 2 && fixture.Undo.IsEnabled && !fixture.Redo.IsEnabled,
      "Redo did not restore the last settings and availability.");
    var gamma = fixture.Editor("GammaEditor"); gamma.Editor.BeginEdit(); gamma.Editor.Editor.Text = "invalid";
    Require(fixture.Panel.HasPendingTextEdit && !fixture.Panel.CommitEdits(), "Pending invalid text was not visible to the shortcut/apply owner.");
    fixture.Panel.CancelEdits(); Require(!fixture.Panel.HasPendingTextEdit, "Panel cancellation retained pending text state.");
    fixture.AssertNoExternalWork();
    report.Add("PASS real VM undo/redo bindings, one history step per +/- click, disabled actions, hints and pending-text contract");
  }

  private static void CropHistory(Fixture fixture, List<string> report)
  {
    var model = fixture.Model;
    var card = model.SelectedWallpaper;
    var panel = fixture.Panel;
    var picker = panel.CropFitSelector;
    var reset = panel.ResetCropButton;
    picker.BringIntoView(); Layout(fixture.Root);
    Require(!reset.IsEnabled && picker.Items.Count == ManagerViewModel.FitChoices.Count &&
      Equals(picker.SelectedValue, model.FitMode), "Fit and crop controls did not start with the current draft.");
    model.ZoomPercent = 145; model.OffsetYPercent = -8; model.IsMuted = false; model.PlaybackSpeed = 1.25;
    var before = model.DraftPresentation;
    foreach (var mode in Enum.GetValues<WallpaperFitMode>())
    {
      picker.SetCurrentValue(Primitives.Selector.SelectedValueProperty, mode); Drain();
      Require(model.DraftPresentation == before with { Fit = mode } && panel.FitPreviewHint.Text == model.FitPreviewHint &&
        panel.FitPreviewHint.Text.Length > 0 && model.SelectedWallpaper == card, "Fit preview changed other parameters or selected media.");
    }
    model.FitMode = WallpaperFitMode.SmartFill; Drain();
    var initial = model.DraftPresentation;
    var autoHint = panel.FitPreviewHint.Text;
    var left = fixture.Editor("CropLeftEditor"); left.BringIntoView(); Layout(fixture.Root);
    var thumb = Thumb(left); Start(thumb); Delta(thumb, 13); Delta(thumb, 9); Complete(thumb); Drain();
    var afterDrag = model.DraftPresentation;
    Require(afterDrag.CropLeftPercent > 0 && afterDrag.CropLeftPercent % .5 == 0 && reset.IsEnabled &&
      panel.FitPreviewHint.Text != autoHint, "Manual crop did not take over from automatic edges.");
    Click(fixture.Undo); Drain();
    Require(model.DraftPresentation == initial && !reset.IsEnabled && panel.FitPreviewHint.Text == autoHint,
      "A crop gesture did not undo as a single edit.");
    Click(fixture.Redo); Drain(); Require(model.DraftPresentation == afterDrag, "Crop drag redo changed placement.");
    model.CropRightPercent = 45; model.CropTopPercent = 12.5; model.CropBottomPercent = 3;
    var crop = model.DraftPresentation;
    Click(reset); Drain();
    Require(model.DraftPresentation == initial && !reset.IsEnabled && !model.HasManualCrop, "Reset affected unrelated parameters.");
    Click(fixture.Undo); Drain();
    Require(model.DraftPresentation == crop && reset.IsEnabled, "One undo failed to restore all four sides.");
    model.SelectedWallpaper = fixture.OtherWallpaper; Drain();
    Require(model.DraftPresentation == WallpaperPresentation.Default && !reset.IsEnabled && !model.CanUndo, "Crop leaked to another wallpaper.");
    model.SelectedWallpaper = card; Drain(); Click(fixture.Redo); Drain();
    Require(model.DraftPresentation == initial && !reset.IsEnabled, "Reselecting the wallpaper lost crop history.");
    fixture.AssertNoExternalWork();
    report.Add("PASS seven fit previews, grouped crop drag, one-step four-edge reset, per-wallpaper history and unchanged playback");
  }

  private static void DragHistory(Fixture fixture, List<string> report)
  {
    var editor = fixture.Editor("BrightnessEditor");
    editor.BringIntoView(); Layout(fixture.Root);
    var thumb = Thumb(editor);
    var directStarts = 0; var directEnds = 0;
    editor.EditStarted += (_, _) => directStarts++;
    editor.EditCompleted += (_, _) => directEnds++;
    Start(thumb); Start(thumb);
    Require(editor.IsEditingGesture && directStarts == 1 && fixture.EditStarts == 1 && fixture.EditEnds == 0,
      "One thumb gesture emitted duplicate begin events.");
    var before = fixture.Model.Brightness;
    Delta(thumb, 7); var first = fixture.Model.Brightness;
    Delta(thumb, 7); var second = fixture.Model.Brightness;
    Delta(thumb, 7); var final = fixture.Model.Brightness;
    Require(first > before && second > first && final > second, "Real thumb drag deltas did not reach the live draft binding.");
    Complete(thumb); Drain();
    Require(!editor.IsEditingGesture && directEnds == 1 && fixture.EditEnds == 1 && fixture.Undo.IsEnabled,
      "A completed drag did not close exactly one history edit.");
    Click(fixture.Undo); Drain();
    Require(fixture.Model.Brightness == before && !fixture.Model.CanUndo && fixture.Model.CanRedo,
      "A continuous drag created multiple undo steps instead of one starting snapshot.");
    Click(fixture.Redo); Drain(); Require(fixture.Model.Brightness == final, "Redo did not restore the complete drag result.");

    // Thumb cancellation retains the last live slider value, but must close
    // its group so the next edit cannot merge into it.
    var prior = fixture.Model.Brightness;
    Start(thumb); Delta(thumb, 6); Complete(thumb, cancelled: true); Drain();
    Require(fixture.Model.Brightness > prior && directStarts == 2 && directEnds == 2 && !editor.IsEditingGesture,
      "A cancelled drag was not paired with completion.");
    Click(fixture.Undo); Drain(); Require(fixture.Model.Brightness == prior, "A cancelled drag swallowed the preceding history step.");

    Start(thumb); Delta(thumb, 6);
    thumb.RaiseEvent(new Input.MouseEventArgs(Input.Mouse.PrimaryDevice, 0) { RoutedEvent = Input.Mouse.LostMouseCaptureEvent });
    Require(directStarts == 3 && directEnds == 3 && !editor.IsEditingGesture,
      "Lost capture left a settings gesture open.");
    Complete(thumb); Complete(thumb, cancelled: true);
    Require(directEnds == 3 && fixture.EditEnds == 3, "A late completion ended the same gesture twice.");

    Start(thumb); Delta(thumb, 6); editor.RaiseEvent(new Wpf.RoutedEventArgs(Wpf.FrameworkElement.UnloadedEvent));
    Require(directStarts == 4 && directEnds == 4 && !editor.IsEditingGesture, "Unloading left a settings gesture open.");
    Complete(thumb);
    Start(thumb); Delta(thumb, 6); editor.Visibility = Wpf.Visibility.Collapsed; Drain();
    Require(directStarts == 5 && directEnds == 5 && !editor.IsEditingGesture, "Hiding a settings row left a settings gesture open.");
    Complete(thumb); editor.Visibility = Wpf.Visibility.Visible; Layout(fixture.Root);
    Start(thumb); editor.IsEnabled = false;
    Require(directStarts == 6 && directEnds == 6 && !editor.IsEditingGesture, "Disabling a settings row left a settings gesture open.");
    Complete(thumb); editor.IsEnabled = true;

    var gamma = fixture.Editor("GammaEditor"); gamma.BringIntoView(); Layout(fixture.Root);
    gamma.Editor.BeginEdit(); gamma.Editor.Editor.Text = "invalid";
    var priorStarts = fixture.EditStarts; Start(Thumb(gamma));
    Require(!gamma.IsEditingGesture && fixture.EditStarts == priorStarts && gamma.Editor.IsEditing &&
      gamma.Editor.Editor.Text == "invalid", "Starting a drag discarded pending invalid input or began an unbalanced history edit.");
    fixture.Panel.CancelEdits();
    var beforeClick = fixture.EditStarts;
    editor.Slider.SetCurrentValue(Controls.Slider.ValueProperty, editor.Slider.ValueForTrackPoint(new Wpf.Point(20, 7)));
    Click(editor.IncreaseButton); Controls.Slider.IncreaseSmall.Execute(null, editor.Slider);
    Require(fixture.EditStarts == beforeClick && fixture.EditStarts == fixture.EditEnds && directStarts == directEnds,
      "A point/keyboard/button edit started an open drag group.");
    fixture.AssertNoExternalWork();
    report.Add("PASS real Thumb delta coalescing, one undo/redo per drag, cancellation, lost capture, unload/hide/disable and no duplicate end");
  }

  private static void InterruptedGesture(Fixture fixture, List<string> report)
  {
    var editor = fixture.Editor("BrightnessEditor"); editor.BringIntoView(); Layout(fixture.Root);
    var thumb = Thumb(editor); var cancellations = 0;
    thumb.DragCompleted += (_, args) => { if (args.Canceled) cancellations++; };
    BeginLogicalDrag(thumb); Delta(thumb, 12);
    Require(thumb.IsDragging && editor.IsEditingGesture && fixture.Model.Brightness > 0,
      "The interruption fixture did not enter an actual Thumb drag state.");
    fixture.Panel.EndEditingGestures(); fixture.Panel.EndEditingGestures();
    Require(!thumb.IsDragging && !editor.IsEditingGesture && cancellations == 1 && fixture.EditStarts == 1 && fixture.EditEnds == 1,
      "Ending a UI edit failed to cancel the Thumb itself or emitted multiple completion events.");
    fixture.Model.UndoSettings(); Drain();
    Require(fixture.Model.Brightness == 0 && !fixture.Model.CanUndo, "Undo during a drag did not restore its single starting snapshot.");
    Complete(thumb);
    Require(fixture.EditEnds == 1, "The interrupted gesture's delayed mouse-up ended a later history edit.");
    Click(editor.IncreaseButton); fixture.Model.UndoSettings(); Drain();
    Require(fixture.Model.Brightness == 0 && !fixture.Model.CanUndo, "An adjustment after interruption merged into the cancelled gesture.");

    BeginLogicalDrag(thumb); Delta(thumb, 9);
    fixture.Model.SelectedWallpaper = fixture.OtherWallpaper; Drain();
    Require(!thumb.IsDragging && !editor.IsEditingGesture && cancellations == 2 &&
      fixture.Model.Brightness == 0 && !fixture.Model.CanUndo,
      "Switching wallpaper retained the old thumb drag or contaminated the new wallpaper's settings history.");
    var ends = fixture.EditEnds; Complete(thumb);
    Require(fixture.EditEnds == ends && !fixture.Model.CanUndo, "A late old-wallpaper completion reached the new wallpaper's history.");
    foreach (var name in EditorNames)
    {
      var otherEditor = fixture.Editor(name); otherEditor.BringIntoView(); Layout(fixture.Root);
      Start(Thumb(otherEditor)); Require(otherEditor.IsEditingGesture, name + " did not begin its fixture edit.");
      fixture.Panel.EndEditingGestures();
      Require(!otherEditor.IsEditingGesture && fixture.EditStarts == fixture.EditEnds, name + " was omitted from bulk gesture completion.");
    }
    fixture.AssertNoExternalWork();
    report.Add("PASS active Thumb.CancelDrag before undo/selection change, idempotent completion, late-event isolation and all 21 editors terminated");
  }

  private static void FixedFooter(Fixture fixture, List<string> report)
  {
    var scroll = fixture.Scroll; var bar = fixture.Bar;
    Require(Media.VisualTreeHelper.GetDpi(fixture.Root).DpiScaleX == 1.5 && scroll.ScrollableHeight > 500,
      "The fixture is not a narrow, scrollable 150-percent layout.");
    var baseline = Bounds(bar, fixture.Root); var undoBounds = Bounds(fixture.Undo, fixture.Root); var redoBounds = Bounds(fixture.Redo, fixture.Root);
    Require(baseline.Bottom == fixture.Root.ActualHeight && baseline.Height >= 50 &&
      Bounds(scroll, fixture.Root).Bottom <= baseline.Top + .5 &&
      !Ancestors(bar).OfType<Controls.ScrollViewer>().Any() &&
      undoBounds.Width >= 130 && redoBounds.Width >= 130 && undoBounds.Height >= 35 && redoBounds.Height >= 35 &&
      undoBounds.Right < redoBounds.Left && baseline.Contains(undoBounds) && baseline.Contains(redoBounds),
      "The history bar is not a separate, fully visible two-button footer.");
    foreach (var light in new[] { false, true })
    {
      fixture.Theme.Apply(light); Layout(fixture.Root);
      foreach (var ratio in new[] { 0d, .25, .5, .75, 1 })
      {
        scroll.ScrollToVerticalOffset(scroll.ScrollableHeight * ratio); Layout(fixture.Root);
        Require(Bounds(bar, fixture.Root) == baseline && Bounds(fixture.Undo, fixture.Root) == undoBounds &&
          Bounds(fixture.Redo, fixture.Root) == redoBounds, "Scrolling moved or clipped the fixed history actions.");
      }
      foreach (var name in EditorNames)
      {
        var editor = fixture.Editor(name); editor.BringIntoView(); Layout(fixture.Root);
        var viewport = Bounds(scroll, fixture.Root); viewport.Inflate(.75, .75);
        Require(viewport.Contains(Bounds(editor, fixture.Root)), name + " cannot be fully reached above the fixed footer.");
        var increase = Bounds(editor.IncreaseButton, fixture.Root); var decrease = Bounds(editor.DecreaseButton, fixture.Root);
        // 150% scaling can express the same shared edge as doubles differing
        // by 6e-14 DIP; tolerate arithmetic noise, not a rendered pixel.
        const double epsilon = .000001;
        if (increase.Bottom > baseline.Top + epsilon || decrease.Bottom > baseline.Top + epsilon)
          Render(fixture, "codex-a11-controls-footer-diagnostic.png");
        Require(increase.Bottom <= baseline.Top + epsilon && decrease.Bottom <= baseline.Top + epsilon,
          $"{name} overlaps the footer controls: plus={increase}, minus={decrease}, footer={baseline}, viewport={viewport}.");
      }
      var reset = (Controls.Button)fixture.Panel.FindName("ResetAdvancedButton");
      reset.BringIntoView(); Layout(fixture.Root);
      var resetBounds = Bounds(reset, fixture.Root);
      Require(resetBounds.Bottom <= baseline.Top + .5 && resetBounds.Top >= 0 && resetBounds.Width >= 200,
        "The old reset action is no longer fully reachable in the scrollable content.");
      Render(fixture, "codex-a11-controls-" + (light ? "light" : "dark") + "-150dpi-bottom.png");
      scroll.ScrollToTop(); Layout(fixture.Root);
      Render(fixture, "codex-a11-controls-" + (light ? "light" : "dark") + "-150dpi-top.png");
    }
    fixture.AssertNoExternalWork();
    report.Add("PASS separate fixed footer at every scroll position, all 21 rows and Reset reachable, 320x440 DIP dark/light at 150%, rendered footer pixels");
  }

  private static readonly string[] EditorNames = { "TemperatureEditor", "TintEditor", "ExposureEditor", "BrightnessEditor", "ContrastEditor",
    "HighlightsEditor", "ShadowsEditor", "WhitesEditor", "BlacksEditor", "GammaEditor", "VibranceEditor", "SaturationEditor", "HueEditor",
    "ZoomEditor", "OffsetXEditor", "OffsetYEditor", "CropLeftEditor", "CropRightEditor", "CropTopEditor", "CropBottomEditor", "SpeedEditor" };
  private static Primitives.Thumb Thumb(DraftNumberSlider editor)
  {
    editor.Slider.ApplyTemplate();
    return ((Primitives.Track)editor.Slider.Template.FindName("PART_Track", editor.Slider)).Thumb;
  }
  private static void Start(Primitives.Thumb thumb) => thumb.RaiseEvent(new Primitives.DragStartedEventArgs(0, 0) { RoutedEvent = Primitives.Thumb.DragStartedEvent });
  private static void BeginLogicalDrag(Primitives.Thumb thumb)
  {
    // Set only this private fixture Thumb's protected logical drag state, then
    // use its real CancelDrag implementation. No mouse capture or OS input.
    var setter = typeof(Primitives.Thumb).GetProperty(nameof(Primitives.Thumb.IsDragging))!.GetSetMethod(nonPublic: true)
      ?? throw new InvalidOperationException("The fixture cannot enter Thumb's protected logical drag state.");
    setter.Invoke(thumb, new object[] { true }); Start(thumb);
  }
  private static void Delta(Primitives.Thumb thumb, double distance) => thumb.RaiseEvent(new Primitives.DragDeltaEventArgs(distance, 0) { RoutedEvent = Primitives.Thumb.DragDeltaEvent });
  private static void Complete(Primitives.Thumb thumb, bool cancelled = false) => thumb.RaiseEvent(new Primitives.DragCompletedEventArgs(0, 0, cancelled) { RoutedEvent = Primitives.Thumb.DragCompletedEvent });
  private static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Primitives.ButtonBase.ClickEvent));
  private static Wpf.Rect Bounds(Wpf.FrameworkElement child, Wpf.FrameworkElement parent) =>
    child.TransformToAncestor(parent).TransformBounds(new Wpf.Rect(0, 0, child.ActualWidth, child.ActualHeight));
  private static IEnumerable<Wpf.DependencyObject> Ancestors(Wpf.DependencyObject child)
  {
    while (Media.VisualTreeHelper.GetParent(child) is { } parent) { yield return parent; child = parent; }
  }
  private static void Layout(Wpf.FrameworkElement root)
  {
    root.Measure(new Wpf.Size(320, 440)); root.Arrange(new Wpf.Rect(0, 0, 320, 440)); root.UpdateLayout(); Drain(); root.UpdateLayout();
  }
  private static void Drain()
  {
    var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
    Dispatcher.PushFrame(frame);
  }
  private static void Render(Fixture fixture, string filename)
  {
    var bitmap = new Imaging.RenderTargetBitmap(480, 660, 144, 144, Media.PixelFormats.Pbgra32); bitmap.Render(fixture.Root);
    var bytes = new byte[480 * 660 * 4]; bitmap.CopyPixels(bytes, 480 * 4, 0);
    var footer = Bounds(fixture.Bar, fixture.Root); var colors = new HashSet<int>();
    for (var y = (int)Math.Ceiling(footer.Top * 1.5); y < 660; y++)
      for (var x = 0; x < 480; x++) { var i = (y * 480 + x) * 4; colors.Add(bytes[i] | bytes[i + 1] << 8 | bytes[i + 2] << 16); }
    Require(colors.Count > 20, "The fixed footer rendered without visible button text or decoration.");
    var background = ((Media.SolidColorBrush)fixture.Root.FindResource("SurfaceBrush")).Color;
    var sample = ((int)((footer.Bottom - 2) * 1.5) * 480 + 2) * 4;
    Require(bytes[sample] == background.B && bytes[sample + 1] == background.G && bytes[sample + 2] == background.R,
      "The fixed footer ignored the current light/dark theme.");
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    using var stream = File.Create(Path.Combine(Path.GetTempPath(), filename)); encoder.Save(stream);
  }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

  private sealed class Fixture : IDisposable
  {
    public Controls.Border Root { get; } = new() { UseLayoutRounding = true, SnapsToDevicePixels = true };
    public AdvancedWallpaperPanel Panel { get; } = new();
    public ManagerTheme Theme { get; } = new(false);
    public ManagerViewModel Model { get; }
    public WallpaperCard OtherWallpaper { get; }
    public FakeHost Host { get; } = new();
    public OffscreenSource Presentation { get; }
    public int ScriptCalls { get; private set; }
    public int UndoRequests { get; private set; }
    public int EditStarts { get; private set; }
    public int EditEnds { get; private set; }
    public Controls.Button Undo => (Controls.Button)Panel.FindName("UndoSettingsButton");
    public Controls.Button Redo => (Controls.Button)Panel.FindName("RedoSettingsButton");
    public Controls.Border Bar => (Controls.Border)Panel.FindName("AdvancedHistoryBar");
    public Controls.ScrollViewer Scroll => (Controls.ScrollViewer)Panel.FindName("AdvancedScrollViewer");
    public Fixture(RuntimeProvisioner runtime, string directory)
    {
      Directory.CreateDirectory(directory);
      var library = Path.Combine(directory, "library"); Directory.CreateDirectory(library);
      var store = new SettingsStore(Path.Combine(directory, "settings.json")); store.Save(new AppSettings { LibraryPath = library });
      Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
      { ScriptCalls++; throw new InvalidOperationException("History controls attempted to execute a client command."); }
      var service = new DreamSkinService(runtime, Execute, Host, Path.Combine(directory, "native-cache"), clientRunningProbe: () => true);
      Model = new ManagerViewModel(service, store, enableStartupIntegration: false, enableAutoRender: false);
      var image = Imaging.BitmapSource.Create(1, 1, 96, 96, Media.PixelFormats.Bgra32, null, new byte[] { 20, 110, 180, 255 }, 4); image.Freeze();
      WallpaperCard Card(string name)
      {
        var path = Path.Combine(library, name + ".png");
        var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(image));
        using (var file = File.Create(path)) encoder.Save(file);
        return new WallpaperCard(new WallpaperItem(path, name, ".png", WallpaperKind.Image,
          new FileInfo(path).Length, File.GetLastWriteTimeUtc(path))) { Thumbnail = image };
      }
      OtherWallpaper = Card("Other"); Model.SelectedWallpaper = Card("Selected");
      Root.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
      Theme.Register(Root.Resources); Root.SetResourceReference(Controls.Border.BackgroundProperty, "SurfaceBrush");
      Root.SetResourceReference(Wpf.Documents.TextElement.ForegroundProperty, "TextBrush");
      Wpf.Documents.TextElement.SetFontFamily(Root, new Media.FontFamily("Segoe UI Variable, Microsoft YaHei UI"));
      Wpf.Documents.TextElement.SetFontSize(Root, 13);
      Root.DataContext = Model; Root.Child = Panel;
      Panel.SettingsEditStarted += (_, _) => { EditStarts++; Model.BeginSettingsEdit(); };
      Panel.SettingsEditCompleted += (_, _) => { EditEnds++; Model.EndSettingsEdit(); };
      Panel.UndoRequested += (_, _) => { UndoRequests++; Model.UndoSettings(); };
      Panel.RedoRequested += (_, _) => Model.RedoSettings();
      Panel.ResetRequested += (_, _) => Model.ResetAdvancedSettings();
      Model.WallpaperSelectionChanging += (_, _) => { Panel.EndEditingGestures(); Require(Panel.CommitEdits(), "Fixture switch retained invalid input."); };
      Presentation = new OffscreenSource(Root); Media.VisualTreeHelper.SetRootDpi(Root, new Wpf.DpiScale(1.5, 1.5));
      Layout(Root);
      Require(Root.IsVisible && ReferenceEquals(Wpf.PresentationSource.FromVisual(Root), Presentation),
        "The fixture did not use its private offscreen presentation source.");
    }
    public DraftNumberSlider Editor(string name) => (DraftNumberSlider)Panel.FindName(name);
    public void AssertNoExternalWork() => Require(Host.Applies == 0 && ScriptCalls == 0, "History editing invoked native/client work.");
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
    { Applies++; throw new InvalidOperationException("History controls attempted a native apply."); }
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
