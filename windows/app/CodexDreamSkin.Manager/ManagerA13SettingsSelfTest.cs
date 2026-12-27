using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Input = System.Windows.Input;

namespace CodexDreamSkin.Manager;

// Real detached WPF controls and private settings; no HWND, OS input, runtime
// command, registered startup change, update request or official client access.
internal static class ManagerA13SettingsSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a13-settings-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var previous = SynchronizationContext.Current; var report = new List<string>();
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
      using var fixture = new Fixture(runtime, root);
      CheckNavigation(fixture, report);
      CheckPendingEdits(fixture, report);
      CheckSidebarReturn(fixture, report);
      CheckStatusbarChoice(runtime, root, report);
      Require(fixture.Commands == 0 && fixture.Host.Applies == 0 && !fixture.Window.IsVisible &&
        new System.Windows.Interop.WindowInteropHelper(fixture.Window).Handle == IntPtr.Zero,
        "Settings navigation invoked a runtime command, applied wallpaper or created a desktop window.");
      report.Add("PASS no HWND, native input, runtime/client command or implicit wallpaper Apply");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a13-settings-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(root).StartsWith("codex-a13-settings-", StringComparison.Ordinal), "Unexpected fixture cleanup root.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void CheckStatusbarChoice(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var size = new Wpf.Size(1040, 680);
    foreach (var accept in new[] { false, true })
    {
      using var fresh = new Fixture(runtime, Path.Combine(root, accept ? "enable" : "decline"), firstRun: true);
      var window = fresh.Window;
      var model = fresh.Model;
      model.IsLightTheme = accept;
      Layout(fresh, size);
      var offer = Bounds(window.StatusbarOffer, fresh.View);
      Require(model.ShowStatusbarOffer && !model.StatusbarEnabled && window.StatusbarOffer.Visibility == Wpf.Visibility.Visible &&
        offer.Contains(Bounds(window.EnableStatusbarOffer, fresh.View)) &&
        offer.Contains(Bounds(window.DeclineStatusbarOffer, fresh.View)) &&
        offer.Bottom <= Bounds(window.LibraryToolbar, fresh.View).Top && window.WallpaperItems.ActualHeight > 50,
        "An undecided new profile must offer both choices without covering the library.");
      Render(fresh.View, size, 96, accept ? "a6-welcome-light.png" : "a6-welcome-dark.png");
      using (File.Open(fresh.Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        Click(window.EnableStatusbarOffer);
      Require(model.ShowStatusbarOffer && !model.StatusbarEnabled && model.IsErrorMessage, "Saving failed but enabled monitoring.");
      model.ClearMessage();
      Click(accept ? window.EnableStatusbarOffer : window.DeclineStatusbarOffer);
      Layout(fresh, size);
      var saved = new SettingsStore(fresh.Store.SettingsPath).Load();
      Require(!model.ShowStatusbarOffer && !saved.StatusbarPromptPending && model.StatusbarEnabled == accept &&
        saved.CodexStatusbar.Enabled == accept && window.StatusbarOffer.Visibility == Wpf.Visibility.Collapsed,
        "A first-use decision was lost after reloading settings.");
      Click(window.StatusbarTabButton);
      Layout(fresh, size);
      var button = Descendants<CodexStatusbarSettingsPanel>(window.SettingsPage).Single().EnableStatusbar;
      var peer = new System.Windows.Automation.Peers.CheckBoxAutomationPeer(button);
      var toggle = (System.Windows.Automation.Provider.IToggleProvider)peer;
      Require(button.IsChecked == accept && button.ActualHeight >= 54 && button.Focusable &&
        peer.GetName().Contains("会话指标") && (toggle.ToggleState == System.Windows.Automation.ToggleState.On) == accept,
        "The switch and its screen reader state must match the saved choice.");
      Render(fresh.View, size, 96, accept ? "a6-switch-light.png" : "a6-switch-dark.png");
      toggle.Toggle(); Layout(fresh, size);
      Require(button.IsChecked != accept && fresh.Store.Load().CodexStatusbar.Enabled != accept, "Toggle did not persist.");
      toggle.Toggle(); Layout(fresh, size);
      Require(button.IsChecked == accept && fresh.Store.Load().CodexStatusbar.Enabled == accept && fresh.Commands == 0 &&
        !window.IsVisible && fresh.Host.Applies == 0, "Toggling twice lost the binding or invoked a wallpaper command.");
      using (File.Open(fresh.Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        toggle.Toggle();
      Layout(fresh, size);
      Require(model.IsErrorMessage && button.IsChecked == accept && model.StatusbarEnabled == accept &&
        fresh.Store.Load().CodexStatusbar.Enabled == accept, "A failed save left the switch in the wrong position.");
    }
    report.Add("PASS statusbar welcome / both decisions / failed save / small window / accessibility / persisted toggles");
  }

  private static void CheckNavigation(Fixture fixture, List<string> report)
  {
    var window = fixture.Window; var model = fixture.Model;
    var outline = Named<Controls.ListBox>(fixture, "SettingsOutline");
    var scroll = Named<Controls.ScrollViewer>(fixture, "SettingsScroll");
    var contents = Named<Controls.StackPanel>(fixture, "SettingsContents");
    Require(window.SettingsNavigationEntries.Select(item => item.Label).SequenceEqual(
      new[] { "自动生成", "性能控制", "缓存管理", "软件更新", "壁纸库", "管理器", "Codex 状态栏", "定时壁纸", "配置迁移", "已保存主题" }),
      "Settings outline is missing or duplicates existing categories.");
    Require(outline.Focusable && System.Windows.Input.KeyboardNavigation.GetTabNavigation(outline) == System.Windows.Input.KeyboardNavigationMode.Once,
      "The outline cannot participate in standard ListBox keyboard navigation.");
    Require(model.SelectedWallpaper is not null && model.DraftPresentation != WallpaperPresentation.Default && model.CanUndo,
      "The navigation fixture must contain a selected wallpaper with pending, undoable adjustments.");
    foreach (var light in new[] { false, true })
    foreach (var size in new[] { new Wpf.Size(1040, 680), new Wpf.Size(1380, 900) })
    {
      model.IsLightTheme = light;
      model.SaveLayout(size.Width == 1040 ? .4 : .18, .65); window.RestorePaneLayout();
      model.IsSettingsPage = true; Layout(fixture, size);
      var before = File.ReadAllBytes(fixture.Store.SettingsPath); var draft = model.DraftPresentation; var selected = model.SelectedWallpaper;
      var canUndo = model.CanUndo; var canRedo = model.CanRedo;
      var panelBounds = Bounds(Named<Wpf.FrameworkElement>(fixture, "SettingsOutlinePanel"), fixture.View);
      var backBounds = Bounds(Named<Controls.Button>(fixture, "BackToLibraryButton"), fixture.View);
      var contentBounds = Bounds(scroll, fixture.View);
      Require(panelBounds.Width >= 120 && panelBounds.Right + 10 <= contentBounds.Left && contentBounds.Right <= size.Width &&
        contentBounds.Width >= 325 && panelBounds.Top >= 95 && panelBounds.Bottom <= size.Height,
        "The fixed outline and right settings content overlap or collapse at the narrow pane size.");
      for (var index = 0; index < outline.Items.Count; index++)
      {
        if (index == outline.SelectedIndex) Require(window.NavigateSettingsSection(index), "Could not revisit selected section.");
        else outline.SelectedIndex = index; // Same route as mouse/standard ListBox arrow-key selection.
        Layout(fixture, size);
        var viewport = Descendants<Controls.ScrollContentPresenter>(scroll).First();
        var heading = window.SettingsNavigationEntries[index].Heading;
        var bounds = Bounds(heading, viewport);
        Require(window.SettingsSectionIndex == index && outline.SelectedIndex == index && bounds.Top >= -.6 && bounds.Top <= 15 &&
          bounds.Bottom <= viewport.ActualHeight + .6, $"Section {index} did not arrive at the reading position: {bounds}, viewport {viewport.ActualHeight}.");
        if (heading == window.SettingsManagerHeading)
        {
          var note = window.NativeSidebarNote;
          Require(window.FindName("ConversationScrollCheck") is null && note.ActualHeight > 0 &&
            Bounds(note, viewport).Bottom <= viewport.ActualHeight + .6 && note.Text.Contains("原生滚动条") &&
            note.Text.Contains("颜色") && note.Text.Contains("桌面端") && window.DesktopColorsCheck.IsChecked == model.MatchDesktopColors,
            "Manager settings must explain native sidebar colors and retain the independent desktop theme choice.");
          var cards = window.DesktopPaletteCards;
          var rows = DesktopPalettePreview.Rows(new WallpaperSample(Media.Colors.OrangeRed, Media.Colors.RoyalBlue, .41));
          cards.DataContext = new { DesktopPalettes = rows };
          Layout(fixture, size);
          var swatches = Descendants<Controls.TextBlock>(cards).ToArray();
          Require(cards.Items.Count == 2 && cards.ActualHeight > 35 && rows.All(row => swatches.Any(t =>
            t.Text == row.Colors.Accent && t.Foreground is Media.SolidColorBrush brush &&
            brush.Color.ToString().EndsWith(row.Colors.Accent[1..], StringComparison.OrdinalIgnoreCase))) &&
            swatches.All(t => Bounds(t, cards).Right <= cards.ActualWidth + 1 && t.ActualHeight > 0),
            "Both theme cards must wrap, show the correct bound colors and fit the settings page.");
          cards.ClearValue(Wpf.FrameworkElement.DataContextProperty);
          Layout(fixture, size);
          Require(cards.Items.Count == 0, "No palette should remain after unlink.");
        }
        Require(Bounds(Named<Wpf.FrameworkElement>(fixture, "SettingsOutlinePanel"), fixture.View) == panelBounds &&
          Bounds(Named<Controls.Button>(fixture, "BackToLibraryButton"), fixture.View) == backBounds,
          "Scrolling moved the outline or top navigation.");
        var item = (Controls.ListBoxItem)outline.ItemContainerGenerator.ContainerFromIndex(index);
        var itemBounds = Bounds(item, fixture.View);
        Require(itemBounds.Top >= panelBounds.Top && itemBounds.Bottom <= panelBounds.Bottom && item.ActualHeight >= 40,
          "A category is hidden or has an unusable click target.");
        if (size.Width == 1380 && window.SettingsNavigationEntries[index].Label is "性能控制" or "定时壁纸" or "配置迁移")
          Render(fixture.View, size, 96, $"codex-section-{index}-{(light ? "light" : "dark")}.png");
      }
      var performance = window.SettingsNavigationEntries[1].Heading.TransformToAncestor(contents).Transform(new Wpf.Point()).Y;
      scroll.ScrollToVerticalOffset(performance + 1); Layout(fixture, size);
      Require(window.SettingsSectionIndex == 1 && outline.SelectedIndex == 1, "Manual right-pane scrolling did not update the highlighted category.");
      scroll.ScrollToEnd(); Layout(fixture, size);
      Require(window.SettingsSectionIndex == outline.Items.Count - 1, "The last section cannot be reached without losing its outline highlight.");
      Require(File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(before) && model.DraftPresentation == draft &&
        ReferenceEquals(model.SelectedWallpaper, selected) && model.CanUndo == canUndo && model.CanRedo == canRedo,
        "Outline navigation altered settings, wallpaper selection, unapplied parameters or edit history.");
      if (size.Width == 1040)
      {
        Require(window.NavigateSettingsSection(2), "Cache navigation failed before render."); Layout(fixture, size);
        Render(fixture.View, size, 144, "codex-a13-settings-" + (light ? "light" : "dark") + "-1040-150dpi.png");
      }
    }
    report.Add("PASS ten real outline selections / anchored content / manual scroll highlight / fixed header and index / 1040 narrow-pane and 1380 layouts / both light and dark modes / 150-DPI renders / unchanged settings and wallpaper draft");
  }

  private static void CheckPendingEdits(Fixture fixture, List<string> report)
  {
    var window = fixture.Window; var model = fixture.Model; var size = new Wpf.Size(1280, 800);
    var outline = Named<Controls.ListBox>(fixture, "SettingsOutline");
    Require(window.NavigateSettingsSection(5), "Manager section not available."); Layout(fixture, size);
    var history = Named<DraftNumberSlider>(fixture, "UndoHistoryLimitEditor");
    history.Editor.BeginEdit(); history.Editor.Editor.Text = "37";
    outline.SelectedIndex = 2; Layout(fixture, size);
    Require(model.UndoHistoryLimit == 37 && fixture.Store.Load().UndoHistoryLimit == 37 && !history.Editor.IsEditing &&
      window.SettingsSectionIndex == 2, "Selecting a category lost a valid pending history-limit input.");
    var cache = Named<DraftNumberSlider>(fixture, "CacheLimitEditor"); var oldLimit = model.CacheLimitGiB;
    var before = File.ReadAllBytes(fixture.Store.SettingsPath);
    cache.Editor.BeginEdit(); cache.Editor.Editor.Text = "2048";
    outline.SelectedIndex = 1; Layout(fixture, size);
    Require(window.SettingsSectionIndex == 2 && outline.SelectedIndex == 2 && cache.Editor.IsEditing &&
      cache.Editor.Editor.Text == "2048" && model.CacheLimitGiB == oldLimit && File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(before),
      "Category navigation hid an invalid pending value or saved a fallback value.");
    var originalGroup = model.SelectedGroup;
    var groups = Named<Controls.ListBox>(fixture, "GroupsList");
    var target = model.Groups.First(group => group.Id != originalGroup?.Id);
    var row = (Controls.ListBoxItem)groups.ItemContainerGenerator.ContainerFromItem(target);
    foreach (var button in new[] { Input.MouseButton.Left, Input.MouseButton.Right })
    {
      var press = new Input.MouseButtonEventArgs(Input.Mouse.PrimaryDevice, Environment.TickCount, button)
        { RoutedEvent = Input.Mouse.PreviewMouseDownEvent, Source = row };
      row.RaiseEvent(press);
      Require(press.Handled && model.IsSettingsPage && model.SelectedGroup == originalGroup && ReferenceEquals(groups.SelectedItem, originalGroup),
        "A group press bypassed an invalid settings edit.");
    }
    Click(window.BackToLibraryButton);
    Require(model.IsSettingsPage && window.HandleShortcut(Input.Key.F, Input.ModifierKeys.Control) &&
      model.IsSettingsPage && cache.Editor.IsEditing && cache.Editor.Editor.Text == "2048" &&
      File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(before),
      "Back or Ctrl+F hid an invalid numeric editor or persisted an invalid setting.");
    cache.CancelEdit(); model.ClearMessage(); outline.SelectedIndex = 1; Layout(fixture, size);
    Require(window.SettingsSectionIndex == 1, "Correcting a rejected edit did not restore section navigation.");
    Require(window.NavigateSettingsSection(2), "Could not revisit the rejected editor.");
    cache.Editor.BeginEdit(); cache.Editor.Editor.Text = "18";
    Require(window.HandleShortcut(Input.Key.F, Input.ModifierKeys.Control) && !model.IsSettingsPage &&
      !cache.Editor.IsEditing && fixture.Store.Load().CacheLimitGiB == 18,
      "Ctrl+F did not commit the corrected value before opening the library.");
    Click(window.SettingsButton); Layout(fixture, size);
    Click(Named<Controls.Button>(fixture, "BackToLibraryButton")); Layout(fixture, size);
    Require(!model.IsSettingsPage, "The fixed back button no longer returns to the wallpaper library.");
    Click(Named<Controls.Button>(fixture, "GenerationSummaryButton")); Layout(fixture, size);
    Require(model.IsSettingsPage && window.SettingsSectionIndex == 0 &&
      Named<Controls.ScrollViewer>(fixture, "SettingsScroll").VerticalOffset < 1,
      "The library's generation shortcut did not use the same indexed first section.");
    report.Add("PASS numeric edits survive rejected category, group, Back and Ctrl+F navigation / valid values commit before leaving / generation shortcut retains its behavior");
  }

  private static void CheckSidebarReturn(Fixture fixture, List<string> report)
  {
    var window = fixture.Window;
    var model = fixture.Model;
    var size = new Wpf.Size(1480, 860);
    var settings = Named<Controls.Button>(fixture, "SettingsButton");
    var statusbar = Named<Controls.Button>(fixture, "StatusbarTabButton");
    Click(Named<Controls.Button>(fixture, "BackToLibraryButton")); Layout(fixture, size);
    Click(settings); Layout(fixture, size);
    Click(settings); Layout(fixture, size);
    Require(!model.IsSettingsPage && !window.IsExpandedPreview, "A second settings click did not return to the library.");
    window.SetExpandedPreview(true);
    window.SetAdvancedOpen(true);
    window.ArrangeExpandedPreview(OfficialWindowPreviewStatus.Hidden, new System.Drawing.Rectangle(0, 0, 800, 450), new Wpf.DpiScale(1, 1));
    Click(window.CanvasZoomIn);
    var zoom = window.CanvasZoomLabel.Text; var selected = model.SelectedWallpaper; var draft = model.DraftPresentation;
    Require(zoom == "125%", "The navigation fixture did not start with a zoomed canvas.");
    Click(settings); Layout(fixture, size);
    Require(window.NavigateSettingsSection(2), "Could not select the cache section."); Layout(fixture, size);
    var usage = Named<Controls.CheckBox>(fixture, "ResourceUsageCheckBox");
    var lowGpu = Named<Controls.CheckBox>(fixture, "LowGpuPlaybackCheckBox");
    Require(lowGpu.IsChecked == false, "Existing installations must retain their video quality.");
    lowGpu.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, true);
    Layout(fixture, size);
    Require(fixture.Store.Load().LowGpuPlayback && fixture.Host.LowGpu, "Changing playback quality did not reach the active host and saved preferences.");
    var adaptive = Named<Controls.CheckBox>(fixture, "AdaptivePlaybackCheckBox");
    var decision = Named<Controls.TextBlock>(fixture, "PlaybackDecisionText");
    Require(adaptive.IsChecked == false && lowGpu.IsEnabled, "Manual playback must be available on upgrade.");
    adaptive.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, true);
    Layout(fixture, size);
    Require(fixture.Store.Load().AdaptivePlayback && !lowGpu.IsEnabled && lowGpu.IsChecked == true &&
      decision.Text.StartsWith("智能") && decision.ActualWidth > 180, "Adaptive playback did not preserve the selected manual option or explain its current decision.");
    adaptive.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, false);
    Layout(fixture, size);
    Require(!fixture.Store.Load().AdaptivePlayback && lowGpu.IsEnabled && lowGpu.IsChecked == true && decision.Text.StartsWith("手动"),
      "Switching back from adaptive playback lost the manual mode.");
    var schedule = window.SchedulePanel;
    schedule.TimeEditor.Text = "11:15";
    Require(window.PendingEditorPrompt?.Contains("定时壁纸") == true, "The installation prompt did not identify the pending schedule.");
    Click(schedule.ResetScheduleButton);
    Require(window.PendingEditorPrompt is null, "The editor still blocked updates after reset.");
    lowGpu.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, false);
    Layout(fixture, size);
    Require(!fixture.Store.Load().LowGpuPlayback && !fixture.Host.LowGpu, "Switching back did not restore automatic quality.");
    Require(usage.IsChecked == true, "Older settings must keep the existing resource display.");
    usage.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, false);
    Layout(fixture, size);
    Require(!fixture.Store.Load().ShowManagerResourceUsage && window.ResourceStatusCard.Visibility == Wpf.Visibility.Collapsed,
      "The resource display preference did not hide the sampler or persist.");
    Click(statusbar); Layout(fixture, size);
    Require(window.SettingsNavigationEntries[window.SettingsSectionIndex].Label == "Codex 状态栏" &&
      window.AdvancedPage.Visibility == Wpf.Visibility.Collapsed && window.AdvancedColumn.ActualWidth < 1,
      "The statusbar tab did not show its settings over the full work area.");
    var enable = Descendants<CodexStatusbarSettingsPanel>(window.SettingsPage).Single().EnableStatusbar;
    Require(enable.IsChecked == false && !model.ShowStatusbarOffer, "Upgrades stay opt-in without another prompt.");
    Render(fixture.View, size, 96, "codex-a16-statusbar-settings.png");
    enable.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, true);
    Require(model.StatusbarEnabled && fixture.Store.Load().CodexStatusbar.Enabled, "The statusbar switch did not save its preference.");
    enable.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, false);
    Click(statusbar); Layout(fixture, size);
    Require(model.IsSettingsPage && window.SettingsSectionIndex == 2, "The previous settings section was lost.");
    Require(window.HandleShortcut(System.Windows.Input.Key.Escape, System.Windows.Input.ModifierKeys.None), "Escape did not return from settings.");
    Layout(fixture, size);
    Require(!model.IsSettingsPage && window.IsExpandedPreview && window.IsAdvancedOpen &&
      window.AdvancedPage.Visibility == Wpf.Visibility.Visible && window.ExpandedPreviewPage.Visibility == Wpf.Visibility.Visible &&
      window.CanvasZoomLabel.Text == zoom && model.SelectedWallpaper == selected && model.DraftPresentation == draft,
      "Returning from settings lost the canvas, zoom, advanced drawer, selection or unapplied edits.");
    Click(statusbar); Layout(fixture, size);
    Click(settings); Layout(fixture, size);
    Click(settings); Layout(fixture, size);
    Require(window.SettingsNavigationEntries[window.SettingsSectionIndex].Label == "Codex 状态栏", "Settings did not return to the statusbar tab.");
    Click(Named<Controls.Button>(fixture, "BackToLibraryButton")); Layout(fixture, size);
    Require(!model.IsSettingsPage && !window.IsExpandedPreview, "Explicit library navigation retained the expanded canvas.");
    report.Add("PASS second-click and Escape navigation / sidebar history / canvas zoom, open drawer, selection and draft survive settings");
  }

  private static void Render(Wpf.FrameworkElement root, Wpf.Size size, double dpi, string name)
  {
    var bitmap = new Imaging.RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi / 96), (int)Math.Ceiling(size.Height * dpi / 96), dpi, dpi, Media.PixelFormats.Pbgra32);
    bitmap.Render(root);
    var colors = new HashSet<int>(); var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4]; bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
    for (var offset = 0; offset < pixels.Length; offset += 68) colors.Add((pixels[offset + 2] << 16) | (pixels[offset + 1] << 8) | pixels[offset]);
    Require(colors.Count > 30, "Settings render is blank.");
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    using var file = File.Create(Path.Combine(Path.GetTempPath(), name)); encoder.Save(file);
  }
  private static void Layout(Fixture fixture, Wpf.Size size)
  {
    for (var pass = 0; pass < 3; pass++)
    { fixture.View.Measure(size); fixture.View.Arrange(new Wpf.Rect(size)); fixture.View.UpdateLayout(); Drain(); }
  }
  private static Wpf.Rect Bounds(Wpf.FrameworkElement item, Media.Visual ancestor) => item.TransformToAncestor(ancestor).TransformBounds(new Wpf.Rect(item.RenderSize));
  private static T Named<T>(Fixture fixture, string name) where T : Wpf.FrameworkElement => (T)fixture.Window.FindName(name);
  private static IEnumerable<T> Descendants<T>(Wpf.DependencyObject parent) where T : Wpf.DependencyObject
  { for (var index = 0; index < Media.VisualTreeHelper.GetChildrenCount(parent); index++) { var child = Media.VisualTreeHelper.GetChild(parent, index); if (child is T match) yield return match; foreach (var descendant in Descendants<T>(child)) yield return descendant; } }
  private static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
  private static void Drain()
  { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException("A13 settings: " + message); }
  private sealed class Fixture : IDisposable
  {
    internal SettingsStore Store { get; }
    internal ManagerViewModel Model { get; }
    internal ManagerWindow Window { get; }
    internal Wpf.FrameworkElement View => Window.RootView;
    internal EmptyHost Host { get; } = new();
    internal int Commands { get; private set; }
    internal Fixture(RuntimeProvisioner runtime, string root, bool firstRun = false)
    {
      var library = Path.Combine(root, "media"); Directory.CreateDirectory(library);
      Store = new SettingsStore(Path.Combine(root, "settings.json"));
      var settings = firstRun ? Store.Load() : new AppSettings();
      settings.LibraryPath = library;
      settings.AutoCheckUpdates = settings.AutoDownloadUpdates = false;
      Store.Save(settings); // A tray launch may save unrelated options before the first visible window.
      Task<ProcessResult> Execute(string _, IReadOnlyList<string> __, CancellationToken token)
      { Commands++; throw new InvalidOperationException("Settings fixture attempted a runtime command."); }
      Model = new ManagerViewModel(new DreamSkinService(runtime, Execute, Host, Path.Combine(root, "native"), () => false), Store, enableStartupIntegration: false);
      if (firstRun)
      {
        Window = new ManagerWindow(Model, enableTray: false, previewCacheRoot: Path.Combine(root, "preview"));
        return;
      }
      var bitmap = Imaging.BitmapSource.Create(2, 2, 96, 96, Media.PixelFormats.Bgra32, null,
        new byte[] { 80, 120, 180, 255, 180, 120, 80, 255, 120, 180, 80, 255, 80, 180, 120, 255 }, 8);
      bitmap.Freeze();
      var imagePath = Path.Combine(library, "draft.png"); var encoder = new Imaging.PngBitmapEncoder();
      encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap)); using (var output = File.Create(imagePath)) encoder.Save(output);
      var file = new FileInfo(imagePath);
      var card = new WallpaperCard(new WallpaperItem(imagePath, "Settings fixture", ".PNG", WallpaperKind.Image, file.Length, file.LastWriteTime)) { Thumbnail = bitmap };
      Model.Wallpapers.Add(card); Model.SelectedWallpaper = card;
      Model.BeginSettingsEdit(); Model.RevealPercent = 37; Model.Brightness = 12; Model.FitMode = WallpaperFitMode.Fit; Model.EndSettingsEdit();
      Window = new ManagerWindow(Model, false, enableTray: false, Path.Combine(root, "preview"));
      Model.IsSettingsPage = true;
    }
    public void Dispose() { Window.Dispose(); Model.Dispose(); }
  }
  private sealed class EmptyHost : IWallpaperHost
  {
    public int Applies { get; private set; }
    public bool IsActive => false; public bool IsPaused => false; public int RevealPercent => 25;
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> clients, CancellationToken token, WallpaperPresentation? presentation = null)
    { Applies++; throw new InvalidOperationException("Settings fixture attempted a wallpaper Apply."); }
    internal bool LowGpu { get; private set; }
    public void SetLowGpuPlayback(bool enabled) => LowGpu = enabled;
    public void SetReveal(int value) { } public void Pause() { } public void Resume() { } public void Remove() { } public void Dispose() { }
  }
}
