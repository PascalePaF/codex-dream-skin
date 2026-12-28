using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Imaging = System.Windows.Media.Imaging;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

internal static class ManagerA13ThumbnailSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a13-thumbnails-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root); var previous = SynchronizationContext.Current; var report = new List<string>();
    try
    {
      SynchronizationContext.SetSynchronizationContext(null);
      CacheContracts(root, report).GetAwaiter().GetResult();
      CompleteImages(root, report);
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
      BackgroundResidency(root, report);
      ReplaceViewport(root, report);
      Library(runtime, root, report);
      report.Add("PASS no desktop HWND, official commands, source modification, disk-thumbnail cache or implicit Apply");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a13-thumbnail-self-test.log"), report);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root).StartsWith("codex-a13-thumbnails-"), "Unexpected fixture root.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }

  private static WallpaperCard[] Cards(string root, int count) => Enumerable.Range(0, count).Select(index =>
  {
    var item = new WallpaperItem(Path.Combine(root, $"virtual-{index}.png"), index.ToString(), ".png",
      WallpaperKind.Image, 1, DateTime.UnixEpoch);
    return new WallpaperCard(item, LibraryThumbnails.Source(WallpaperThumbnailSource.FromCatalog(item), count));
  }).ToArray();

  private static void BackgroundResidency(string root, List<string> report)
  {
    var cards = Cards(root, 48);
    var selected = cards[^1];
    using var cache = new WallpaperThumbnailCache((_, _) => Solid(512, 288));
    using var gallery = new LibraryThumbnails(cache, cards, cards, () => selected, default,
      () => throw new InvalidOperationException("Unexpected thumbnail failure."));
    gallery.Warm(default); Pump(gallery.Ready);
    var before = cache.Statistics;
    Require(before.Decodes == cards.Length && before.Bytes == 48L * 512 * 288 * 4,
      "The gallery did not fully populate its foreground cache.");
    var nearest = cards.Take(8).ToArray();
    var images = nearest.Select(card => card.Thumbnail).ToArray();
    var cover = selected.Thumbnail;
    gallery.Prioritize(nearest);
    gallery.SetGridVisible(false);
    gallery.SetGridVisible(true); Pump(gallery.Ready);
    Require(cache.Statistics.Decodes == before.Decodes && cards.All(card => card.Thumbnail is not null),
      "Briefly covering the grid discarded warm images.");
    gallery.SetVisible(false);
    var trimmed = cache.Statistics;
    Require(trimmed.Bytes > 0 && trimmed.Bytes <= 12L * 1024 * 1024 && ReferenceEquals(selected.Thumbnail, cover) &&
      cards.Count(card => card.Thumbnail is not null) == 1, "Hidden image bindings or cold cache entries survived tray trimming.");
    gallery.Reuse(nearest[0], cards.Length);
    gallery.Warm(default); gallery.Prioritize(cards.TakeLast(5).ToArray()); Pump(gallery.Ready);
    Require(nearest.All(card => card.Thumbnail is null) && cache.Statistics.Decodes == before.Decodes,
      "A hidden rescan rebound thumbnails or restarted prefetch.");
    Require(gallery.SetVisible(true) && nearest.Select(card => card.Thumbnail).SequenceEqual(images) &&
      cache.Statistics.Decodes == before.Decodes, "Restoring the last visible rows forced fresh decodes.");
    gallery.Prioritize(cards.Take(32).ToArray()); Pump(gallery.Ready);
    Require(cache.Statistics.Bytes > 12L * 1024 * 1024 && cards.Take(32).All(card => card.Thumbnail is not null),
      "Restoring the window did not restore its foreground budget.");
    gallery.SetVisible(false);
    var batch = cache.GetAsync(cards[^2].ThumbnailSource, default); Pump(batch);
    Require(batch.Result is { IsFrozen: true } && cache.Statistics.Bytes <= 12L * 1024 * 1024,
      "An independent background decode lost its result or exceeded the hidden cache limit.");
    report.Add($"PASS tray cache accounting {before.Bytes} to {trimmed.Bytes} bytes / selected cover / hot return without decoding / background batch");
  }

  private static void ReplaceViewport(string root, List<string> report)
  {
    var cards = Cards(root, 160);
    using var entered = new CountdownEvent(2);
    using var release = new ManualResetEventSlim();
    var calls = 0;
    using var cache = new WallpaperThumbnailCache((_, token) =>
    {
      if (Interlocked.Increment(ref calls) <= 2) { entered.Signal(); release.Wait(token); }
      return Solid(352, 198);
    });
    using var gallery = new LibraryThumbnails(cache, cards, cards, () => null, default,
      () => throw new InvalidOperationException("Unexpected viewport failure."));
    gallery.Warm(default);
    Require(entered.Wait(TimeSpan.FromSeconds(5)), "The initial viewport did not occupy both decoders.");
    var shared = cache.GetAsync(cards[0].ThumbnailSource, default);
    try
    {
      for (var first = 8; first < cards.Length; first += 8) gallery.Prioritize(cards.Skip(first).Take(8).ToArray());
      Require(cache.Statistics.PeakPending == 2, "Scrolling queued obsolete decodes behind two busy workers.");
      gallery.SetVisible(false);
    }
    finally { release.Set(); }
    Pump(gallery.Ready); Pump(shared);
    Require(cache.Statistics.Decodes == 2 && shared.Result is { IsFrozen: true } && cards.All(card => card.Thumbnail is null),
      "Hiding interrupted a shared decode or rebound the stale viewport.");
    gallery.SetVisible(true); Pump(gallery.Ready);
    Require(cache.Statistics.Decodes == 10 && cards.TakeLast(8).All(card => card.Thumbnail is not null) &&
      cards.SkipLast(8).All(card => card.Thumbnail is null), "Restoring decoded stale rows before the last requested viewport.");
    report.Add("PASS 19 rapid scrolls while blocked / peak two gallery requests / shared work survives hide / only final viewport restored");
  }

  private static async Task CacheContracts(string root, List<string> report)
  {
    var bitmap = Solid(64, 32);
    WallpaperThumbnailSource Source(string name, int revision = 0) => new(Path.Combine(root, name + ".png"), 0, DateTime.MinValue.AddSeconds(revision));
    using var gate = new ManualResetEventSlim(); using var entered = new CountdownEvent(2);
    var order = new ConcurrentQueue<string>(); var active = 0; var maximum = 0;
    using (var cache = new WallpaperThumbnailCache((source, token) =>
    {
      var running = Interlocked.Increment(ref active); InterlockedMax(ref maximum, running);
      var name = Path.GetFileNameWithoutExtension(source.Path); order.Enqueue(name);
      try { if (name.StartsWith("hold")) { entered.Signal(); gate.Wait(token); } return bitmap; }
      finally { Interlocked.Decrement(ref active); }
    }))
    {
      var first = cache.GetAsync(Source("hold-1"), default); var second = cache.GetAsync(Source("hold-2"), default);
      Require(entered.Wait(TimeSpan.FromSeconds(5)), "Two independent decoders did not run concurrently.");
      using var waiter = new CancellationTokenSource();
      var cancelledWaiter = cache.GetAsync(Source("hold-1"), waiter.Token); waiter.Cancel(); await Cancelled(cancelledWaiter);
      var jobs = Enumerable.Range(0, 8).Select(index => cache.GetAsync(Source("queued-" + index), default)).ToArray();
      var priority = cache.GetAsync(Source("queued-7"), default, priority: true);
      gate.Set(); await Task.WhenAll(jobs.Append(first).Append(second).Append(priority)).WaitAsync(TimeSpan.FromSeconds(10));
      Require(maximum == 2 && cache.Statistics.PeakWorkers == 2 && cache.Statistics.Decodes == 10 &&
        order.Skip(2).Take(2).Contains("queued-7"), "Bounded decoding, in-flight deduplication or viewport priority failed.");
      var before = cache.Statistics.Decodes; var warm = await cache.GetAsync(Source("queued-7"), default);
      Require(ReferenceEquals(warm, bitmap) && cache.Statistics.Decodes == before, "A warm thumbnail was decoded again.");
      report.Add("PASS two concurrent workers / shared in-flight decode / viewport priority / cancelled waiter preserves shared work / warm image identity");
    }

    using (var cache = new WallpaperThumbnailCache((_, _) => bitmap, byteLimit: 32768, entryLimit: 3))
    {
      for (var index = 0; index < 8; index++) await cache.GetAsync(Source("lru-" + index), default);
      Require(cache.Statistics.Entries == 3 && cache.Statistics.Bytes == 24576, "LRU exceeded decoded-byte or entry bounds.");
      var count = cache.Statistics.Decodes; await cache.GetAsync(Source("lru-7"), default);
      Require(cache.Statistics.Decodes == count, "The recent image was evicted instead of an older one.");
      await cache.GetAsync(Source("lru-7", 1), default);
      Require(!cache.TryGet(Source("lru-7"), out _) && cache.Statistics.Decodes == count + 1, "A changed source retained its stale cache entry.");
      await cache.GetAsync(Source("lru-7", 1) with { ContentIdentity = new string('a', 64) }, default);
      Require(cache.Statistics.Decodes == count + 2, "A verified scene-content revision was ignored.");
      cache.Dispose(); Require(cache.Statistics.Bytes == 0 && cache.Statistics.Entries == 0, "Disposal retained strong cache entries.");
      await Cancelled(cache.GetAsync(Source("after-dispose"), default));
      report.Add("PASS byte/entry LRU limits / metadata and verified-content invalidation / disposal releases cache");
    }

    using var overflowGate = new ManualResetEventSlim(); using var overflowEntered = new ManualResetEventSlim();
    using (var cache = new WallpaperThumbnailCache((source, token) =>
    { if (Path.GetFileNameWithoutExtension(source.Path) == "overflow-hold") { overflowEntered.Set(); overflowGate.Wait(token); } return bitmap; }, workers: 1, queued: 4))
    {
      var hold = cache.GetAsync(Source("overflow-hold"), default);
      Require(overflowEntered.Wait(TimeSpan.FromSeconds(5)), "Overflow fixture did not hold the active decoder.");
      var pending = Enumerable.Range(0, 30).Select(index => cache.GetAsync(Source("overflow-" + index), default, priority: true)).ToArray();
      Require(cache.Statistics.PeakPending <= 5, "Rapid viewport changes created an unbounded decode queue.");
      overflowGate.Set(); await hold;
      await Task.WhenAll(pending.Select(async task => { try { await task; } catch (OperationCanceledException) { } }));
      Require(cache.Statistics.Decodes == 5, "Superseded queued requests continued decoding.");
      report.Add("PASS fast-scroll backlog bounded; superseded queued work cancelled without cancelling active decoders");
    }
  }

  private static void CompleteImages(string root, List<string> report)
  {
    foreach (var dimensions in new[] { (4096, 2048), (1024, 2048), (1000, 1000), (128, 64) })
    {
      var path = Path.Combine(root, $"edges-{dimensions.Item1}x{dimensions.Item2}.png");
      Picture(path, dimensions.Item1, dimensions.Item2, 30);
      var hash = Hash(path); var result = ShellThumbnail.GetSource(path, 512, 512) ?? throw new IOException("Thumbnail decode failed.");
      Require(result.IsFrozen && result.PixelWidth <= 512 && result.PixelHeight <= 512 &&
        Math.Abs(result.PixelWidth / (double)result.PixelHeight - dimensions.Item1 / (double)dimensions.Item2) < .01,
        "The direct thumbnail conversion lost bounds or original aspect ratio.");
      var pixels = new byte[result.PixelWidth * result.PixelHeight * 4]; result.CopyPixels(pixels, result.PixelWidth * 4, 0);
      var colors = new int[4];
      for (var i = 0; i < pixels.Length; i += 4)
      {
        var b = pixels[i]; var g = pixels[i + 1]; var r = pixels[i + 2];
        if (r > 220 && g > 150 && b < 45) colors[0]++;
        if (r > 200 && b > 150 && g < 40) colors[1]++;
        if (g > 200 && r < 40 && b < 40) colors[2]++;
        if (r > 220 && g > 35 && g < 100 && b < 50) colors[3]++;
      }
      Require(colors.All(count => count > 30), "The direct thumbnail cropped a source edge: " + string.Join('/', colors));
      bool Pixel(int x, int y, Func<int, int, int, bool> matches)
      { var offset = (y * result.PixelWidth + x) * 4; return matches(pixels[offset + 2], pixels[offset + 1], pixels[offset]); }
      Require(Pixel(1, result.PixelHeight / 2, (r, g, b) => r > 220 && g > 150 && b < 45) &&
        Pixel(result.PixelWidth - 2, result.PixelHeight / 2, (r, g, b) => r > 200 && b > 150 && g < 40) &&
        Pixel(result.PixelWidth / 2, 1, (r, g, b) => g > 200 && r < 40 && b < 40) &&
        Pixel(result.PixelWidth / 2, result.PixelHeight - 2, (r, g, b) => r > 220 && g > 35 && g < 100 && b < 50),
        "Thumbnail edge orientation changed.");
      using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
      Require(Hash(exclusive) == hash, "Thumbnail decoding changed or retained a handle to the source.");
    }
    report.Add("PASS direct frozen pixel transfer / landscape, portrait, square and small images / all four source edges / unchanged unlocked originals");
  }

  private static void Library(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var library = Path.Combine(root, "library"); Directory.CreateDirectory(library);
    for (var index = 0; index < 75; index++) Picture(Path.Combine(library, $"{(index % 2 == 0 ? "Even" : "Odd")}-{index:00}.png"), 1024, 576, 40 + index);
    var before = Directory.GetFiles(library).ToDictionary(path => path, Hash);
    var store = new SettingsStore(Path.Combine(root, "settings.json")); store.Save(new() { LibraryPath = library });
    using var service = new DreamSkinService(runtime, (_, _, _) => throw new InvalidOperationException("Unexpected official command."),
      new NoHost(), Path.Combine(root, "native"), () => false);
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false);
    var timer = Stopwatch.StartNew(); Pump(model.InitializeAsync()); Pump(model.ThumbnailsReady); var cold = timer.Elapsed.TotalMilliseconds;
    Require(model.Wallpapers.Count == 75 && model.Wallpapers.All(card => card.Thumbnail is { IsFrozen: true }) && model.ThumbnailStatistics.Decodes == 75,
      "The private library did not preload each source exactly once.");
    var images = model.Wallpapers.ToDictionary(card => card.Item.Path, card => card.Thumbnail);
    var selected = model.Wallpapers[25]; model.SelectedWallpaper = selected; model.ZoomPercent = 133; var draft = model.DraftPresentation;
    timer.Restart(); model.SearchText = "Odd"; Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady);
    model.SearchText = ""; Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady); var warm = timer.Elapsed.TotalMilliseconds;
    Require(model.ThumbnailStatistics.Decodes == 75 && model.Wallpapers.All(card => ReferenceEquals(images[card.Item.Path], card.Thumbnail)) &&
      ReferenceEquals(selected, model.SelectedWallpaper) && ReferenceEquals(draft, model.DraftPresentation), "Filtering decoded unchanged images again or lost the selection/draft.");
    Pump(model.CreateGroupAsync("Private group", model.Wallpapers[0])); Pump(model.ThumbnailsReady);
    model.SelectedGroup = model.Groups.Single(group => group.Id == WallpaperLibraryState.AllGroupId); Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady);
    Require(model.ThumbnailStatistics.Decodes == 75 && model.Wallpapers.All(card => ReferenceEquals(images[card.Item.Path], card.Thumbnail)), "Returning from a group reread existing thumbnails.");

    using var window = new ManagerWindow(model, enableTray: false, previewCacheRoot: Path.Combine(root, "preview"));
    var view = window.RootView; window.Content = null;
    using var presentation = new OffscreenSource(view);
    Layout(view); var list = (Controls.ListBox)window.FindName("WallpaperItems");
    var scroll = Descendants(list).OfType<Controls.ScrollViewer>().First();
    Require(scroll.ScrollableHeight > 1000, "Large-library scroll fixture has no scroll range.");
    for (var cycle = 0; cycle < 3; cycle++)
      foreach (var fraction in new[] { 0d, .25, .75, 1, .5, 0 }) { scroll.ScrollToVerticalOffset(scroll.ScrollableHeight * fraction); Layout(view); window.RefreshThumbnailViewport(); }
    Pump(model.ThumbnailsReady);
    Require(model.ThumbnailStatistics.Decodes == 75 && model.Wallpapers.All(card => ReferenceEquals(images[card.Item.Path], card.Thumbnail)), "Scrolling dropped or decoded a preloaded thumbnail.");
    Require(new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero, "The scrolling fixture created a desktop window.");
    var capture = new Imaging.RenderTargetBitmap(1380, 900, 96, 96, Media.PixelFormats.Pbgra32); capture.Render(view);
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(capture));
    using (var output = File.Create(Path.Combine(Path.GetTempPath(), "codex-a13-library-scroll.png"))) encoder.Save(output);
    Require(before.All(pair => Hash(pair.Key) == pair.Value), "Library warming modified a source file.");
    var stats = model.ThumbnailStatistics;
    report.Add($"PASS real 75-image library: initial {cold:0} ms / filter-return {warm:0} ms / decodes {stats.Decodes}; filters, groups and 18 scroll positions add zero decodes; {stats.Bytes / (1024d * 1024):0.00} MiB retained cache; peak workers {stats.PeakWorkers}");
    ViewportPriority(runtime, root, library, report);
  }
  private static void ViewportPriority(RuntimeProvisioner runtime, string root, string library, List<string> report)
  {
    using var release = new ManualResetEventSlim(); using var started = new CountdownEvent(2);
    var order = new ConcurrentQueue<string>(); var calls = 0;
    using var cache = new WallpaperThumbnailCache((source, token) =>
    {
      order.Enqueue(source.Path);
      if (Interlocked.Increment(ref calls) <= 2) { started.Signal(); release.Wait(token); }
      return ShellThumbnail.GetSource(source.Path, WallpaperThumbnailCache.PixelLimit, WallpaperThumbnailCache.PixelLimit);
    });
    var store = new SettingsStore(Path.Combine(root, "viewport-settings.json")); store.Save(new() { LibraryPath = library });
    using var service = new DreamSkinService(runtime, (_, _, _) => throw new InvalidOperationException("Unexpected official command."),
      new NoHost(), Path.Combine(root, "viewport-native"), () => false);
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false, thumbnailCache: cache);
    using var window = new ManagerWindow(model, enableTray: false, previewCacheRoot: Path.Combine(root, "viewport-preview"));
    var view = window.RootView; window.Content = null; using var presentation = new OffscreenSource(view);
    Layout(view); Pump(model.InitializeAsync());
    Require(started.Wait(TimeSpan.FromSeconds(5)), "Viewport fixture did not hold the initial decoders.");
    Layout(view); var list = (Controls.ListBox)window.FindName("WallpaperItems");
    var scroll = Descendants(list).OfType<Controls.ScrollViewer>().First();
    scroll.ScrollToBottom(); Layout(view); window.RefreshThumbnailViewport();
    var visibleLast = model.Wallpapers.Last().Item.Path;
    release.Set(); Pump(model.ThumbnailsReady);
    Require(order.Skip(2).Take(8).Contains(visibleLast) && order.Count == 75 && model.Wallpapers.All(card => card.Thumbnail is not null),
      "A newly visible last card waited for the entire library instead of receiving viewport priority.");
    Require(new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero, "Viewport priority test created a desktop window.");
    report.Add("PASS real offscreen WPF viewport: scroll from unloaded first page to last page prioritizes last visible card; exactly one decode per source");
    model.SetLibraryThumbnailVisibility(false);
    Require(model.SetLibraryThumbnailVisibility(true) && model.UsesViewportThumbnailBudget,
      "A restored library reverted to eager loading after trimming.");
    foreach (var fraction in new[] { 1d, .5, 0 })
    {
      scroll.ScrollToVerticalOffset(scroll.ScrollableHeight * fraction);
      Layout(view); window.RefreshThumbnailViewport(); Pump(model.ThumbnailsReady);
      // Compare the optimized row search to an independent full linear pass.
      var viewport = new Wpf.Rect(list.RenderSize);
      var visible = model.LibraryPageCards.Where(card =>
        list.ItemContainerGenerator.ContainerFromItem(card) is Wpf.FrameworkElement tile &&
        viewport.IntersectsWith(tile.TransformToAncestor(list).TransformBounds(new Wpf.Rect(tile.RenderSize)))).ToArray();
      Require(visible.Length > 0 && visible.All(card => card.Thumbnail is { IsFrozen: true }) &&
        model.Wallpapers.Any(card => card.Thumbnail is null), "A restored viewport skipped a visible row or retained the entire page.");
      Require(visible.All(card => list.ItemContainerGenerator.ContainerFromItem(card) is Wpf.FrameworkElement item &&
          ResponsiveWallpaperPanel.GetCardReady(item)), "A visible card still has the deferred template.");
    }
    report.Add("PASS restored offscreen WPF viewport matches full row scan at bottom, middle and top");
  }
  private static void InterlockedMax(ref int target, int value) { int old; do { old = target; if (old >= value) return; } while (Interlocked.CompareExchange(ref target, value, old) != old); }
  private static Imaging.BitmapSource Solid(int width, int height)
  { var value = Imaging.BitmapSource.Create(width, height, 96, 96, Media.PixelFormats.Pbgra32, null, new byte[width * height * 4], width * 4); value.Freeze(); return value; }
  private static void Picture(string path, int width, int height, int tint)
  {
    using var bitmap = new Bitmap(width, height); using var paint = Graphics.FromImage(bitmap);
    paint.Clear(Color.FromArgb(tint, 75, 100)); var edge = Math.Max(12, Math.Min(width, height) / 15);
    paint.FillRectangle(Brushes.Gold, 0, 0, edge, height); paint.FillRectangle(Brushes.Magenta, width - edge, 0, edge, height);
    using var orange = new SolidBrush(Color.FromArgb(255, 65, 0));
    paint.FillRectangle(Brushes.Lime, edge, 0, width - edge * 2, edge); paint.FillRectangle(orange, edge, height - edge, width - edge * 2, edge);
    bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
  }
  private static string Hash(string path) { using var file = File.OpenRead(path); return Hash(file); }
  private static string Hash(Stream input) => Convert.ToHexString(SHA256.HashData(input));
  private static async Task Cancelled(Task task) { try { await task; } catch (OperationCanceledException) { return; } throw new InvalidOperationException("Expected cancelled wait."); }
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
  private static void Pump(Task task) { var watch = Stopwatch.StartNew(); while (!task.IsCompleted) { if (watch.Elapsed > TimeSpan.FromSeconds(25)) throw new TimeoutException("Thumbnail fixture timed out."); Drain(); Thread.Sleep(2); } task.GetAwaiter().GetResult(); }
  private static void Drain() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
  private static void Layout(Wpf.FrameworkElement view) { view.Measure(new(1380, 900)); view.Arrange(new(0, 0, 1380, 900)); view.UpdateLayout(); Drain(); view.UpdateLayout(); }
  private static IEnumerable<Wpf.DependencyObject> Descendants(Wpf.DependencyObject root)
  { for (var i = 0; i < Media.VisualTreeHelper.GetChildrenCount(root); i++) { var child = Media.VisualTreeHelper.GetChild(root, i); yield return child; foreach (var nested in Descendants(child)) yield return nested; } }
  private sealed class OffscreenSource : Wpf.PresentationSource, IDisposable
  {
    private readonly Media.VisualTarget _target = new(new Media.HostVisual()); private bool _disposed;
    internal OffscreenSource(Media.Visual root) { AddSource(); RootVisual = root; }
    public override Media.Visual RootVisual { get => _target.RootVisual; set { var old = _target.RootVisual; _target.RootVisual = value; RootChanged(old, value); } }
    public override bool IsDisposed => _disposed;
    protected override Media.CompositionTarget GetCompositionTargetCore() => _target;
    public void Dispose() { if (_disposed) return; RootVisual = null!; RemoveSource(); _target.Dispose(); _disposed = true; }
  }
  private sealed class NoHost : IWallpaperHost
  {
    public bool IsActive => false; public bool IsPaused => false; public int RevealPercent => 25;
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> clients, CancellationToken token, WallpaperPresentation? presentation = null) => throw new InvalidOperationException("Unexpected apply.");
    public void SetReveal(int value) { } public void Pause() { } public void Resume() { } public void Remove() { } public void Dispose() { }
  }
}
