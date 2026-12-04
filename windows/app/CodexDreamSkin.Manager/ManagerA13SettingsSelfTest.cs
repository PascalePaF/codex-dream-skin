using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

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

  private static void CheckNavigation(Fixture fixture, List<string> report)
  {
    var window = fixture.Window; var model = fixture.Model;
    var outline = Named<Controls.ListBox>(fixture, "SettingsOutline");
    var scroll = Named<Controls.ScrollViewer>(fixture, "SettingsScroll");
    var contents = Named<Controls.StackPanel>(fixture, "SettingsContents");
    Require(outline.Items.Count == 7 && window.SettingsNavigationEntries.Select(item => item.Label).Distinct().Count() == 7,
      "Settings outline is missing or duplicates existing categories.");
    Require(outline.Focusable && System.Windows.Input.KeyboardNavigation.GetTabNavigation(outline) == System.Windows.Input.KeyboardNavigationMode.Once,
      "The outline cannot participate in standard ListBox keyboard navigation.");
    Require(model.SelectedWallpaper is not null && model.DraftPresentation != WallpaperPresentation.Default && model.CanUndo,
      "The navigation fixture must contain a selected wallpaper with pending, undoable adjustments.");
    foreach (var light in new[] { false, true })
    foreach (var theme in new[] { "classic", "winter" })
    foreach (var size in new[] { new Wpf.Size(1040, 680), new Wpf.Size(1380, 900) })
    {
      model.IsLightTheme = light; model.AppearanceThemeId = theme;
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
        Require(Bounds(Named<Wpf.FrameworkElement>(fixture, "SettingsOutlinePanel"), fixture.View) == panelBounds &&
          Bounds(Named<Controls.Button>(fixture, "BackToLibraryButton"), fixture.View) == backBounds,
          "Scrolling moved the outline or top navigation.");
        var item = (Controls.ListBoxItem)outline.ItemContainerGenerator.ContainerFromIndex(index);
        var itemBounds = Bounds(item, fixture.View);
        Require(itemBounds.Top >= panelBounds.Top && itemBounds.Bottom <= panelBounds.Bottom && item.ActualHeight >= 40,
          "A category is hidden or has an unusable click target.");
      }
      var performance = window.SettingsNavigationEntries[1].Heading.TransformToAncestor(contents).Transform(new Wpf.Point()).Y;
      scroll.ScrollToVerticalOffset(performance + 1); Layout(fixture, size);
      Require(window.SettingsSectionIndex == 1 && outline.SelectedIndex == 1, "Manual right-pane scrolling did not update the highlighted category.");
      scroll.ScrollToEnd(); Layout(fixture, size);
      Require(window.SettingsSectionIndex == 6, "The last section cannot be reached without losing its outline highlight.");
      Require(File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(before) && model.DraftPresentation == draft &&
        ReferenceEquals(model.SelectedWallpaper, selected) && model.CanUndo == canUndo && model.CanRedo == canRedo,
        "Outline navigation altered settings, wallpaper selection, unapplied parameters or edit history.");
      if (size.Width == 1040 && theme == "winter")
      {
        Require(window.NavigateSettingsSection(2), "Cache navigation failed before render."); Layout(fixture, size);
        Render(fixture.View, size, 144, "codex-a13-settings-winter-" + (light ? "light" : "dark") + "-1040-150dpi.png");
      }
    }
    report.Add("PASS seven real outline selections / anchored content / manual scroll highlight / fixed header and index / 1040 narrow-pane and 1380 layouts / classic and winter in both palettes / 150-DPI renders / unchanged settings and wallpaper draft");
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
    cache.CancelEdit(); model.ClearMessage(); outline.SelectedIndex = 1; Layout(fixture, size);
    Require(window.SettingsSectionIndex == 1, "Correcting a rejected edit did not restore section navigation.");
    Click(Named<Controls.Button>(fixture, "BackToLibraryButton")); Layout(fixture, size);
    Require(!model.IsSettingsPage, "The fixed back button no longer returns to the wallpaper library.");
    Click(Named<Controls.Button>(fixture, "GenerationSummaryButton")); Layout(fixture, size);
    Require(model.IsSettingsPage && window.SettingsSectionIndex == 0 &&
      Named<Controls.ScrollViewer>(fixture, "SettingsScroll").VerticalOffset < 1,
      "The library's generation shortcut did not use the same indexed first section.");
    report.Add("PASS valid pending number commits once before navigation / invalid value remains visible and unsaved / cancellation recovers navigation / fixed back and generation shortcut retain their behavior");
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
    internal Fixture(RuntimeProvisioner runtime, string root)
    {
      var library = Path.Combine(root, "media"); Directory.CreateDirectory(library);
      Store = new SettingsStore(Path.Combine(root, "settings.json"));
      Store.Save(new AppSettings { LibraryPath = library, AutoCheckUpdates = false, AutoDownloadUpdates = false });
      Task<ProcessResult> Execute(string _, IReadOnlyList<string> __, CancellationToken token)
      { Commands++; throw new InvalidOperationException("Settings fixture attempted a runtime command."); }
      Model = new ManagerViewModel(new DreamSkinService(runtime, Execute, Host, Path.Combine(root, "native"), () => false), Store, enableStartupIntegration: false);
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
    public void SetReveal(int value) { } public void Pause() { } public void Resume() { } public void Remove() { } public void Dispose() { }
  }
}
