using System.Diagnostics;
using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace CodexDreamSkin.Manager;

// Only private settings/images and injected status snapshots are used. No
// monitor, renderer, encoder, Explorer, desktop HWND or official client runs.
internal static class ManagerA9MonitorUiSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "STA is required.");
    var context = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var directory = Path.Combine(Path.GetTempPath(), "codex-a9-monitor-ui-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var report = new List<string>();
    try
    {
      using var fixture = new Fixture(runtime, directory);
      CheckPreferences(fixture, report);
      CheckStatusIsolation(fixture, report);
      CheckSceneMenu(fixture, report);
      RenderLayouts(fixture, report);
      CheckExit(fixture, report);
      Require(fixture.Calls == 0 && fixture.Host.Touches == fixture.InitialHostTouches,
        "Monitor UI invoked a real operation or changed the wallpaper host after initialization.");
      report.Add("PASS private fixtures / no monitor start, process, input, HWND, source deletion or automatic Apply");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a9-monitor-ui-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(context);
      var temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(directory).StartsWith(temporary, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(directory).StartsWith("codex-a9-monitor-ui-", StringComparison.Ordinal), "Unexpected fixture cleanup path.");
      SettingsStore.EnsureNoReparsePoints(directory);
      Directory.Delete(directory, recursive: true);
    }
  }

  private static void CheckPreferences(Fixture fixture, List<string> report)
  {
    var model = fixture.Model;
    var enabled = Named<Controls.CheckBox>(fixture, "AutoGenerateEnabledCheckBox");
    var video = Named<Controls.CheckBox>(fixture, "AutoGenerateVideoCheckBox");
    var duration = Named<Controls.ComboBox>(fixture, "GenerationDurationSelector");
    model.IsSettingsPage = true; Layout(fixture, new Wpf.Size(1280, 800));
    Require(model.AutoGenerateEnabled && model.AutoGenerateVideo && model.AutoGenerateVideoSeconds == 10 &&
      enabled.IsChecked == true && video.IsChecked == true && Equals(duration.SelectedValue, 10),
      "Auto-monitor/video defaults or selected duration were not bound.");
    foreach (var value in new[] { 5, 10, 15, 30 })
    {
      duration.SelectedValue = value; Drain();
      Require(model.AutoGenerateVideoSeconds == value, "The video duration selector did not update the model.");
      Layout(fixture, new Wpf.Size(1280, 800));
      var presenter = duration.Template.FindName("SelectionPresenter", duration) as Wpf.DependencyObject;
      Require(presenter is not null && Descendants<Controls.TextBlock>(presenter).Any(text => text.Text == $"{value} 秒"),
        "The duration selector displays an object instead of the selected label.");
      var loaded = new SettingsStore(fixture.Store.SettingsPath).Load();
      Require(loaded.AutoGenerateVideoSeconds == value, "Video duration was not persisted.");
    }
    video.IsChecked = false; Drain();
    Require(!model.AutoGenerateVideo && !duration.IsEnabled, "Disabling video left its duration active.");
    enabled.IsChecked = false; Drain();
    var disabledSettings = new SettingsStore(fixture.Store.SettingsPath).Load();
    Require(!disabledSettings.AutoGenerateEnabled && !disabledSettings.AutoGenerateVideo, "Monitor toggles were not persisted independently.");
    enabled.IsChecked = true; video.IsChecked = true; duration.SelectedValue = 10; Drain();
    var saved = File.ReadAllBytes(fixture.Store.SettingsPath);
    using (new FileStream(fixture.Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    { enabled.IsChecked = false; Drain(); }
    Require(model.AutoGenerateEnabled && enabled.IsChecked == true && model.IsErrorMessage &&
      File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(saved), "A failed monitor preference save did not roll back its checkbox.");
    model.ClearMessage();
    Require(new SettingsStore(fixture.Store.SettingsPath).Load().ExtensionData?["fixtureUnrelated"].GetString() == "preserve",
      "Monitor preference writes discarded unrelated settings.");
    report.Add("PASS monitor/video defaults / all four actual duration labels / independent persistence / failed-save rollback / unrelated settings preserved");
  }

  private static void CheckStatusIsolation(Fixture fixture, List<string> report)
  {
    var model = fixture.Model;
    model.SelectedWallpaper = model.Wallpapers[0]; model.RevealPercent = 32;
    Pump(fixture.Window.PreviewReady);
    var selected = model.SelectedWallpaper; var draft = model.DraftPresentation;
    var library = model.Wallpapers.Select(card => card.Item.Path).ToArray();
    var applyState = model.ApplyState; var applyProgress = model.ApplyProgress;
    model.ReportError(new IOException("保留当前操作的提示")); var message = model.Message;
    foreach (var phase in new[] { WallpaperAutoRenderPhase.Generating, WallpaperAutoRenderPhase.WaitingStable,
      WallpaperAutoRenderPhase.WaitingRetry, WallpaperAutoRenderPhase.CacheFull, WallpaperAutoRenderPhase.Pausing,
      WallpaperAutoRenderPhase.Paused, WallpaperAutoRenderPhase.Stopping, WallpaperAutoRenderPhase.Stopped })
    {
      var failure = phase == WallpaperAutoRenderPhase.WaitingRetry ? "私有夹具：场景尚未准备完成，稍后重试。" : null;
      model.UpdateAutoRenderSnapshot(Snapshot(phase, failure));
      Layout(fixture, new Wpf.Size(1060, 680));
      Require(Named<Controls.TextBlock>(fixture, "GenerationStatusLabel").Text == model.GenerationStatusText &&
        !string.IsNullOrWhiteSpace(model.GenerationStatusText) &&
        Named<Controls.TextBlock>(fixture, "GenerationCurrentItemLabel").Text == model.GenerationCurrentItem &&
        Named<Controls.TextBlock>(fixture, "GenerationQueueLabel").Text == model.GenerationQueueText &&
        Named<Controls.TextBlock>(fixture, "GenerationCacheLabel").Text == model.GenerationCacheText &&
        Named<Controls.Button>(fixture, "GenerationPauseButton").IsEnabled == model.GenerationCanPause,
        "A monitor status field or pause availability did not follow the current snapshot.");
      Require((Named<Controls.Border>(fixture, "GenerationErrorPanel").Visibility == Wpf.Visibility.Visible) == model.GenerationHasError,
        "The recent error panel did not follow monitor errors.");
      if (failure is not null)
        Require(Named<Controls.TextBlock>(fixture, "GenerationErrorLabel").Text.Contains(failure), "The real monitor failure disappeared from its panel.");
      Require(model.SelectedWallpaper == selected && model.DraftPresentation == draft &&
        model.Wallpapers.Select(card => card.Item.Path).SequenceEqual(library) && model.ApplyState == applyState &&
        model.ApplyProgress == applyProgress && model.Message == message,
        "Background generation changed a draft, library, Apply progress or an unrelated user message.");
    }
    model.UpdateAutoRenderSnapshot(Snapshot(WallpaperAutoRenderPhase.Generating));
    Click(Named<Controls.Button>(fixture, "GenerationPauseButton")); PumpUntil(() => model.GenerationIsPaused);
    Require((string?)Named<Controls.Button>(fixture, "GenerationPauseButton").Content == model.GenerationPauseLabel,
      "The pause action did not update its visible label.");
    Click(Named<Controls.Button>(fixture, "GenerationPauseButton")); PumpUntil(() => !model.GenerationIsPaused);
    model.ClearMessage();
    model.IsSettingsPage = false; Layout(fixture, new Wpf.Size(1060, 680));
    Click(Named<Controls.Button>(fixture, "GenerationSummaryButton")); Drain();
    Require(model.IsSettingsPage && model.SelectedWallpaper == selected && model.DraftPresentation == draft,
      "The library monitor link did not open settings or altered the wallpaper draft.");
    report.Add("PASS live snapshot status/error/queue/cache / no Apply or library mutation / pause-resume / lightweight library link retains draft");
  }

  private static void CheckSceneMenu(Fixture fixture, List<string> report)
  {
    var path = Path.Combine(fixture.Root, "private-scene", "scene.pkg");
    var reference = new WallpaperEngineReference { WorkshopId = "12345", WorkshopRoot = Path.Combine(fixture.Root, "workshop"),
      RelativePath = "scene.pkg", Name = "私有场景" };
    var card = new WallpaperCard(new WallpaperItem(path, reference.Name, ".PKG", WallpaperKind.Scene, 1, DateTime.UtcNow,
      WallpaperSource.WallpaperEngine, reference));
    var menu = fixture.Window.BuildWallpaperContextMenu(card);
    Require(menu.Items.OfType<Controls.MenuItem>().SingleOrDefault(item => item.Name == "AddGeneratedVideoMenuItem") is { Header: "载入已生成的动态视频" },
      "Scene context menu has no explicit generated-video library action.");
    menu = fixture.Window.BuildWallpaperContextMenu(fixture.Model.Wallpapers[0]);
    Require(!menu.Items.OfType<Controls.MenuItem>().Any(item => item.Name == "AddGeneratedVideoMenuItem"),
      "A local image incorrectly offers the scene-generated video action.");
    report.Add("PASS generated-video action is available only for a Wallpaper Engine scene; menu construction executes nothing");
  }

  private static void RenderLayouts(Fixture fixture, List<string> report)
  {
    foreach (var light in new[] { false, true })
    foreach (var size in new[] { new Wpf.Size(1280, 800), new Wpf.Size(1060, 680) })
    {
      fixture.Model.IsLightTheme = light; fixture.Model.IsSettingsPage = true;
      fixture.Model.UpdateAutoRenderSnapshot(Snapshot(WallpaperAutoRenderPhase.Generating));
      Named<Controls.ScrollViewer>(fixture, "SettingsScroll").ScrollToTop(); Layout(fixture, size);
      foreach (var name in new[] { "AutoGenerateEnabledCheckBox", "AutoGenerateVideoCheckBox", "GenerationDurationSelector",
        "GenerationPauseButton", "OpenGeneratedFolderButton" })
      {
        var control = Named<Wpf.FrameworkElement>(fixture, name);
        var bounds = Bounds(control, fixture.View);
        Require(bounds.Width >= 50 && bounds.Height >= 18 && bounds.Left >= 0 && bounds.Right <= size.Width + 1 &&
          bounds.Top >= 48 && bounds.Bottom <= size.Height + 1, "The monitor setting/action is clipped: " + name);
      }
      var settings = Named<Controls.ScrollViewer>(fixture, "SettingsScroll");
      Require(settings.ScrollableHeight > 0, "The added monitor section made lower settings unreachable instead of scrollable.");
      Render(fixture, size, $"codex-a9-monitor-settings-{(light ? "light" : "dark")}-{size.Width:0}x{size.Height:0}.png", size.Width < 1100 ? 144 : 96);
      fixture.Model.IsSettingsPage = false; Layout(fixture, size);
      var summary = Named<Controls.Button>(fixture, "GenerationSummaryButton");
      var toolbar = Named<Controls.Grid>(fixture, "LibraryToolbar");
      var boundsInToolbar = Bounds(summary, toolbar);
      Require(boundsInToolbar.Left >= 0 && boundsInToolbar.Right <= toolbar.ActualWidth + 1 &&
        boundsInToolbar.Bottom <= toolbar.ActualHeight + 1 && summary.ActualWidth >= 50 &&
        Named<Controls.Border>(fixture, "ApplyProgressArea").Visibility == Wpf.Visibility.Collapsed,
        "The lightweight monitor status overlaps the library or occupies Apply progress.");
      if (size.Width == 1060)
        Render(fixture, size, $"codex-a9-monitor-library-{(light ? "light" : "dark")}-1060x680.png", 144);
    }
    fixture.Model.IsLightTheme = false; fixture.Model.IsSettingsPage = true;
    fixture.Model.UpdateAutoRenderSnapshot(Snapshot(WallpaperAutoRenderPhase.WaitingRetry,
      "当前项目未完成：私有夹具中的渲染器暂不可用。已完成文件仍保留，稍后重试。"));
    Named<Controls.ScrollViewer>(fixture, "SettingsScroll").ScrollToTop(); Layout(fixture, new Wpf.Size(1060, 680));
    Render(fixture, new Wpf.Size(1060, 680), "codex-a9-monitor-error-dark-1060x680.png", 144);
    Require(new System.Windows.Interop.WindowInteropHelper(fixture.Window).Handle == IntPtr.Zero && !fixture.Window.IsVisible,
      "Offscreen monitor layout created a desktop window.");
    report.Add("PASS both themes / 1280 and 1060 logical sizes / 150 DPI offscreen images / scrollable settings and visible actions / independent library status");
  }

  private static void CheckExit(Fixture fixture, List<string> report)
  {
    var closed = 0; fixture.Window.Closed += (_, _) => closed++;
    fixture.Window.RequestExit(); fixture.Window.RequestExit();
    Require(closed == 0, "RequestExit closed synchronously inside a possible Closing callback.");
    PumpUntil(() => closed == 1);
    Require(new System.Windows.Interop.WindowInteropHelper(fixture.Window).Handle == IntPtr.Zero,
      "Asynchronous cleanup created a desktop window.");
    report.Add("PASS exit leaves the Closing stack asynchronously, handles repeated requests once, and closes without a desktop HWND");
  }

  private static WallpaperAutoRenderSnapshot Snapshot(WallpaperAutoRenderPhase phase, string? failure = null) => new(phase,
    CompletedCount: 4, QueuedCount: 2, WaitingCount: 1, CurrentName: "海风与天际线 · 私有测试项目",
    Progress: 37, Stage: phase switch
    {
      WallpaperAutoRenderPhase.Generating => "正在录制 4K 视频 · 37%",
      WallpaperAutoRenderPhase.WaitingStable => "等待下载完成并稳定",
      WallpaperAutoRenderPhase.WaitingRetry => "生成失败，等待重试",
      WallpaperAutoRenderPhase.CacheFull => "缓存已达 10 GiB，已暂停生成",
      WallpaperAutoRenderPhase.Pausing => "正在停止当前生成…",
      WallpaperAutoRenderPhase.Paused => "后台生成已暂停",
      WallpaperAutoRenderPhase.Stopping => "正在结束后台生成…",
      WallpaperAutoRenderPhase.Stopped => "后台生成已停止",
      _ => "等待新下载",
    }, LatestFailure: failure,
    CacheBytes: phase == WallpaperAutoRenderPhase.CacheFull ? 10L * 1024 * 1024 * 1024 : 1536L * 1024 * 1024,
    Enabled: true, IsPaused: phase is WallpaperAutoRenderPhase.Paused or WallpaperAutoRenderPhase.Pausing, NextAttemptUtc: null);

  private sealed class Fixture : IDisposable
  {
    public string Root { get; }
    public SettingsStore Store { get; }
    public FakeHost Host { get; } = new();
    public DreamSkinService Service { get; }
    public ManagerViewModel Model { get; }
    public ManagerWindow Window { get; }
    public Wpf.FrameworkElement View { get; }
    public int Calls { get; private set; }
    public int InitialHostTouches { get; }
    public Fixture(RuntimeProvisioner runtime, string root)
    {
      Root = root;
      var library = Path.Combine(root, "media"); Directory.CreateDirectory(library);
      var path = Path.Combine(library, "私有几何壁纸.png");
      using (var bitmap = new Drawing.Bitmap(480, 270))
      using (var graphics = Drawing.Graphics.FromImage(bitmap))
      { graphics.Clear(Drawing.Color.FromArgb(31, 74, 102)); graphics.FillEllipse(Drawing.Brushes.Gold, 90, 50, 150, 150); bitmap.Save(path, Drawing.Imaging.ImageFormat.Png); }
      Store = new SettingsStore(Path.Combine(root, "settings.json"));
      Store.Save(new AppSettings { LibraryPath = library, LocalWallpaperPaths = new() { path },
        ExtensionData = new() { ["fixtureUnrelated"] = JsonSerializer.SerializeToElement("preserve") } });
      Service = new DreamSkinService(runtime, (_, _, _) =>
      { Calls++; throw new InvalidOperationException("Monitor UI attempted a command."); }, Host, Path.Combine(root, "native-cache"));
      InitialHostTouches = Host.Touches;
      Require(InitialHostTouches == 1, "Service initialization did not perform exactly its one saved-opacity assignment.");
      Model = new ManagerViewModel(Service, Store, enableStartupIntegration: false);
      Pump(Model.InitializeAsync()); Pump(Model.ThumbnailsReady);
      Require(Model.Wallpapers.Count == 1, "The private fixture image was not loaded.");
      Window = new ManagerWindow(Model, enableTray: false, previewCacheRoot: Path.Combine(root, "preview-cache"));
      View = Window.RootView; Window.Content = null; View.DataContext = Model;
      Wpf.Documents.TextElement.SetFontFamily(View, Window.FontFamily);
      Wpf.Documents.TextElement.SetFontSize(View, Window.FontSize);
      Layout(this, new Wpf.Size(1280, 800));
    }
    public void Dispose() { Pump(Model.StopAutoRenderAsync()); Window.Dispose(); Model.Dispose(); Service.Dispose(); }
  }
  private sealed class FakeHost : IWallpaperHost
  {
    public int Touches { get; private set; }
    public bool IsActive => false;
    public bool IsPaused => false;
    public int RevealPercent => 25;
    public Task ApplyAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> officialExecutables,
      CancellationToken cancellationToken, WallpaperPresentation? presentation = null)
    { Touches++; throw new InvalidOperationException("Monitor UI attempted to apply a wallpaper."); }
    public void SetReveal(int percent) { Touches++; }
    public void Pause() { Touches++; }
    public void Resume() { Touches++; }
    public void Remove() { Touches++; }
    public void Dispose() { }
  }
  private static void Render(Fixture fixture, Wpf.Size size, string name, double dpi)
  {
    var bitmap = new Imaging.RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi / 96), (int)Math.Ceiling(size.Height * dpi / 96), dpi, dpi, Media.PixelFormats.Pbgra32);
    bitmap.Render(fixture.View);
    var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4]; bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
    var colors = new HashSet<int>();
    for (var index = 0; index < pixels.Length; index += 68) colors.Add((pixels[index + 2] << 16) | (pixels[index + 1] << 8) | pixels[index]);
    Require(colors.Count > 30, "The monitor rendering is blank.");
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    using var output = File.Create(Path.Combine(Path.GetTempPath(), name)); encoder.Save(output);
  }
  private static Wpf.Rect Bounds(Wpf.FrameworkElement element, Media.Visual ancestor) =>
    element.TransformToAncestor(ancestor).TransformBounds(new Wpf.Rect(element.RenderSize));
  private static T Named<T>(Fixture fixture, string name) where T : Wpf.FrameworkElement =>
    fixture.Window.FindName(name) as T ?? throw new InvalidOperationException("Missing monitor control: " + name);
  private static IEnumerable<T> Descendants<T>(Wpf.DependencyObject parent) where T : Wpf.DependencyObject
  {
    if (parent is T match) yield return match;
    for (var index = 0; index < Media.VisualTreeHelper.GetChildrenCount(parent); index++)
      foreach (var child in Descendants<T>(Media.VisualTreeHelper.GetChild(parent, index))) yield return child;
  }
  private static void Layout(Fixture fixture, Wpf.Size size)
  { fixture.View.Measure(size); fixture.View.Arrange(new Wpf.Rect(size)); fixture.View.UpdateLayout(); Drain(); }
  private static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("A9 monitor UI: " + message); }
  private static void Pump(Task task) { PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
  private static void PumpUntil(Func<bool> condition)
  {
    var timer = Stopwatch.StartNew();
    while (!condition()) { if (timer.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("A9 monitor UI fixture timed out."); Drain(); Thread.Sleep(2); }
  }
  private static void Drain()
  {
    var frame = new DispatcherFrame();
    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame);
  }
}
