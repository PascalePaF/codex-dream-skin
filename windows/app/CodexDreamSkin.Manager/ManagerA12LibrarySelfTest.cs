using System.Text.Json;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Imaging = System.Windows.Media.Imaging;
using Media = System.Windows.Media;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal static class ManagerA12LibrarySelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a12-library-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root); var previous = SynchronizationContext.Current; var report = new List<string>();
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      Query(root); report.Add("PASS combined kind/source/favorite filters and stable sorting");
      using var fixture = new Fixture(runtime, root); var model = fixture.Model;
      Wait(model.InitializeAsync()); Wait(model.ThumbnailsReady);
      Wait(model.CreateGroupAsync("Batch")); var group = model.Groups.Single(value => value.Name == "Batch");
      model.SelectedGroup = model.Groups.Single(value => value.Id == WallpaperLibraryState.AllGroupId); Wait(model.ReloadLibraryAsync()); Wait(model.ThumbnailsReady);
      var survivor = model.Wallpapers.First(); var thumbnail = survivor.Thumbnail;
      model.SelectedWallpaper = survivor; model.DisplayMode = WallpaperDisplayMode.LightReadingPriority; model.RevealPercent = 100;
      Require(model.DisplayExplanation.Contains("穿透") && model.CanApply, "100% physical consequence or range is missing.");
      model.MarkWallpaper(model.Wallpapers[1], true); model.MarkWallpaper(model.Wallpapers[3], true, extend: true);
      Require(model.BatchSelectionCount == 3 && !model.BatchCanRemoveFromGroup, "Shift selection or built-in group rules failed.");
      Wait(model.AddBatchToGroupAsync(group));
      Require(fixture.Store.Load().LibraryGroups.Single(value => value.Name == "Batch").WallpaperKeys.Count == 3, "Bulk group edit was not persisted.");
      model.MarkWallpaper(model.Wallpapers[1], true); model.MarkWallpaper(model.Wallpapers[2], true);
      Wait(model.RemoveBatchFromLibraryAsync()); Wait(model.ThumbnailsReady);
      Require(model.Wallpapers.Count == 2 && ReferenceEquals(model.Wallpapers.First(), survivor) && ReferenceEquals(survivor.Thumbnail, thumbnail) &&
        ReferenceEquals(model.SelectedWallpaper, survivor), "Bulk removal reset surviving cards, thumbnail or preview selection.");
      Require(model.DisplayMode == WallpaperDisplayMode.LightReadingPriority && model.RevealPercent == 100, "Bulk removal changed the surviving draft.");
      Require(fixture.Paths.All(File.Exists), "Bulk removal deleted source files.");
      Wait(model.ToggleFavoriteAsync(survivor)); model.FavoritesOnly = true; Wait(model.ReloadLibraryAsync());
      Require(model.Wallpapers.Count == 1 && model.IsFavorite(survivor), "Favorites filter lost its saved membership.");
      model.SelectVisibleForBatch(); model.KindFilter = LibraryKindFilter.Video;
      Require(model.BatchSelectionCount == 0, "Changing filters retained hidden batch selections.");
      Wait(model.ReloadLibraryAsync()); model.KindFilter = LibraryKindFilter.All; model.FavoritesOnly = false; Wait(model.ReloadLibraryAsync());
      report.Add("PASS range selection / group assignment / source-preserving removal / retained cards and preview / favorites / filter selection reset");
      model.CacheLimitGiB = 23; model.GenerateOnlyOnAcPower = true; model.GenerateOnlyWhenIdle = true;
      model.PauseGenerationWhenFullscreen = true; model.GenerationIdleSeconds = 75; model.AutoCheckUpdates = false; model.AutoDownloadUpdates = false;
      var saved = fixture.Store.Load();
      Require(saved.CacheLimitGiB == 23 && saved.GenerateOnlyOnAcPower && saved.GenerateOnlyWhenIdle && saved.PauseGenerationWhenFullscreen &&
        saved.GenerationIdleSeconds == 75 && !saved.AutoCheckUpdates && !saved.AutoDownloadUpdates, "A12 preferences were not saved.");
      model.CacheLimitGiB = 0; model.GenerationIdleSeconds = 1;
      Require(model.CacheLimitGiB == 23 && model.GenerationIdleSeconds == 75, "Invalid performance/cache values were accepted.");
      Require(model.ReserveUpdate() && model.IsUpdateReserved && !model.CanApply && !model.CanManageCache && !model.CanEnqueueImports,
        "Update reservation did not protect active work.");
      model.ReleaseUpdateReservation(); Require(model.CanApply && model.CanManageCache, "Update reservation did not release UI work.");
      report.Add("PASS persisted bounded settings / update reservation flush and mutual exclusion");
      Layout(fixture, report);
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a12-library-self-test.log"), report);
      var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root).StartsWith("codex-a12-library-", StringComparison.Ordinal), "Unexpected fixture path.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, true);
    }
  }
  private static void Query(string root)
  {
    WallpaperItem Item(string name, WallpaperKind kind, WallpaperSource source, int length, int age) =>
      new(Path.Combine(root, name + ".png"), name, ".PNG", kind, length, new DateTime(2026, 1, 1).AddDays(age), source);
    var image = Item("a", WallpaperKind.Image, WallpaperSource.Library, 9, 1);
    var video = Item("c", WallpaperKind.Video, WallpaperSource.WallpaperEngine, 15, 0);
    var scene = Item("b", WallpaperKind.Scene, WallpaperSource.WallpaperEngine, 12, 2);
    var items = new[] { image, video, scene }; var favorites = new[] { WallpaperLibraryState.KeyFor(scene) };
    Require(LibraryQuery.Apply(items, LibraryKindFilter.All, LibraryOriginFilter.WallpaperEngine, LibrarySortOrder.Largest, false, favorites).SequenceEqual(new[] { video, scene }), "Source and size filters disagree.");
    Require(LibraryQuery.Apply(items, LibraryKindFilter.Scene, LibraryOriginFilter.All, LibrarySortOrder.Newest, true, favorites).Single() == scene, "Combined filters disagree.");
    Require(LibraryQuery.Apply(items, LibraryKindFilter.All, LibraryOriginFilter.All, LibrarySortOrder.Name, false, favorites).SequenceEqual(new[] { image, scene, video }), "Name sort failed.");
    Require(LibraryQuery.Apply(items, LibraryKindFilter.All, LibraryOriginFilter.All, LibrarySortOrder.Newest, false, favorites).SequenceEqual(new[] { scene, image, video }), "Newest sort failed.");
  }
  private static void Layout(Fixture fixture, List<string> report)
  {
    using var window = new ManagerWindow(fixture.Model, false, enableTray: false);
    var root = window.RootView;
    foreach (var size in new[] { new Wpf.Size(1040, 740), new Wpf.Size(1380, 900) })
    {
      root.Measure(size); root.Arrange(new Wpf.Rect(size)); root.UpdateLayout(); Drain(); root.UpdateLayout();
      foreach (var name in new[] { "KindFilterSelector", "OriginFilterSelector", "LibrarySortSelector", "DisplayModeSelector" })
      {
        var control = (Wpf.FrameworkElement)window.FindName(name);
        Require(control.ActualWidth > 70 && control.ActualHeight > 20, name + " collapsed.");
      }
      Require(((WpfFocusSlider)window.FindName("RevealSlider")).Maximum == 100, "Real slider stops below 100.");
    }
    fixture.Model.IsSettingsPage = true; Drain(); root.Measure(new(1380, 900)); root.Arrange(new(0, 0, 1380, 900)); root.UpdateLayout(); Drain();
    var scroll = (Controls.ScrollViewer)window.FindName("SettingsScroll");
    Require(scroll.ScrollableHeight > 300, "Settings cannot scroll through new sections.");
    foreach (var name in new[] { "PerformanceSection", "CacheSection", "UpdateSection" })
      Require(((Wpf.FrameworkElement)window.FindName(name)).ActualHeight > 100, name + " has no layout.");
    scroll.ScrollToVerticalOffset(510); Drain(); root.UpdateLayout();
    var bitmap = new Imaging.RenderTargetBitmap(1380, 900, 96, 96, Media.PixelFormats.Pbgra32); bitmap.Render(root);
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    using (var stream = File.Create(Path.Combine(Path.GetTempPath(), "codex-a12-settings.png"))) encoder.Save(stream);
    Require(new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero, "Offscreen UI test created a real window.");
    report.Add("PASS real small/large WPF filter and display controls / scrollable performance-cache-update settings / offscreen rendering");
  }
  private static void Wait(Task task)
  {
    var timer = System.Diagnostics.Stopwatch.StartNew();
    while (!task.IsCompleted) { if (timer.Elapsed > TimeSpan.FromSeconds(25)) throw new TimeoutException("A12 fixture timed out."); Drain(); Thread.Sleep(1); }
    task.GetAwaiter().GetResult(); Drain();
  }
  private static void Drain()
  { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
  private sealed class Fixture : IDisposable
  {
    internal SettingsStore Store { get; }
    internal ManagerViewModel Model { get; }
    internal List<string> Paths { get; } = new();
    internal Fixture(RuntimeProvisioner runtime, string root)
    {
      var media = Path.Combine(root, "media"); Directory.CreateDirectory(media);
      for (var i = 0; i < 4; i++)
      {
        var path = Path.Combine(media, $"wallpaper-{i}.png"); Paths.Add(path);
        using var bitmap = new Bitmap(96, 54); using var canvas = Graphics.FromImage(bitmap); canvas.Clear(Color.SteelBlue);
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png); File.SetLastWriteTime(path, new DateTime(2026, 1, 4).AddDays(-i));
      }
      Store = new SettingsStore(Path.Combine(root, "settings.json")); Store.Save(new AppSettings { LibraryPath = media });
      Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token) => throw new InvalidOperationException("A12 library test must not invoke runtime or official client.");
      Model = new ManagerViewModel(new DreamSkinService(runtime, Execute, new EmptyHost(), Path.Combine(root, "native"), () => false), Store, enableStartupIntegration: false);
    }
    public void Dispose() => Model.Dispose();
  }
  private sealed class EmptyHost : IWallpaperHost
  {
    public bool IsActive => false; public bool IsPaused => false; public int RevealPercent => 25;
    public WallpaperFitMode FitMode => WallpaperFitMode.Fill; public long ActiveGeneration => 0;
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> exe, CancellationToken token, WallpaperPresentation? presentation = null) => throw new InvalidOperationException("Unexpected apply.");
    public void SetReveal(int value) { } public void Pause() { } public void Resume() { } public void Remove() { } public void Dispose() { }
  }
}
