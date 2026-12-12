using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace CodexDreamSkin.Manager;

// These fixtures never show a Window, create a desktop HWND, send input to the
// OS, inspect official content or apply a real wallpaper.
internal static class ManagerA7UiSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "STA is required.");
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var directory = Path.Combine(Path.GetTempPath(), "codex-a7-ui-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var report = new List<string>();
    try
    {
      using var fixture = new Fixture(runtime, directory);
      RestorePreview(fixture);
      report.Add("PASS selected artwork stays paintable during restore, releases the decoder, and clears on lock or deselection");
      MediaModeControls(fixture, report);
      Sliders(fixture, report);
      AdvancedDraft(fixture, report);
      ProgressAnimation(fixture, report);
      PanesAndProgress(fixture, report);
      NarrowExpandedLayout(fixture, report);
      StatusAndRendering(fixture, report);
      Require(!fixture.Window.IsVisible && new System.Windows.Interop.WindowInteropHelper(fixture.Window).Handle == IntPtr.Zero,
        "A hidden fixture created a desktop window.");
      Require(fixture.Calls.All(call => call is "NativeClientInfo" or "Pause" or "SetWallpaper"), "A UI fixture requested an unrelated command.");
      report.Add("PASS no HWND, official window interaction or client lifecycle command");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a7-ui-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(directory).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(directory).StartsWith("codex-a7-ui-fixture-", StringComparison.Ordinal) &&
        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0, "Unexpected fixture cleanup path.");
      Directory.Delete(directory, recursive: true);
    }
  }

  private static void RestorePreview(Fixture fixture)
  {
    var window = fixture.Window;
    var surface = (WallpaperPreviewSurface)window.SmallPreviewHost.Content;
    var selected = fixture.Model.SelectedWallpaper!;
    var realSize = surface.SourcePixelSize;
    int Pixel() => ManagerA7PresentationSelfTest.RenderPixel(surface, 120, 68, 60, 34).ToArgb();
    var expected = Pixel();
    Require(expected != Drawing.Color.Black.ToArgb(), "The fixture must begin with visible artwork.");
    for (var index = 0; index < 3; index++)
    {
      window.SetPreviewVisible(false);
      Require(!surface.IsReady && !surface.HasVideo && surface.SourcePath is null && surface.SourcePixelSize == realSize &&
        surface.DecodedImageSize.Width <= WallpaperThumbnailCache.PixelLimit && Pixel() == expected,
        "Hiding the manager cleared the selected artwork or retained its full media.");
      window.SetPreviewVisible(true);
      Require(Pixel() == expected, "The first paint on restore was blank before the medium reopened.");
    }
    Pump(window.PreviewReady);
    Require(surface.IsReady && Pixel() == expected, "Restoring the full preview replaced the wrong artwork.");
    window.SetPreviewVisible(false);
    fixture.Model.DisplaySession.Update(locked: true);
    window.SetPreviewVisible(false);
    Require(surface.SourcePixelSize.IsEmpty, "Locking an already hidden manager retained its wallpaper snapshot.");
    fixture.Model.DisplaySession.Update(locked: false);
    window.SetPreviewVisible(true);
    Pump(window.PreviewReady);
    window.SetPreviewVisible(false);
    fixture.Model.SelectedWallpaper = new WallpaperCard(selected.Item with { Path = Path.ChangeExtension(selected.Item.Path, ".other.png") });
    Require(surface.SourcePixelSize.IsEmpty, "Selecting another wallpaper left the previous restore preview visible.");
    fixture.Model.SelectedWallpaper = selected;
    window.SetPreviewVisible(true);
    Pump(window.PreviewReady);
    window.SetPreviewVisible(false);
    fixture.Model.IsSettingsPage = true;
    Require(surface.SourcePixelSize.IsEmpty, "Opening settings retained the previous restore preview.");
    fixture.Model.IsSettingsPage = false;
    window.SetPreviewVisible(true);
    Pump(window.PreviewReady);
  }

  private static void MediaModeControls(Fixture fixture, List<string> report)
  {
    var window = fixture.Window;
    var model = fixture.Model;
    var selected = model.SelectedWallpaper!;
    var compact = window.MediaModeSelector;
    var expanded = window.ExpandedMediaModeSelector;
    var commits = fixture.Host.Commits;
    var size = new Wpf.Size(1040, 680);
    Layout(fixture.View, size);
    Require(window.AdvancedPanel.FindName("MediaModeSelector") is null && !window.AdvancedPage.IsVisible &&
      compact.IsVisible && !compact.IsEnabled && window.MediaModeReason.IsVisible && window.MediaModeReason.Text.Contains("静态图片"),
      "Image-only media must explain the unavailable switch in the preview pane, outside Advanced.");
    // Exercise a pending scene without opening a player, an engine or a desktop window.
    window.SetPreviewVisible(false);
    model.SelectedWallpaper = new WallpaperCard(selected.Item with {
      Path = Path.Combine(Path.GetDirectoryName(selected.Item.Path)!, "scene.pkg"), Kind = WallpaperKind.Scene,
      Source = WallpaperSource.WallpaperEngine, WallpaperEngineReference = new()
    }) { Thumbnail = selected.Thumbnail };
    Layout(fixture.View, size);
    CheckChoices(compact);
    var pane = Bounds(fixture.View, window.SmallPreviewPage);
    var control = Bounds(fixture.View, compact);
    var apply = Bounds(fixture.View, window.ApplyButton);
    Require(control.Top >= Bounds(fixture.View, window.SmallPreviewFrame).Bottom && control.Left >= pane.Left &&
      control.Right <= pane.Right && control.Bottom <= apply.Top && apply.Bottom <= pane.Bottom &&
      window.MediaModeReason.IsVisible && window.MediaModeReason.Text == model.MediaModeHint,
      "The media options and Apply must be reachable below the preview without scrolling or opening Advanced.");
    compact.SelectedIndex = 1; Drain();
    model.ResetAdvancedSettings();
    Require(model.MediaMode == WallpaperMediaMode.Still && compact.SelectedIndex == 1,
      "Resetting the advanced panel changed the separate media mode selection.");
    window.SetExpandedPreview(true); Layout(fixture.View, size);
    CheckChoices(expanded);
    Require(model.MediaMode == WallpaperMediaMode.Still && expanded.SelectedIndex == 1 && !window.AdvancedPage.IsVisible,
      "Expanding lost the static-image draft or required opening Advanced.");
    expanded.SelectedIndex = 2; Layout(fixture.View, size);
    Require(model.MediaMode == WallpaperMediaMode.Motion && compact.SelectedIndex == 2 &&
      window.ExpandedMediaModeReason.IsVisible && window.ExpandedMediaModeReason.Text == model.MediaModeHint &&
      model.MediaModeHint.Contains("待生成"), "The video draft or pending-video explanation was lost.");
    expanded.SelectedIndex = 0; Drain();
    window.SetExpandedPreview(false); Layout(fixture.View, size);
    Require(model.MediaMode == WallpaperMediaMode.Auto && compact.SelectedIndex == 0 && fixture.Host.Commits == commits,
      "A media mode selection applied wallpaper or lost its automatic mode.");
    model.SelectedWallpaper = selected;
    window.SetPreviewVisible(true); Pump(window.PreviewReady);
    Layout(fixture.View, new Wpf.Size(1360, 840));
    report.Add("PASS compact and expanded media options, short viewport, pending reason, shared draft and no implicit Apply");

    static void CheckChoices(Controls.ListBox selector)
    {
      var captions = Descendants(selector).OfType<Controls.TextBlock>().ToArray();
      Require(selector.IsEnabled && selector.IsVisible && captions.Select(text => text.Text).SequenceEqual(new[] { "自动", "静态图片", "动态视频" }) &&
        captions.All(text => text.ActualWidth > 0 && text.DesiredSize.Width <= text.ActualWidth + 1),
        $"Media choices are missing or clipped in {selector.Name}.");
    }
  }

  private static void Sliders(Fixture fixture, List<string> report)
  {
    var slider = Named<WpfFocusSlider>(fixture.View, "RevealSlider");
    Require(slider.Minimum == 0 && slider.Maximum == 100 && slider.TickFrequency == 1 && slider.IsMoveToPointEnabled && slider.IsSnapToTickEnabled,
      "Reveal slider lost its integer tick/click contract.");
    slider.ApplyTemplate();
    var track = (Controls.Primitives.Track)slider.Template.FindName("PART_Track", slider);
    var thumb = track.Thumb;
    var circle = Descendants(thumb).OfType<System.Windows.Shapes.Ellipse>().Single();
    Require(thumb.ActualWidth >= 32 && thumb.ActualHeight >= 32 && circle.ActualWidth >= 22 && circle.ActualHeight >= 22,
      "The reveal control must keep an enlarged visible knob and a larger draggable target.");
    foreach (var spot in new[] { new Wpf.Point(2, 16), new Wpf.Point(30, 16), new Wpf.Point(16, 2), new Wpf.Point(16, 30) })
    {
      var hit = slider.InputHitTest(thumb.TranslatePoint(spot, slider)) as Wpf.DependencyObject;
      Require(hit == thumb || hit is not null && thumb.IsAncestorOf(hit), "The outer margin of the knob must route mouse input to its thumb.");
    }
    var usable = track.ActualWidth - track.Thumb.ActualWidth;
    Require(usable > 20, "The fixture did not arrange the real slider track.");
    foreach (var node in new[] { 0, 1, 7, 23, 30, 45, 59, 60, 99, 100 })
    {
      var point = new Wpf.Point(track.Thumb.ActualWidth / 2 + usable * node / 100, track.ActualHeight / 2);
      Require(slider.ValueForTrackPoint(point) == node, $"Track point did not select integer node {node}.");
    }
    Require(slider.ValueForTrackPoint(new Wpf.Point(-100, 0)) == 0 &&
      slider.ValueForTrackPoint(new Wpf.Point(track.ActualWidth + 100, 0)) == 100, "Track edge values were not clamped.");
    fixture.Model.RevealPercent = 29; Drain();
    Controls.Slider.IncreaseSmall.Execute(null, slider);
    Require(fixture.Model.RevealPercent == 30, "Keyboard small increase was not an integer tick.");
    Controls.Slider.DecreaseSmall.Execute(null, slider);
    Require(fixture.Model.RevealPercent == 29, "Keyboard small decrease was not an integer tick.");
    var before = slider.Value;
    slider.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, 120)
      { RoutedEvent = System.Windows.Input.Mouse.MouseWheelEvent });
    Require(slider.Value == before, "An unfocused slider consumed the scroll wheel.");
    var editor = Named<InlineEditText>(fixture.View, "RevealEditor");
    editor.BeginEdit(); editor.Editor.Text = "100";
    Require(editor.CommitEdit() && fixture.Model.RevealPercent == 100, "The reveal editor rejected the supported upper bound.");
    editor.BeginEdit(); editor.Editor.Text = "100.1";
    Require(!editor.CommitEdit() && fixture.Model.RevealPercent == 100, "A fractional reveal value was silently accepted.");
    editor.CancelEdit(); fixture.Model.ClearMessage();
    report.Add("PASS real track-to-integer-node mapping, 0/100 bounds, keyboard commands, unfocused wheel and numeric validation");
  }

  private static void AdvancedDraft(Fixture fixture, List<string> report)
  {
    fixture.Window.SetAdvancedOpen(true); Layout(fixture.View, new Wpf.Size(1360, 840));
    var advanced = Named<AdvancedWallpaperPanel>(fixture.View, "AdvancedPanel");
    var touches = fixture.Host.Commits;
    var gamma = (DraftNumberSlider)advanced.FindName("GammaEditor");
    gamma.Editor.BeginEdit(); gamma.Editor.Editor.Text = "1.25";
    Require(gamma.CommitEdit() && fixture.Model.Gamma == 1.25, "Gamma input did not update the draft.");
    gamma.Editor.BeginEdit(); gamma.Editor.Editor.Text = "4";
    Click(Named<Controls.Button>(fixture.View, "ApplyButton"));
    Require(gamma.Editor.IsEditing && fixture.Host.Commits == touches && fixture.Model.Gamma == 1.25,
      "An invalid advanced input applied an older value or destroyed the draft.");
    gamma.CancelEdit(); fixture.Model.ClearMessage();
    fixture.Model.ZoomPercent = 145; fixture.Model.OffsetXPercent = 8; fixture.Model.OffsetYPercent = -9;
    fixture.Model.Brightness = 12; fixture.Model.Contrast = 8; fixture.Model.Saturation = -10; fixture.Model.Hue = 15;
    fixture.Model.PlaybackSpeed = 1.5; fixture.Model.IsMuted = false;
    fixture.Model.PauseWhenFullscreen = true; fixture.Model.PauseOnBattery = true;
    Drain();
    var source = (WallpaperPreviewSurface)Named<Controls.ContentControl>(fixture.View, "SmallPreviewHost").Content;
    Require(source.Presentation == fixture.Model.DraftPresentation && fixture.Host.Commits == touches,
      "Advanced edits did not remain preview-only or did not reach the shared preview.");
    var selectedPath = source.SourcePath;
    var reveal = fixture.Model.RevealPercent; var fit = fixture.Model.FitMode;
    Click((Controls.Button)advanced.FindName("ResetAdvancedButton")); Drain();
    Require(fixture.Model.ZoomPercent == 100 && fixture.Model.Gamma == 1 && fixture.Model.PlaybackSpeed == 1 && fixture.Model.IsMuted &&
      fixture.Model.RevealPercent == reveal && fixture.Model.FitMode == fit && source.SourcePath == selectedPath && fixture.Host.Commits == touches,
      "Advanced reset altered Reveal/Fit, reloaded media or applied a real wallpaper.");
    report.Add("PASS advanced edit validation, live draft presentation and reset without native apply or source change");
  }

  private static void PanesAndProgress(Fixture fixture, List<string> report)
  {
    var preview = Named<Controls.ContentControl>(fixture.View, "SmallPreviewHost").Content;
    var progress = Named<StageProgressBar>(fixture.View, "ApplicationProgress");
    var progressArea = Named<Controls.Border>(fixture.View, "ApplyProgressArea");
    Pump(fixture.Model.ApplyAsync()); Drain();
    Require(progress.Value == 100 && fixture.Host.Commits == 1, "A completed fake apply did not complete its real bound indicator.");
    fixture.Window.SetExpandedPreview(true); Layout(fixture.View, new Wpf.Size(1360, 840));
    Require(ReferenceEquals(preview, Named<Controls.ContentControl>(fixture.View, "ExpandedPreviewHost").Content) &&
      ReferenceEquals(progressArea, Named<Controls.ContentControl>(fixture.View, "ExpandedProgressHost").Content) &&
      ReferenceEquals(progress, Named<StageProgressBar>(fixture.View, "ApplicationProgress")) && progress.Value == 100,
      "Expanding preview recreated the player or reset the persistent progress indicator.");
    Require(Named<Controls.Button>(fixture.View, "ExpandedApplyButton").IsVisible &&
      Named<WpfFocusSlider>(fixture.View, "ExpandedRevealSlider").IsVisible && Named<Controls.ComboBox>(fixture.View, "ExpandedFitSelector").IsVisible &&
      Named<Controls.Border>(fixture.View, "AdvancedPage").IsVisible, "Expanded preview hid required editing/apply controls or the fourth pane.");
    fixture.Window.SetExpandedPreview(false); Layout(fixture.View, new Wpf.Size(1360, 840));
    Require(ReferenceEquals(preview, Named<Controls.ContentControl>(fixture.View, "SmallPreviewHost").Content) && progress.Value == 100,
      "Collapsing preview lost the player or terminal progress.");
    var monotonic = new StageProgressBar { Minimum = 0, Maximum = 100 };
    foreach (var value in new[] { 0d, 5, 12, 25, 48, 65, 94, 100 })
    { monotonic.Progress = value; CompleteTransition(monotonic); Require(monotonic.Value == value, "Stage indicator did not retain the reported milestone."); }
    monotonic.Progress = 65; Require(monotonic.Value == 100, "A delayed milestone rewound completed progress.");
    monotonic.ResetForApplication(); monotonic.Progress = 5; CompleteTransition(monotonic);
    Require(monotonic.Value == 5, "A coalesced binding update retained the preceding apply's 100 percent.");
    monotonic.Progress = 0; Require(monotonic.Value == 0, "A new apply did not reset its indicator.");
    var window = fixture.Window;
    var before = (window.Left, window.Top, window.Width, window.Height, window.WindowState);
    window.SetPlaylistOpen(true);
    window.SetExpandedPreview(true);
    Require(before.Equals((window.Left, window.Top, window.Width, window.Height, window.WindowState)),
      "Opening a drawer or preview resized or moved the manager.");
    window.Width = 1237; window.Height = 789;
    window.SetExpandedPreview(false);
    window.SetPlaylistOpen(false);
    fixture.Window.SetAdvancedOpen(false);
    Require(!window.IsAdvancedOpen && Named<Controls.ColumnDefinition>(fixture.View, "AdvancedColumn").Width.Value == 0 &&
      window.Width == 1237 && window.Height == 789 && window.Left.Equals(before.Left) && window.Top.Equals(before.Top),
      "Closing a drawer or preview discarded the user's window geometry.");
    report.Add("PASS one player, one persistent progress control and drawer toggles preserving user-resized window bounds");
  }

  private static void ProgressAnimation(Fixture fixture, List<string> report)
  {
    var root = new Controls.Grid { Width = 320, Height = 12 };
    root.Resources.MergedDictionaries.Add(fixture.View.Resources);
    var bar = new StageProgressBar { Minimum = 0, Maximum = 100,
      Style = (Wpf.Style)fixture.View.FindResource(typeof(Controls.ProgressBar)) };
    root.Children.Add(bar);
    using var presentation = new OffscreenPresentationSource(root);
    Layout(root, new Wpf.Size(320, 12));
    Require(ReferenceEquals(Wpf.PresentationSource.FromVisual(root), presentation), "The animation root did not attach to its private source.");
    Require(bar.IsVisible, "The animation fixture was not in a visible detached content tree.");
    bar.Progress = 48;
    Require(bar.ProgressAnimationClock is not null, "A visible pending milestone did not animate.");
    report.Add("TRACE first milestone created: " + ProgressDiagnostics(bar));
    Require((double)bar.GetAnimationBaseValue(Controls.Primitives.RangeBase.ValueProperty) == 48,
      "The animation did not retain its milestone as the underlying base value. " + ProgressDiagnostics(bar));
    Seek(bar, 45);
    var first = bar.Value; var firstPixels = ProgressPixels(root, bar);
    report.Add($"TRACE first pixel sample: capturedValue={first}; pixels={firstPixels}; " + ProgressDiagnostics(bar));
    Require(first is > 0 and < 48 && firstPixels > 50 && firstPixels < 320 * 12 / 2,
      $"The first transition did not render a partial left-to-right fill. capturedValue={first}; pixels={firstPixels}; " + ProgressDiagnostics(bar));
    bar.Progress = 65;
    Seek(bar, 0);
    Require(Math.Abs(bar.Value - first) < 0.01 && Math.Abs(ProgressPixels(root, bar) - firstPixels) < 20,
      "An interrupted milestone restarted from zero or jumped to the preceding target.");
    Seek(bar, 90);
    var midpoint = bar.Value; var middlePixels = ProgressPixels(root, bar);
    Require(midpoint > first && midpoint < 65 && middlePixels > firstPixels,
      "The continued animation did not advance the existing rendered bar.");
    var clock = bar.ProgressAnimationClock;
    bar.Progress = 48;
    Require(ReferenceEquals(clock, bar.ProgressAnimationClock) && Math.Abs(bar.Value - midpoint) < 0.01,
      "A delayed earlier milestone replaced or rewound the active transition.");
    CompleteTransition(bar);
    Require(bar.Value == 65, "A finished transition did not retain its target width.");
    bar.Progress = 100;
    Require(bar.Value == 100 && bar.ProgressAnimationClock is null && ProgressPixels(root, bar) > 320 * 12 * .85,
      "Success did not stop the animation and hold a completely filled bar.");
    bar.ResetForApplication();
    Require(bar.Value == 0 && bar.ProgressAnimationClock is null && ProgressPixels(root, bar) == 0,
      "Reset did not synchronously clear the rendered indicator.");
    report.Add("PASS actual progress animation pixels: partial fill, interruption continuity, monotonic late stage, terminal full fill and synchronous reset");

    void Seek(StageProgressBar progress, double milliseconds)
    {
      var active = progress.ProgressAnimationClock ?? throw new InvalidOperationException("Missing active animation clock.");
      report.Add($"TRACE before Pause/Seek({milliseconds}ms): " + ProgressDiagnostics(progress));
      if (!active.IsPaused)
      {
        // The full regression suite can leave enough dispatcher work queued
        // to outlive this 180 ms animation before our first observation. Slow
        // only the fixture's controllable clock; sampled times below remain
        // 45/90 ms on the original timeline and the product duration is intact.
        active.Controller!.SpeedRatio = .001;
        // Begin/Pause are processed by WPF's timing tick. Let the new clock
        // enter its real timeline and acknowledge Pause before seeking it;
        // otherwise the pending initial Begin can overwrite the sample time.
        PumpUntil(() => active.CurrentTime > TimeSpan.Zero,
          () => "The animation did not enter its first timing tick. " + ProgressDiagnostics(progress));
        active.Controller!.Pause();
        PumpUntil(() => active.IsPaused,
          () => "The animation did not acknowledge Pause. " + ProgressDiagnostics(progress));
      }
      report.Add("TRACE after tick and Pause: " + ProgressDiagnostics(progress));
      active.Controller.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(milliseconds), System.Windows.Media.Animation.TimeSeekOrigin.BeginTime);
      report.Add("TRACE immediately after Seek: " + ProgressDiagnostics(progress));
      Drain();
      report.Add("TRACE after Seek drain: " + ProgressDiagnostics(progress));
    }
  }
  private static string ProgressDiagnostics(StageProgressBar progress)
  {
    var clock = progress.ProgressAnimationClock;
    var animation = clock?.Timeline as System.Windows.Media.Animation.DoubleAnimation;
    var indicator = progress.Template?.FindName("PART_Indicator", progress) as Wpf.FrameworkElement;
    var track = progress.Template?.FindName("PART_Track", progress) as Wpf.FrameworkElement;
    return $"value={progress.Value}; target={progress.Progress}; base={progress.GetAnimationBaseValue(Controls.Primitives.RangeBase.ValueProperty)}; " +
      $"clockTime={clock?.CurrentTime}; clockState={clock?.CurrentState}; clockProgress={clock?.CurrentProgress}; speed={clock?.CurrentGlobalSpeed}; ratio={clock?.Controller?.SpeedRatio}; paused={clock?.IsPaused}; " +
      $"from={animation?.From}; to={animation?.To}; duration={animation?.Duration}; begin={animation?.BeginTime}; " +
      $"visible={progress.IsVisible}; bar={progress.ActualWidth}x{progress.ActualHeight}; " +
      $"track={track?.ActualWidth}x{track?.ActualHeight}; indicator={indicator?.ActualWidth}x{indicator?.ActualHeight}; foreground={progress.Foreground}";
  }
  private static void CompleteTransition(StageProgressBar bar)
  {
    bar.ProgressAnimationClock?.Controller?.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(200),
      System.Windows.Media.Animation.TimeSeekOrigin.BeginTime);
    Drain();
  }
  private static int ProgressPixels(Wpf.FrameworkElement root, StageProgressBar bar)
  {
    Layout(root, new Wpf.Size(320, 12));
    var bitmap = new Imaging.RenderTargetBitmap(320, 12, 96, 96, Media.PixelFormats.Pbgra32); bitmap.Render(root);
    var pixels = new byte[320 * 12 * 4]; bitmap.CopyPixels(pixels, 320 * 4, 0);
    var expected = Color(bar.Foreground); var count = 0;
    for (var offset = 0; offset < pixels.Length; offset += 4)
      if (pixels[offset + 3] > 230 && Math.Abs(pixels[offset + 2] - expected.R) +
          Math.Abs(pixels[offset + 1] - expected.G) + Math.Abs(pixels[offset] - expected.B) < 12) count++;
    return count;
  }

  private static void NarrowExpandedLayout(Fixture fixture, List<string> report)
  {
    var left = fixture.Model.SidebarFraction; var library = fixture.Model.LibraryFraction;
    try
    {
      fixture.Model.SaveLayout(.4, .3); fixture.Window.RestorePaneLayout();
      fixture.Window.SetAdvancedOpen(true); fixture.Window.SetExpandedPreview(true);
      Layout(fixture.View, new Wpf.Size(1040, 840));
      var toolbar = Named<Controls.Grid>(fixture.View, "ExpandedControls");
      var boundary = Bounds(fixture.View, toolbar);
      var regions = new List<(string Name, Wpf.Rect Rect)>();
      foreach (var name in new[] { "ExpandedRevealEditor", "ExpandedRevealSlider", "ExpandedMediaModeSelector", "ExpandedFitSelector", "ExpandedDisplayModeSelector", "ExpandedPauseButton", "ExpandedApplyButton" })
      {
        var element = Named<Wpf.FrameworkElement>(fixture.View, name); var rect = Bounds(fixture.View, element);
        var readableWidth = rect.Width > 30;
        if (element is InlineEditText)
        {
          var display = Descendants(element).OfType<Controls.TextBlock>().FirstOrDefault();
          readableWidth = rect.Width > 0 && display is not null && !string.IsNullOrWhiteSpace(display.Text) &&
            display.DesiredSize.Width <= display.ActualWidth + .5 && display.ActualWidth <= rect.Width + .5;
        }
        Require(readableWidth && rect.Height > 10 && rect.Left >= boundary.Left - 1 && rect.Top >= boundary.Top - 1 &&
          rect.Right <= boundary.Right + 1 && rect.Bottom <= boundary.Bottom + 1,
          $"Narrow expanded control overflow: {name}={rect}, toolbar={boundary}.");
        foreach (var previous in regions)
        {
          var overlap = Wpf.Rect.Intersect(previous.Rect, rect);
          Require(overlap.IsEmpty || overlap.Width < 1 || overlap.Height < 1,
            $"Narrow expanded controls overlap: {previous.Name} and {name}.");
        }
        regions.Add((name, rect));
      }
      var stage = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "ExpandedPreviewStage"));
      var advanced = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "AdvancedPage"));
      Require(stage.Right < advanced.Left && stage.Bottom <= boundary.Top,
        "The DWM viewport intersects the advanced panel or the editing toolbar.");
      var bitmap = new Imaging.RenderTargetBitmap(1040, 840, 96, 96, Media.PixelFormats.Pbgra32); bitmap.Render(fixture.View);
      var path = Path.Combine(Path.GetTempPath(), "codex-a7-ui-narrow-expanded.png");
      using var stream = File.Create(path); var encoder = new Imaging.PngBitmapEncoder();
      encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap)); encoder.Save(stream);
      report.Add("PASS narrow saved 40% sidebar / 30% library layout with all editing controls contained; " + path);
    }
    finally
    {
      fixture.Model.SaveLayout(left, library); fixture.Window.RestorePaneLayout();
      fixture.Window.SetExpandedPreview(false); fixture.Window.SetAdvancedOpen(false);
      Layout(fixture.View, new Wpf.Size(1360, 840));
    }
  }

  private static void StatusAndRendering(Fixture fixture, List<string> report)
  {
    foreach (var light in new[] { false, true })
    {
      fixture.Model.IsLightTheme = light; fixture.Model.RefreshStatus(); Drain();
      CheckStatus(fixture, "ClientStatus", "StatusSuccess"); CheckStatus(fixture, "WallpaperStatus", "StatusSuccess");
      fixture.Host.AutomaticPauseReason = "全屏应用"; fixture.Model.RefreshStatus(); Drain();
      CheckStatus(fixture, "WallpaperStatus", "StatusPaused");
      fixture.Host.AutomaticPauseReason = null; fixture.Host.Pause(); fixture.Model.RefreshStatus(); Drain();
      CheckStatus(fixture, "WallpaperStatus", "StatusPaused");
      fixture.Host.Resume(); fixture.Host.LastError = "Fixture failure"; fixture.Model.RefreshStatus(); Drain();
      CheckStatus(fixture, "WallpaperStatus", "StatusError");
      fixture.ClientRunning = false; fixture.Model.RefreshStatus(); Drain();
      CheckStatus(fixture, "ClientStatus", "StatusError");
      fixture.ClientRunning = true; fixture.Host.LastError = null; Pump(fixture.Model.ApplyAsync()); Drain();
      Pump(fixture.Model.RemoveAsync()); fixture.ClientRunning = false; fixture.Model.RefreshStatus(); Drain();
      CheckStatus(fixture, "ClientStatus", "StatusInactive"); CheckStatus(fixture, "WallpaperStatus", "StatusInactive");
      fixture.ClientRunning = true; Pump(fixture.Model.ApplyAsync()); Drain();
      var local = Named<Controls.Button>(fixture.View, "ImportButton"); var workshop = Named<Controls.Button>(fixture.View, "WallpaperEngineButton");
      Require(Color(local.Background) != Color(workshop.Background), "The import actions lost their separate colors.");
      Require(Color(Named<Controls.TextBlock>(fixture.View, "ApplyStatusLabel").Foreground) == Color(Resource(fixture.View, "StatusSuccessTextBrush")),
        "Successful application text is not green.");
      foreach (var expanded in new[] { false, true })
      {
        fixture.Window.SetAdvancedOpen(true); fixture.Window.SetExpandedPreview(expanded);
        foreach (var width in new[] { 1040d, 1360d })
        {
          var size = new Wpf.Size(width, 840); Layout(fixture.View, size);
          var advanced = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "AdvancedPage"));
          Require(advanced.Left >= 0 && advanced.Right <= width + 1 && advanced.Width >= 250, "The advanced pane overflowed its arranged viewport.");
          foreach (var dpi in new[] { 96d, 144d, 192d })
          {
            var bitmap = new Imaging.RenderTargetBitmap((int)(width * dpi / 96), (int)(840 * dpi / 96), dpi, dpi, Media.PixelFormats.Pbgra32);
            bitmap.Render(fixture.View);
            var previewName = expanded ? "ExpandedPreviewHost" : "SmallPreviewFrame";
            Require(HasFixturePixels(bitmap, Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, previewName)), dpi),
              "The shared original-image preview rendered blank.");
            if (width == 1360 && dpi == 96)
            {
              var file = Path.Combine(Path.GetTempPath(), $"codex-a7-ui-{(light ? "light" : "dark")}-{(expanded ? "expanded" : "library")}.png");
              using var stream = File.Create(file); var encoder = new Imaging.PngBitmapEncoder();
              encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap)); encoder.Save(stream);
            }
          }
        }
      }
      fixture.Window.SetExpandedPreview(false); fixture.Window.SetAdvancedOpen(false);
    }
    report.Add("PASS green/red/gray status brushes and dots, manual/automatic pause, themed imports, 96/144/192-DPI original-image pixels");
  }

  private static void CheckStatus(Fixture fixture, string name, string palette)
  {
    Require(Color(Named<Controls.Border>(fixture.View, name + "Card").Background) == Color(Resource(fixture.View, palette + "Brush")) &&
      Color(Named<System.Windows.Shapes.Ellipse>(fixture.View, name + "Dot").Fill) == Color(Resource(fixture.View, palette + "DotBrush")),
      name + " does not match its status palette.");
  }
  private static bool HasFixturePixels(Imaging.BitmapSource bitmap, Wpf.Rect rect, double dpi)
  {
    var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4]; bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
    var count = 0; var scale = dpi / 96;
    for (var y = Math.Max(0, (int)(rect.Top * scale)); y < Math.Min(bitmap.PixelHeight, (int)(rect.Bottom * scale)); y += 4)
      for (var x = Math.Max(0, (int)(rect.Left * scale)); x < Math.Min(bitmap.PixelWidth, (int)(rect.Right * scale)); x += 4)
      {
        var offset = (y * bitmap.PixelWidth + x) * 4;
        if (pixels[offset + 3] > 230 && Math.Abs(pixels[offset + 2] - 43) + Math.Abs(pixels[offset + 1] - 123) + Math.Abs(pixels[offset] - 181) < 20) count++;
      }
    return count > 30;
  }
  private static Media.Color Color(Media.Brush brush) => ((Media.SolidColorBrush)brush).Color;
  private static Media.Brush Resource(Wpf.FrameworkElement root, string name) => (Media.Brush)root.FindResource(name);
  private static Wpf.Rect Bounds(Wpf.FrameworkElement root, Wpf.FrameworkElement element) => element.TransformToAncestor(root).TransformBounds(new Wpf.Rect(element.RenderSize));
  private static T Named<T>(Wpf.FrameworkElement root, string name) where T : class => root.FindName(name) as T ??
    Descendants(root).FirstOrDefault(item => item switch
    {
      Wpf.FrameworkElement element => element.Name == name,
      Wpf.FrameworkContentElement content => content.Name == name,
      _ => false,
    }) as T ?? throw new InvalidOperationException("Missing A7 UI: " + name);
  private static IEnumerable<Wpf.DependencyObject> Descendants(Wpf.DependencyObject root)
  {
    yield return root;
    if (root is Controls.Grid grid)
    {
      foreach (var column in grid.ColumnDefinitions) yield return column;
      foreach (var row in grid.RowDefinitions) yield return row;
    }
    if (root is not Media.Visual) yield break;
    for (var index = 0; index < Media.VisualTreeHelper.GetChildrenCount(root); index++)
      foreach (var item in Descendants(Media.VisualTreeHelper.GetChild(root, index))) yield return item;
  }
  private static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
  private static void Layout(Wpf.FrameworkElement root, Wpf.Size size)
  { root.Measure(size); root.Arrange(new Wpf.Rect(new Wpf.Point(), size)); root.UpdateLayout(); Drain(); root.UpdateLayout(); }
  private static void Drain()
  {
    var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
    Dispatcher.PushFrame(frame);
  }
  private static void PumpUntil(Func<bool> completed, Func<string> failure)
  {
    if (completed()) return;
    var frame = new DispatcherFrame();
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(5) };
    timer.Tick += (_, _) => { if (completed() || elapsed.Elapsed > TimeSpan.FromSeconds(2)) frame.Continue = false; };
    timer.Start();
    try { Dispatcher.PushFrame(frame); }
    finally { timer.Stop(); }
    Require(completed(), failure());
  }
  private static void Pump(Task task)
  {
    if (!task.IsCompleted)
    {
      var dispatcher = Dispatcher.CurrentDispatcher; var frame = new DispatcherFrame();
      var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) }; timer.Tick += (_, _) => frame.Continue = false;
      _ = task.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false)), CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
      timer.Start(); try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
      if (!task.IsCompleted) throw new TimeoutException("A7 UI fixture timed out.");
    }
    task.GetAwaiter().GetResult(); Drain();
  }
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException("A7 UI fixture: " + message); }

  // A real visual composition target supplies WPF's normal source connection,
  // IsVisible propagation and animation timing without allocating an HWND.
  // Only detached content is attached; the ManagerWindow remains unshown and
  // therefore cannot enter its official-window preview or startup handlers.
  private sealed class OffscreenPresentationSource : Wpf.PresentationSource, IDisposable
  {
    private readonly Media.VisualTarget _target = new(new Media.HostVisual());
    private bool _disposed;
    public OffscreenPresentationSource(Media.Visual root)
    {
      AddSource();
      RootVisual = root;
    }
    public override Media.Visual RootVisual
    {
      get => _target.RootVisual;
      set
      {
        var previous = _target.RootVisual;
        _target.RootVisual = value;
        RootChanged(previous, value);
      }
    }
    public override bool IsDisposed => _disposed;
    protected override Media.CompositionTarget GetCompositionTargetCore() => _target;
    public void Dispose()
    {
      if (_disposed) return;
      RootVisual = null!;
      RemoveSource();
      _target.Dispose();
      _disposed = true;
    }
  }

  private sealed class Fixture : IDisposable
  {
    public ManagerViewModel Model { get; }
    public ManagerWindow Window { get; }
    public Wpf.FrameworkElement View { get; }
    public FakeHost Host { get; } = new();
    public List<string> Calls { get; } = new();
    public bool ClientRunning { get; set; } = true;
    private readonly DreamSkinService _service;
    private readonly OffscreenPresentationSource _presentation;
    public Fixture(RuntimeProvisioner runtime, string root)
    {
      var library = Path.Combine(root, "media"); Directory.CreateDirectory(library);
      var path = Path.Combine(library, "Original preview.png");
      using (var bitmap = new Drawing.Bitmap(640, 360))
      {
        using var graphics = Drawing.Graphics.FromImage(bitmap); graphics.Clear(Drawing.Color.FromArgb(43, 123, 181));
        graphics.FillRectangle(Drawing.Brushes.Gold, 0, 0, 120, 360); bitmap.Save(path, Drawing.Imaging.ImageFormat.Png);
      }
      Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
      {
        Require(script == runtime.ManagerCommandScript, "A fixture requested a lifecycle script."); token.ThrowIfCancellationRequested();
        var action = args[args.ToList().IndexOf("-Action") + 1]; Calls.Add(action);
        object result = action switch
        {
          "NativeClientInfo" => new { codexRunning = ClientRunning, executables = new[] { Path.Combine(root, "official-fixture", "Codex.exe") } },
          "SetWallpaper" => new { themeId = "a7-ui-fixture", name = "Fixture", mediaPath = args[args.ToList().IndexOf("-Path") + 1], mediaType = "image" },
          "Pause" => new { paused = true },
          _ => throw new InvalidOperationException("Unexpected A7 command: " + action),
        };
        return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(result), ""));
      }
      var store = new SettingsStore(Path.Combine(root, "settings.json")); store.Save(new AppSettings { LibraryPath = library });
      _service = new DreamSkinService(runtime, Execute, Host, Path.Combine(root, "native-cache"), clientRunningProbe: () => ClientRunning);
      Model = new ManagerViewModel(_service, store, enableStartupIntegration: false);
      Pump(Model.InitializeAsync()); Pump(Model.ThumbnailsReady);
      Window = new ManagerWindow(Model, enableTray: false, previewCacheRoot: Path.Combine(root, "preview-cache"));
      View = Window.RootView; Window.Content = null; View.DataContext = Model;
      Wpf.Documents.TextElement.SetFontFamily(View, Window.FontFamily);
      _presentation = new OffscreenPresentationSource(View);
      Require(ReferenceEquals(Wpf.PresentationSource.FromVisual(View), _presentation) && !Window.IsVisible,
        "Only the detached content may be connected to the offscreen source.");
      Model.SelectedWallpaper = Model.Wallpapers.Single(); Pump(Window.PreviewReady);
      Layout(View, new Wpf.Size(1360, 840));
    }
    public void Dispose() { _presentation.Dispose(); Window.RequestExit(); Window.Dispose(); Model.Dispose(); _service.Dispose(); Drain(); }
  }
  private sealed class FakeHost : IWallpaperHost
  {
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    public int RevealPercent => Presentation.RevealPercent;
    public WallpaperPresentation Presentation { get; private set; } = WallpaperPresentation.Default;
    public string? LastError { get; set; }
    public string? AutomaticPauseReason { get; set; }
    public long ActiveGeneration { get; private set; }
    public int Commits { get; private set; }
    public Task ApplyAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> officialExecutables, CancellationToken token,
      WallpaperPresentation? presentation = null)
    {
      token.ThrowIfCancellationRequested(); Presentation = presentation ?? WallpaperPresentation.Default;
      IsActive = true; IsPaused = false; LastError = null; AutomaticPauseReason = null; ActiveGeneration++; Commits++;
      return Task.CompletedTask;
    }
    public void SetReveal(int value) => Presentation = Presentation with { RevealPercent = value };
    public void Pause() { IsPaused = true; IsActive = false; }
    public void Resume() { IsPaused = false; IsActive = true; }
    public void Remove() { IsActive = false; IsPaused = false; }
    public void Dispose() { }
  }
}
