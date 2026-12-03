using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Input = System.Windows.Input;
using Drawing = System.Drawing;

namespace CodexDreamSkin.Manager;

// Detached WPF content only: no Window.Show, native handle, OS keyboard/mouse,
// external file drop, official client, real settings or wallpaper host.
internal static class ManagerA8UiSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "STA is required.");
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var directory = Path.Combine(Path.GetTempPath(), "codex-a8-ui-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var report = new List<string>();
    try
    {
      using var fixture = new Fixture(runtime, directory);
      CheckShell(fixture, report);
      CheckDrop(fixture, report);
      CheckA11HistoryAndThemes(fixture, report);
      CheckShortcutsAndEmptyState(fixture, report);
      RenderShell(fixture, report);
      Require(!fixture.Window.IsVisible && new System.Windows.Interop.WindowInteropHelper(fixture.Window).Handle == IntPtr.Zero,
        "The fixture created or showed a desktop window.");
      Require(fixture.Host.ApplyCount == 0 && fixture.Commands.Count == 0,
        "Navigation, search or local import implicitly applied a wallpaper or requested a client command.");
      report.Add("PASS no HWND, OS input, official client command or implicit Apply");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a8-ui-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(directory).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(directory).StartsWith("codex-a8-ui-fixture-", StringComparison.Ordinal) &&
        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0, "Unexpected fixture cleanup path.");
      Directory.Delete(directory, recursive: true);
    }
  }

  private static void CheckShell(Fixture fixture, List<string> report)
  {
    BrandResources.ValidateEmbeddedAssets();
    var window = fixture.Window;
    var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(window);
    Require(window.WindowStyle == Wpf.WindowStyle.None && !window.AllowsTransparency && chrome is not null &&
      chrome.CaptionHeight == 48 && chrome.ResizeBorderThickness.Left > 0 &&
      window.ResizeMode is Wpf.ResizeMode.CanResize or Wpf.ResizeMode.CanResizeWithGrip,
      "The new shell lost its native resize/caption contract or enabled layered transparency.");
    Require(window.Title == $"{BrandResources.Name} · {window.ViewModel.Version}" && window.Icon is not null &&
      Named<Controls.TextBlock>(fixture.View, "CaptionText").Text == window.Title,
      "The title bar lost the product name, version or taskbar icon.");
    Require(Named<Controls.Image>(fixture.View, "BrandLogo").Source is Imaging.BitmapSource { PixelWidth: > 16, PixelHeight: > 16 },
      "The title bar is missing the real raster brand resource.");
    foreach (var name in new[] { "MinimizeButton", "MaximizeButton", "CloseButton" })
      Require(System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(Named<Controls.Button>(fixture.View, name)),
        "A caption action is inside the draggable non-client region: " + name);
    Require(Named<Wpf.FrameworkElement>(fixture.View, "LibraryPage").AllowDrop &&
      Named<Controls.ListBox>(fixture.View, "GroupsList").AllowDrop,
      "File import or independent group reordering is disabled.");
    Require(Named<Wpf.FrameworkElement>(fixture.View, "LibraryEmptyState").Visibility == Wpf.Visibility.Visible &&
      Named<Controls.TextBlock>(fixture.View, "EmptyLibraryTitle").Text == "还没有壁纸",
      "An empty initial library has no clear empty state.");
    report.Add("PASS real brand images, frameless native WindowChrome, interactive caption buttons and initial empty library");
  }

  private static void CheckDrop(Fixture fixture, List<string> report)
  {
    var source = Path.Combine(fixture.Directory, "source", "Dropped wallpaper.png");
    Directory.CreateDirectory(Path.GetDirectoryName(source)!);
    using (var bitmap = new Drawing.Bitmap(420, 240))
    {
      using var graphics = Drawing.Graphics.FromImage(bitmap);
      graphics.Clear(Drawing.Color.FromArgb(43, 123, 181));
      graphics.FillRectangle(Drawing.Brushes.Gold, 0, 0, 95, 240);
      bitmap.Save(source, Drawing.Imaging.ImageFormat.Png);
    }
    var original = File.ReadAllBytes(source);
    var unsupported = Path.Combine(fixture.Directory, "source", "notes.txt"); File.WriteAllText(unsupported, "fixture");
    var directory = Path.Combine(fixture.Directory, "source", "folder.png"); Directory.CreateDirectory(directory);
    var movie = Path.Combine(fixture.Directory, "source", "movie.mp4"); File.WriteAllBytes(movie, new byte[] { 0, 1, 2, 3 });
    var valid = FileDrop(source, source.ToUpperInvariant());
    Require(ManagerWindow.TryReadDroppedFiles(valid, out var paths) && paths.Length == 1 &&
      paths[0].Equals(source, StringComparison.OrdinalIgnoreCase), "Duplicate FileDrop paths were not normalized.");
    Require(ManagerWindow.TryReadDroppedFiles(FileDrop(movie), out _), "Supported video FileDrop metadata was rejected.");
    foreach (var invalid in new[] { FileDrop(directory), FileDrop(unsupported), FileDrop(source, unsupported),
      FileDrop(Path.Combine(fixture.Directory, "missing.png")), new Wpf.DataObject(Wpf.DataFormats.Text, source) })
      Require(!ManagerWindow.TryReadDroppedFiles(invalid, out _), "A directory, mixed/unsupported/missing payload was accepted.");
    var groupData = FileDrop(source); groupData.SetData("CodexDreamSkin.LibraryGroup", "all");
    Require(!ManagerWindow.TryReadDroppedFiles(groupData, out _), "A group reorder payload entered the file importer.");
    Pump(fixture.Window.ImportDroppedFilesAsync(valid));
    Require(fixture.Model.Wallpapers.Count == 1 && File.ReadAllBytes(source).SequenceEqual(original) &&
      fixture.Store.Load().LocalWallpaperPaths.Any(path => path.Equals(source, StringComparison.OrdinalIgnoreCase)) &&
      fixture.Host.ApplyCount == 0, "FileDrop did not add a reference without changing/applying the source.");
    Pump(fixture.Window.ImportDroppedFilesAsync(FileDrop(source, unsupported)));
    Require(fixture.Model.IsErrorMessage && fixture.Model.Wallpapers.Count == 1,
      "A rejected drop partially imported files or failed to report the problem.");
    fixture.Model.ClearMessage();
    fixture.Model.SelectedWallpaper = fixture.Model.Wallpapers.Single();
    Pump(fixture.Model.ThumbnailsReady); Pump(fixture.Window.PreviewReady);
    Require(Named<Wpf.FrameworkElement>(fixture.View, "LibraryEmptyState").Visibility == Wpf.Visibility.Collapsed,
      "The initial empty state covered the imported wallpaper.");
    report.Add("PASS bounded FileDrop data, duplicates, unsupported/directory rejection, independent group payload and reference-only import");
  }

  private static void CheckA11HistoryAndThemes(Fixture fixture, List<string> report)
  {
    var model = fixture.Model; var window = fixture.Window; var view = fixture.View;
    var first = model.SelectedWallpaper!;
    var secondPath = Path.Combine(fixture.Directory, "source", "Second wallpaper.png");
    File.Copy(first.Item.Path, secondPath);
    var second = new WallpaperCard(first.Item with { Path = secondPath, Name = "Second" }) { Thumbnail = first.Thumbnail };
    window.SetAdvancedOpen(true); Layout(view, new Wpf.Size(1360, 840));
    var panel = Named<AdvancedWallpaperPanel>(view, "AdvancedPanel");
    model.Brightness = 13;
    Require(window.HandleShortcut(Input.Key.Z, Input.ModifierKeys.Control, view) && model.Brightness == 0 && model.CanRedo,
      "Ctrl+Z did not undo the selected wallpaper through the window routing.");
    Require(window.HandleShortcut(Input.Key.Y, Input.ModifierKeys.Control, view) && model.Brightness == 13,
      "Ctrl+Y did not redo the selected wallpaper through the window routing.");
    var exposure = (DraftNumberSlider)panel.FindName("ExposureEditor");
    exposure.Editor.BeginEdit(); exposure.Editor.Editor.Text = .4.ToString(System.Globalization.CultureInfo.CurrentCulture);
    Require(!window.HandleShortcut(Input.Key.Z, Input.ModifierKeys.Control, exposure.Editor.Editor) && model.Exposure == 0,
      "Wallpaper undo intercepted the text field's local undo.");
    model.SelectedWallpaper = second;
    Require(model.DraftPresentation == WallpaperPresentation.Default, "Changing wallpapers copied the previous editor's pending value.");
    model.SelectedWallpaper = first;
    Require(model.Exposure == .4 && model.Brightness == 13, "Selection did not commit a valid pending value to the previous wallpaper.");
    Click(Named<Controls.Button>(view, "UndoSettingsButton"));
    Require(model.Exposure == 0 && model.Brightness == 13, "The fixed undo button was not wired to the current wallpaper.");
    Click(Named<Controls.Button>(view, "RedoSettingsButton"));
    Require(model.Exposure == .4, "The fixed redo button did not replay the committed setting.");

    Click(Named<Controls.Button>(view, "SettingsButton")); Layout(view, new Wpf.Size(1360, 840));
    var history = Named<DraftNumberSlider>(view, "UndoHistoryLimitEditor");
    Require(model.UndoHistoryLimit == 20 && history.Minimum == 1 && history.Maximum == 100,
      "The history setting lost its default or supported range.");
    history.Editor.BeginEdit(); history.Editor.Editor.Text = "3";
    Require(history.CommitEdit() && model.UndoHistoryLimit == 3 && fixture.Store.Load().UndoHistoryLimit == 3,
      "The history limit input did not persist through the actual binding.");
    history.Editor.BeginEdit(); history.Editor.Editor.Text = "101";
    Require(!history.CommitEdit() && model.UndoHistoryLimit == 3, "The history UI accepted more than 100 steps.");
    history.CancelEdit(); model.ClearMessage(); model.UndoHistoryLimit = 20;
    Require(!window.HandleShortcut(Input.Key.Z, Input.ModifierKeys.Control, view), "Settings navigation triggered wallpaper undo.");

    Click(Named<Controls.Button>(view, "ThemesButton")); Layout(view, new Wpf.Size(1360, 840));
    Require(window.IsThemesPage && Named<Controls.Border>(view, "SettingsPage").Visibility == Wpf.Visibility.Collapsed &&
      Named<Controls.Border>(view, "ThemesPage").Visibility == Wpf.Visibility.Visible &&
      Named<Wpf.FrameworkElement>(view, "LibraryPage").Visibility == Wpf.Visibility.Collapsed,
      "The theme page did not replace the merged content area.");
    var settingsBounds = Bounds(view, Named<Controls.Button>(view, "SettingsButton"));
    var themeBounds = Bounds(view, Named<Controls.Button>(view, "ThemesButton"));
    var modeBounds = Bounds(view, Named<Controls.Button>(view, "ManagerThemeButton"));
    Require(settingsBounds.Bottom <= themeBounds.Top + .5 && themeBounds.Bottom <= modeBounds.Top + .5,
      "The theme entry is not between settings and the light/dark switch.");
    var page = Named<ManagerThemePage>(view, "AppearanceThemePage");
    Click(page.WinterCardButton); Drain();
    Require(model.AppearanceThemeId == "winter" && window.Theme.ThemeId == "winter" && page.SelectedThemeId == "winter" &&
      fixture.Store.Load().AppearanceThemeId == "winter", "The real winter theme card failed to save and apply.");
    var draft = model.DraftPresentation;
    foreach (var light in new[] { false, true })
    {
      model.IsLightTheme = light; Layout(view, new Wpf.Size(1360, 840));
      Require(window.Theme.IsLight == light && window.Theme.ThemeId == "winter" && model.DraftPresentation == draft,
        "Changing winter light/dark mode changed wallpaper parameters or lost the theme selection.");
      SaveA11Snapshot(view, "themes-" + (light ? "light" : "dark"));
    }
    Click(Named<Controls.Primitives.ToggleButton>(view, "LibraryTitleToggle")); Layout(view, new Wpf.Size(1360, 840));
    Require(!model.IsSettingsPage, "The theme page could not return to the library.");
    foreach (var light in new[] { false, true })
    {
      model.IsLightTheme = light; Layout(view, new Wpf.Size(1360, 840));
      SaveA11Snapshot(view, "library-" + (light ? "light" : "dark"));
    }
    foreach (var name in new[] { "WinterHeaderDecoration", "WinterSidebarDecoration" })
      Require(!Named<WinterThemeDecoration>(view, name).IsHitTestVisible, "A winter decoration intercepted input.");
    Click(Named<Controls.Button>(view, "ThemesButton")); Layout(view, new Wpf.Size(1360, 840));
    var settingsBefore = File.ReadAllBytes(fixture.Store.SettingsPath);
    using (new FileStream(fixture.Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read)) Click(page.ClassicCardButton);
    Require(model.AppearanceThemeId == "winter" && page.SelectedThemeId == "winter" && window.Theme.ThemeId == "winter" &&
      File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(settingsBefore), "A failed theme save changed the visible theme or user settings.");
    model.ClearMessage(); Click(page.ClassicCardButton); Drain();
    Require(model.AppearanceThemeId == "classic" && window.Theme.ThemeId == "classic", "Classic theme could not be restored.");
    Click(Named<Controls.Button>(view, "SettingsButton")); Layout(view, new Wpf.Size(1360, 840));
    Require(!window.IsThemesPage && Named<Controls.Border>(view, "SettingsPage").Visibility == Wpf.Visibility.Visible,
      "Settings could not reopen after theme navigation.");
    Click(Named<Controls.Button>(view, "BackToLibraryButton")); model.IsLightTheme = false; model.ResetAdvancedSettings();
    Pump(window.PreviewReady); Layout(view, new Wpf.Size(1360, 840));
    report.Add("PASS A11 real window history shortcuts/buttons, pending-editor selection isolation, configurable history, winter page persistence/failure rollback and classic return");

    static void Click(Controls.Primitives.ButtonBase button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
  }

  private static void SaveA11Snapshot(Wpf.FrameworkElement view, string name)
  {
    var bitmap = new Imaging.RenderTargetBitmap(1360, 840, 96, 96, Media.PixelFormats.Pbgra32);
    bitmap.Render(view);
    using var stream = File.Create(Path.Combine(Path.GetTempPath(), "codex-a11-window-" + name + ".png"));
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap)); encoder.Save(stream);
  }

  private static void CheckShortcutsAndEmptyState(Fixture fixture, List<string> report)
  {
    var window = fixture.Window; var view = fixture.View; var model = fixture.Model;
    model.IsSettingsPage = true;
    Require(window.HandleShortcut(Input.Key.F, Input.ModifierKeys.Control) && !model.IsSettingsPage &&
      ReferenceEquals(Input.FocusManager.GetFocusedElement(view), Named<Controls.TextBox>(view, "SearchBox")),
      "Ctrl+F did not return to the library and target its search input.");
    Require(!window.HandleShortcut(Input.Key.F, Input.ModifierKeys.None) &&
      !window.HandleShortcut(Input.Key.F, Input.ModifierKeys.Control | Input.ModifierKeys.Alt),
      "The shortcut handler consumed unrelated typing.");
    window.SetExpandedPreview(true); window.SetAdvancedOpen(true); Layout(view, new Wpf.Size(1360, 840));
    var editor = Named<InlineEditText>(view, "ExpandedRevealEditor");
    var reveal = model.RevealPercent; editor.BeginEdit(); editor.Editor.Text = "59";
    Require(Escape() && !editor.IsEditing && model.RevealPercent == reveal && window.IsAdvancedOpen && window.IsExpandedPreview,
      "Escape did not cancel editing before changing pane state.");
    Require(Escape() && !window.IsAdvancedOpen && window.IsExpandedPreview,
      "The second Escape did not close only the advanced pane.");
    Require(Escape() && !window.IsExpandedPreview && !Escape(),
      "Escape did not leave the expanded preview, or consumed the key with no dismissible UI.");

    model.SearchText = "definitely-no-fixture-match"; Pump(model.ReloadLibraryAsync()); Layout(view, new Wpf.Size(1360, 840));
    Require(model.Wallpapers.Count == 0 && Named<Wpf.FrameworkElement>(view, "LibraryEmptyState").Visibility == Wpf.Visibility.Visible &&
      Named<Controls.TextBlock>(view, "EmptyLibraryTitle").Text == "没有找到壁纸" &&
      Named<Controls.Button>(view, "ClearSearchButton").Visibility == Wpf.Visibility.Visible &&
      Named<Controls.Button>(view, "EmptyClearSearchButton").Visibility == Wpf.Visibility.Visible,
      "No-search-results and empty-library states are indistinguishable or cannot clear the search.");
    Named<Controls.Button>(view, "ClearSearchButton").RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
    Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady); Layout(view, new Wpf.Size(1360, 840));
    Require(model.SearchText == "" && model.Wallpapers.Count == 1 &&
      Named<Controls.Button>(view, "ClearSearchButton").Visibility == Wpf.Visibility.Collapsed,
      "Clear search did not restore the library results.");
    report.Add("PASS Ctrl+F navigation, local Escape routing with edit/advanced/expanded precedence and clearable no-results state");

    bool Escape()
    {
      var args = new Input.KeyEventArgs(Input.Keyboard.PrimaryDevice, fixture.Presentation, 0, Input.Key.Escape)
        { RoutedEvent = Input.Keyboard.PreviewKeyDownEvent };
      view.RaiseEvent(args);
      return args.Handled;
    }
  }

  private static void RenderShell(Fixture fixture, List<string> report)
  {
    foreach (var light in new[] { false, true })
    {
      fixture.Model.IsLightTheme = light; Drain();
      foreach (var size in new[] { new Wpf.Size(1040, 680), new Wpf.Size(1360, 840) })
      {
        Layout(fixture.View, size);
        var caption = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "ModernTitleBar"));
        Require(caption.Top >= 0 && caption.Bottom <= 48.5 && caption.Right <= size.Width + .5,
          "The custom caption overflows its dedicated top row.");
        var previous = caption.Left;
        foreach (var name in new[] { "MinimizeButton", "MaximizeButton", "CloseButton" })
        {
          var button = Bounds(fixture.View, Named<Controls.Button>(fixture.View, name));
          Require(button.Width >= 32 && button.Height >= 30 && button.Left >= previous &&
            button.Top >= caption.Top && button.Right <= caption.Right + .5 && button.Bottom <= caption.Bottom + .5,
            "A caption button is clipped or overlaps another action: " + name);
          previous = button.Right;
        }
        foreach (var name in new[] { "SidebarPage", "LibraryPage", "SmallPreviewPage" })
        {
          var body = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, name));
          Require(body.Top >= caption.Bottom - .5 && body.Bottom <= size.Height + .5,
            "A content pane overlaps the title bar or extends outside the shell: " + name);
        }
        foreach (var dpi in new[] { 96d, 144d, 192d })
        {
          var bitmap = new Imaging.RenderTargetBitmap((int)(size.Width * dpi / 96), (int)(size.Height * dpi / 96),
            dpi, dpi, Media.PixelFormats.Pbgra32);
          bitmap.Render(fixture.View);
          foreach (var name in new[] { "BrandLogo" })
            Require(NonBackgroundPixels(bitmap, Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, name)), dpi,
              ((Media.SolidColorBrush)fixture.View.FindResource("SurfaceBrush")).Color) > 12,
              "The real brand image rendered blank at " + dpi + " DPI: " + name);
          if (dpi == 96)
          {
            var path = Path.Combine(Path.GetTempPath(), $"codex-a8-ui-{(light ? "light" : "dark")}-{(int)size.Width}.png");
            using var stream = File.Create(path); var encoder = new Imaging.PngBitmapEncoder();
            encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap)); encoder.Save(stream);
          }
        }
      }
      fixture.Window.SetExpandedPreview(true); fixture.Window.SetAdvancedOpen(true);
      Layout(fixture.View, new Wpf.Size(1040, 840));
      var stage = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "ExpandedPreviewStage"));
      var advanced = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "AdvancedPage"));
      Require(stage.Top >= 48 && stage.Right < advanced.Left && advanced.Right <= 1040.5,
        "The enlarged preview or advanced pane overlaps the new shell.");
      fixture.Window.SetAdvancedOpen(false); fixture.Window.SetExpandedPreview(false);
    }
    report.Add("PASS 1040/1360 shell geometry, real logo pixels at 96/144/192 DPI, light/dark palettes and advanced/expanded layout");
  }

  private static int NonBackgroundPixels(Imaging.BitmapSource bitmap, Wpf.Rect rect, double dpi, Media.Color background)
  {
    var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4]; bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
    var scale = dpi / 96; var count = 0;
    for (var y = Math.Max(0, (int)(rect.Top * scale)); y < Math.Min(bitmap.PixelHeight, (int)(rect.Bottom * scale)); y++)
      for (var x = Math.Max(0, (int)(rect.Left * scale)); x < Math.Min(bitmap.PixelWidth, (int)(rect.Right * scale)); x++)
      {
        var offset = (y * bitmap.PixelWidth + x) * 4;
        if (pixels[offset + 3] > 200 && Math.Abs(pixels[offset + 2] - background.R) +
          Math.Abs(pixels[offset + 1] - background.G) + Math.Abs(pixels[offset] - background.B) > 45) count++;
      }
    return count;
  }
  private static Wpf.DataObject FileDrop(params string[] files) => new(Wpf.DataFormats.FileDrop, files);
  private static T Named<T>(Wpf.FrameworkElement root, string name) where T : Wpf.FrameworkElement =>
    Descendants(root).OfType<T>().FirstOrDefault(element => element.Name == name) ??
    throw new InvalidOperationException("Missing A8 UI: " + name);
  private static IEnumerable<Wpf.DependencyObject> Descendants(Wpf.DependencyObject root)
  {
    yield return root;
    if (root is not Media.Visual) yield break;
    for (var index = 0; index < Media.VisualTreeHelper.GetChildrenCount(root); index++)
      foreach (var child in Descendants(Media.VisualTreeHelper.GetChild(root, index))) yield return child;
  }
  private static Wpf.Rect Bounds(Wpf.FrameworkElement root, Wpf.FrameworkElement element) =>
    element.TransformToAncestor(root).TransformBounds(new Wpf.Rect(element.RenderSize));
  private static void Layout(Wpf.FrameworkElement root, Wpf.Size size)
  { root.Measure(size); root.Arrange(new Wpf.Rect(new Wpf.Point(), size)); root.UpdateLayout(); Drain(); root.UpdateLayout(); }
  private static void Drain()
  {
    var frame = new DispatcherFrame();
    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
    Dispatcher.PushFrame(frame);
  }
  private static void Pump(Task task)
  {
    if (!task.IsCompleted)
    {
      var dispatcher = Dispatcher.CurrentDispatcher; var frame = new DispatcherFrame();
      var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
      timer.Tick += (_, _) => frame.Continue = false;
      _ = task.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false)),
        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
      timer.Start(); try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
      if (!task.IsCompleted) throw new TimeoutException("A8 UI fixture timed out.");
    }
    task.GetAwaiter().GetResult(); Drain();
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A8 UI fixture: " + message); }

  private sealed class OffscreenSource : Wpf.PresentationSource, IDisposable
  {
    private readonly Media.VisualTarget _target = new(new Media.HostVisual());
    private bool _disposed;
    public OffscreenSource(Media.Visual visual) { AddSource(); RootVisual = visual; }
    public override Media.Visual RootVisual
    {
      get => _target.RootVisual;
      set { var previous = _target.RootVisual; _target.RootVisual = value; RootChanged(previous, value); }
    }
    public override bool IsDisposed => _disposed;
    protected override Media.CompositionTarget GetCompositionTargetCore() => _target;
    public void Dispose()
    { if (_disposed) return; RootVisual = null!; RemoveSource(); _target.Dispose(); _disposed = true; }
  }
  private sealed class Fixture : IDisposable
  {
    public string Directory { get; }
    public SettingsStore Store { get; }
    public ManagerViewModel Model { get; }
    public ManagerWindow Window { get; }
    public Wpf.FrameworkElement View { get; }
    public FakeHost Host { get; } = new();
    public List<string> Commands { get; } = new();
    public OffscreenSource Presentation { get; }
    private readonly DreamSkinService _service;
    public Fixture(RuntimeProvisioner runtime, string directory)
    {
      Directory = directory;
      var library = Path.Combine(directory, "library"); System.IO.Directory.CreateDirectory(library);
      Store = new SettingsStore(Path.Combine(directory, "settings.json")); Store.Save(new AppSettings { LibraryPath = library });
      Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
      {
        Commands.Add(script + string.Join(" ", args));
        throw new InvalidOperationException("A8 UI navigation must not execute a client command.");
      }
      _service = new DreamSkinService(runtime, Execute, Host, Path.Combine(directory, "native-cache"), clientRunningProbe: () => true);
      Model = new ManagerViewModel(_service, Store, enableStartupIntegration: false);
      Pump(Model.InitializeAsync());
      Window = new ManagerWindow(Model, enableTray: false, previewCacheRoot: Path.Combine(directory, "preview-cache"));
      View = Window.RootView; Window.Content = null; View.DataContext = Model;
      Wpf.Documents.TextElement.SetFontFamily(View, Window.FontFamily);
      Presentation = new OffscreenSource(View);
      Layout(View, new Wpf.Size(1360, 840));
    }
    public void Dispose()
    { Presentation.Dispose(); Window.RequestExit(); Window.Dispose(); Model.Dispose(); _service.Dispose(); Drain(); }
  }
  private sealed class FakeHost : IWallpaperHost
  {
    public int ApplyCount { get; private set; }
    public bool IsActive => false;
    public bool IsPaused => false;
    public int RevealPercent => 25;
    public Task ApplyAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> officialExecutables,
      CancellationToken cancellationToken, WallpaperPresentation? presentation = null)
    { ApplyCount++; throw new InvalidOperationException("A8 navigation must not implicitly apply a wallpaper."); }
    public void SetReveal(int value) { }
    public void Pause() { }
    public void Resume() { }
    public void Remove() { }
    public void Dispose() { }
  }
}
