using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal static class ManagerA12ImportSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var directory = Path.Combine(Path.GetTempPath(), "codex-a12-import-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory); var report = new List<string>();
    try
    {
      Pump(QueueOrderingAsync(Path.Combine(directory, "ordering"), report));
      Pump(RestartAndCancellationAsync(Path.Combine(directory, "restart"), report));
      Pump(StrictStateAsync(Path.Combine(directory, "strict"), report));
      WindowLifetime(Path.Combine(directory, "window"), report);
      ConcurrentLibrary(runtime, Path.Combine(directory, "library"), report);
      report.Add("PASS private files, fake processors/host, no shown window/HWND/client work/source deletion");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a12-import-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(directory).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(directory).StartsWith("codex-a12-import-", StringComparison.Ordinal), "Unexpected import fixture cleanup path.");
      SettingsStore.EnsureNoReparsePoints(directory); Directory.Delete(directory, true);
    }
  }

  private static async Task QueueOrderingAsync(string root, List<string> report)
  {
    var items = Sources(root, 3); var release = NewSignal(); var entered = NewSignal();
    var calls = new ConcurrentQueue<string>(); var active = 0; var maximum = 0; var failSecond = true;
    IProgress<string>? lateReporter = null;
    await using var queue = new ManagerImportQueue(Path.Combine(root, "queue", "state.json"), async (request, progress, token) =>
    {
      var count = Interlocked.Increment(ref active); maximum = Math.Max(maximum, count); calls.Enqueue(request.Item.WorkshopId);
      try
      {
        if (request.Item == items[0]) { lateReporter = progress; entered.TrySetResult(); await release.Task.WaitAsync(token); }
        if (request.Item == items[1] && failSecond) throw new InvalidDataException("私有夹具的预期失败");
        progress.Report("已完成私有提交");
      }
      finally { Interlocked.Decrement(ref active); }
    });
    var first = await queue.EnqueueAsync(new[] { items[0], items[1] }, "first-group");
    await entered.Task;
    var second = await queue.EnqueueAsync(new[] { items[0], items[2] }, "second-group");
    Require(first.Enqueued == new WallpaperImportEnqueueResult(2, 0) && second.Enqueued == new WallpaperImportEnqueueResult(1, 1) &&
      queue.Snapshot.IsProcessing && queue.Snapshot.PendingCount == 2, "Appending a busy import queue lost or duplicated a source.");
    release.TrySetResult();
    var result = await first.Completion; var appended = await second.Completion;
    await UntilAsync(() => !queue.Snapshot.IsBusy);
    Require(maximum == 1 && calls.SequenceEqual(items.Select(item => item.WorkshopId)) && result.ImportedCount == 1 &&
      result.Failures.Count == 1 && appended.ImportedCount == 2 && queue.Snapshot.CompletedCount == 2 && queue.Snapshot.FailedCount == 1,
      "Queue processing was parallel, reordered, fail-fast, or lost a successful import.");
    failSecond = false;
    var retry = await queue.EnqueueAsync(new[] { items[1] }, null);
    Require(retry.Enqueued.AddedCount == 1 && (await retry.Completion).ImportedCount == 1, "A failed source could not be explicitly retried.");
    await UntilAsync(() => !queue.Snapshot.IsBusy);
    lateReporter!.Report("过期的阶段通知"); await Task.Delay(15);
    Require(queue.Snapshot.Stage != "过期的阶段通知" && queue.Snapshot.CompletedCount == 3 && queue.Snapshot.FailedCount == 0,
      "A late old progress callback overwrote the terminal queue or retry result.");
    report.Add("PASS append during processing, source deduplication, serial order, independent failure/retry and stale progress isolation");
  }

  private static async Task RestartAndCancellationAsync(string root, List<string> report)
  {
    var items = Sources(root, 3); var state = Path.Combine(root, "queue", "state.json"); var entered = NewSignal(); var cleaned = false;
    await using (var first = new ManagerImportQueue(state, async (_, _, token) =>
    {
      entered.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cleaned = true; }
    }))
    {
      var submission = await first.EnqueueAsync(items.Take(2), null); await entered.Task; await first.StopAsync();
      Require(cleaned && !first.Snapshot.IsBusy && first.Snapshot.PendingCount == 2 && (await submission.Completion).Cancelled,
        "Shutdown did not drain active preparation and retain unfinished requests.");
    }
    var restored = new ConcurrentQueue<string>();
    await using (var next = new ManagerImportQueue(state, (request, _, _) => { restored.Enqueue(request.Item.WorkshopId); return Task.CompletedTask; }))
    {
      await next.InitializeAsync(); await UntilAsync(() => next.Snapshot.CompletedCount == 2 && !next.Snapshot.IsBusy);
      Require(restored.SequenceEqual(items.Take(2).Select(item => item.WorkshopId)), "Restart did not resume exactly the outstanding requests.");
    }
    using (var stored = JsonDocument.Parse(File.ReadAllBytes(state)))
      Require(stored.RootElement.GetProperty("Jobs").GetArrayLength() == 0, "Committed jobs remained queued after successful persistence.");
    entered = NewSignal(); cleaned = false;
    await using (var cancel = new ManagerImportQueue(state, async (_, _, token) =>
    {
      entered.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cleaned = true; }
    }))
    {
      var pending = await cancel.EnqueueAsync(items, null); await entered.Task; await cancel.CancelAsync();
      Require(cleaned && (await pending.Completion).Cancelled && cancel.Snapshot.PendingCount == 0 && !cancel.Snapshot.IsBusy,
        "Explicit cancellation kept a queued/active task or returned before cleanup.");
    }
    await using (var empty = new ManagerImportQueue(state, (_, _, _) => throw new InvalidOperationException("Cancelled work restarted.")))
    { await empty.InitializeAsync(); Require(!empty.Snapshot.IsBusy, "Explicitly cancelled work survived restart."); }
    Require(items.All(item => File.ReadAllBytes(item.MediaPath).SequenceEqual(new byte[] { 1, 2, 3, 4 })), "Queue lifecycle changed source media.");
    report.Add("PASS persistent restart, active-render cleanup before shutdown, explicit cancel removes pending work and preserves source files");
  }

  private static async Task StrictStateAsync(string root, List<string> report)
  {
    var items = Sources(root, 1);
    foreach (var (name, text) in new[] { ("duplicate", "{\"Version\":1,\"Version\":1,\"Jobs\":[]}"),
      ("unknown", "{\"Version\":1,\"Jobs\":[],\"Other\":true}"), ("version", "{\"Version\":99,\"Jobs\":[]}") })
    {
      var path = Path.Combine(root, name, "state.json"); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text);
      await using var queue = new ManagerImportQueue(path, (_, _, _) => throw new InvalidOperationException("Malformed state executed."));
      var rejected = false;
      try { await queue.InitializeAsync(); } catch (Exception error) when (error is InvalidDataException or JsonException) { rejected = true; }
      Require(rejected && File.ReadAllText(path) == text, "Malformed persistent state was accepted or overwritten: " + name);
    }
    await using (var queue = new ManagerImportQueue(Path.Combine(root, "safe", "state.json"), (_, _, _) => Task.CompletedTask))
    {
      var rejected = false;
      try { await queue.EnqueueAsync(new[] { items[0] with { RelativePath = "../escape.mp4" } }, null); }
      catch (InvalidDataException) { rejected = true; }
      Require(rejected && !File.Exists(Path.Combine(root, "safe", "state.json")), "A path-escape request was persisted.");
    }
    report.Add("PASS strict version/unknown/duplicate manifest rejection, original bytes retained and path-escape enqueue refused");
  }

  private static void WindowLifetime(string root, List<string> report)
  {
    var sources = Sources(root, 3); var release = NewSignal(); var entered = NewSignal(); var cancelled = false; var committed = 0;
    var queue = new ManagerImportQueue(Path.Combine(root, "queue", "state.json"), async (_, _, token) =>
    {
      entered.TrySetResult();
      try { await release.Task.WaitAsync(token); Interlocked.Increment(ref committed); }
      catch (OperationCanceledException) { cancelled = true; throw; }
    });
    var bridge = new QueueBridge(queue); var bitmap = Image();
    var window = new WallpaperImportWindow(null, new(false), _ => Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(sources), bridge,
      loadPreview: (_, _) => Task.FromResult<Imaging.BitmapSource?>(bitmap));
    try
    {
      Pump(window.InitializeAsync()); Pump(window.PreviewsReady); window.Cards[0].IsSelected = true;
      Pump(window.BeginImportAsync(false)); Pump(entered.Task);
      window.Cards[1].IsSelected = true; Pump(window.BeginImportAsync(false)); Drain();
      Require(window.Owner is null && window.ShowInTaskbar && window.Title == "导入 Wallpaper Engine" &&
        !Descendants<Controls.Image>(window.RootView).Any(image => image.Name == "BrandLogo") &&
        Descendants<Controls.Button>(window.RootView).Single(button => button.Name == "MinimizeButton").Visibility == Wpf.Visibility.Visible,
        "The import picker retained owner-modal framing, branding, or lacked minimize.");
      Require(Named<Controls.TextBox>(window, "ImportSearch").IsEnabled && Named<Controls.Button>(window, "ImportSelectedButton").IsEnabled &&
        Named<Controls.Button>(window, "ImportAllButton").IsEnabled && queue.Snapshot.PendingCount == 1,
        "Busy imports locked selection/search or duplicated an appended source.");
      window.ConstrainToWorkArea(800, 480); window.Width = 620;
      var view = window.RootView; window.Content = null; Layout(view, new(620, 456));
      var select = Bounds(Named<Controls.Button>(window, "SelectImportPage"), view);
      var clear = Bounds(Named<Controls.Button>(window, "ClearImportSelection"), view);
      var all = Bounds(Named<Controls.Button>(window, "ImportAllButton"), view);
      Require(select.Left < clear.Left && clear.Left < all.Left && Math.Abs(select.Top - all.Top) < 1 && all.Bottom <= 456,
        "Page selection controls are not together at the footer to the left of import-all.");
      var viewport = Descendants<Controls.ScrollContentPresenter>(Named<Controls.ScrollViewer>(window, "ImportListScroll")).First();
      var firstCard = (Wpf.DependencyObject)Named<Controls.ItemsControl>(window, "ImportCards").Items[0];
      var image = Descendants<Controls.Image>(firstCard).Single(candidate => candidate.Source is not null);
      var imageBounds = Bounds(image, viewport);
      Require(imageBounds.Top >= 0 && imageBounds.Bottom <= viewport.ActualHeight + 1 && imageBounds.Height >= 50,
        $"Busy queue status clipped or over-shrank the first compact preview: {imageBounds}, viewport {viewport.ActualHeight}.");
      SaveBitmap(view, new(620, 456), "codex-a12-import-busy-620x456.png");
      Pump(window.StopAsync());
      Require(!cancelled && queue.Snapshot.IsBusy && committed == 0, "Closing the import picker cancelled or prematurely completed application work.");
      release.TrySetResult(); PumpUntil(() => queue.Snapshot.CompletedCount == 2 && !queue.Snapshot.IsBusy);
      Require(committed == 2 && !cancelled && new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero,
        "Closing the picker lost queued work or the offscreen fixture created a HWND.");
      report.Add("PASS modeless/no owner/minimize/plain title, append with active controls, footer order, close drains previews but retains queue");
    }
    finally { release.TrySetResult(); Pump(window.StopAsync()); Pump(queue.DisposeAsync().AsTask()); }
  }

  private static void ConcurrentLibrary(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var sources = Sources(root, 1); var library = Path.Combine(root, "local"); Directory.CreateDirectory(library);
    var local = Path.Combine(library, "keep current.png"); SaveImage(local);
    var settings = new AppSettings { LibraryPath = library }; var group = WallpaperLibraryState.CreateGroup(settings, "Keep");
    var localItem = new WallpaperItem(local, "keep current", ".png", WallpaperKind.Image, new FileInfo(local).Length, File.GetLastWriteTimeUtc(local));
    WallpaperLibraryState.AddToGroup(settings, group.Id, localItem);
    var store = new SettingsStore(Path.Combine(root, "settings.json")); store.Save(settings);
    var host = new FakeHost();
    var service = new DreamSkinService(runtime, (_, _, _) => throw new InvalidOperationException("Fixture requested a client command."),
      host, Path.Combine(root, "cache"), clientRunningProbe: () => true);
    var callbacks = new DeferredContext(); var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(callbacks);
    var model = new ManagerViewModel(service, store, enableStartupIntegration: false);
    SynchronizationContext.SetSynchronizationContext(previous);
    try
    {
      Pump(model.InitializeAsync()); Pump(model.ThumbnailsReady);
      model.SelectedWallpaper = model.Wallpapers.Single(); var selected = model.SelectedWallpaper;
      model.SelectedGroup = model.Groups.Single(value => value.Id == group.Id); Pump(model.ReloadLibraryAsync());
      Pump(model.EnqueueWallpaperEngineAsync(sources)); Require(model.IsImportQueueBusy, "A pending UI commit was not considered busy.");
      model.RevealPercent = 47; model.FitMode = WallpaperFitMode.Tile; model.CloseToTray = false;
      Pump(model.RenameGroupAsync(model.SelectedGroup!, "Still selected")); model.SearchText = "keep";
      var selectedGroup = model.SelectedGroup;
      PumpUntil(() => { callbacks.Drain(); return model.ImportQueueStatus.CompletedCount == 1 && !model.IsImportQueueBusy; });
      Pump(model.ReloadLibraryAsync());
      Require(model.SearchText == "keep" && ReferenceEquals(model.SelectedWallpaper, selected) &&
        ReferenceEquals(model.SelectedGroup, selectedGroup) && model.RevealPercent == 47 && model.FitMode == WallpaperFitMode.Tile &&
        !model.CloseToTray && store.Load().WallpaperEngineImports.Count == 1,
        "A background commit replaced a newer library setting, group, selection, search, or draft.");
      Pump(model.EnqueueWallpaperEngineAsync(sources));
      var source = sources[0]; var reference = new WallpaperEngineReference { WorkshopRoot = source.WorkshopRoot,
        WorkshopId = source.WorkshopId, RelativePath = source.RelativePath, Name = source.Name };
      var imported = new WallpaperCard(new WallpaperItem(source.MediaPath, source.Name, ".MP4", WallpaperKind.Video,
        source.Length, File.GetLastWriteTime(source.MediaPath), WallpaperSource.WallpaperEngine, reference)) { Thumbnail = Image() };
      Pump(model.RemoveLibraryItemAsync(imported)); callbacks.Drain();
      Require(store.Load().WallpaperEngineImports.Count == 0 && !model.IsImportQueueBusy &&
        ReferenceEquals(model.SelectedWallpaper, selected) && host.Applies == 0,
        "Removing a pending source was undone by a late import callback or touched an unrelated preview.");
      report.Add("PASS real VM deferred commit merges newest library settings, preserves search/group/draft and removal cancels late resurrection");
    }
    finally { Pump(model.StopImportQueueAsync()); callbacks.Drain(); model.Dispose(); }
  }

  private static WallpaperEngineItem[] Sources(string root, int count)
  {
    var workshop = Path.Combine(root, "workshop"); Directory.CreateDirectory(workshop);
    return Enumerable.Range(1, count).Select(index =>
    {
      var id = (10000 + index).ToString(); var project = Path.Combine(workshop, id); Directory.CreateDirectory(project);
      var media = Path.Combine(project, "clip.mp4"); File.WriteAllBytes(media, new byte[] { 1, 2, 3, 4 });
      File.WriteAllText(Path.Combine(project, "project.json"), "{\"type\":\"video\",\"file\":\"clip.mp4\"}");
      return new WallpaperEngineItem(id, "Private video " + index, workshop, project, "clip.mp4", media, WallpaperKind.Video, 4);
    }).ToArray();
  }
  private static Imaging.BitmapSource Image()
  { var bitmap = Imaging.BitmapSource.Create(2, 2, 96, 96, Media.PixelFormats.Bgra32, null, Enumerable.Repeat(new byte[] { 50, 170, 210, 255 }, 4).SelectMany(value => value).ToArray(), 8); bitmap.Freeze(); return bitmap; }
  private static void SaveImage(string path)
  { var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(Image())); using var file = File.Create(path); encoder.Save(file); }
  private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
  private static async Task UntilAsync(Func<bool> condition)
  { var clock = Stopwatch.StartNew(); while (!condition()) { if (clock.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Import queue fixture timed out."); await Task.Delay(5); } }
  private static void Pump(Task task) { PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
  private static T Pump<T>(Task<T> task) { Pump((Task)task); return task.GetAwaiter().GetResult(); }
  private static void PumpUntil(Func<bool> condition)
  { var clock = Stopwatch.StartNew(); while (!condition()) { if (clock.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("A12 import fixture timed out."); Drain(); Thread.Sleep(2); } }
  private static void Drain()
  { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
  private static void Layout(Wpf.FrameworkElement view, Wpf.Size size) { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); view.UpdateLayout(); }
  private static Wpf.Rect Bounds(Wpf.FrameworkElement child, Wpf.FrameworkElement root) => child.TransformToAncestor(root).TransformBounds(new Wpf.Rect(child.RenderSize));
  private static T Named<T>(WallpaperImportWindow window, string name) where T : Wpf.FrameworkElement => (T)window.FindName(name);
  private static IEnumerable<T> Descendants<T>(Wpf.DependencyObject root) where T : Wpf.DependencyObject
  { if (root is T match) yield return match; for (var i = 0; i < Media.VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Descendants<T>(Media.VisualTreeHelper.GetChild(root, i))) yield return child; }
  private static void SaveBitmap(Wpf.FrameworkElement root, Wpf.Size size, string filename)
  { var bitmap = new Imaging.RenderTargetBitmap((int)(size.Width * 1.5), (int)(size.Height * 1.5), 144, 144, Media.PixelFormats.Pbgra32); bitmap.Render(root); var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap)); using var file = File.Create(Path.Combine(Path.GetTempPath(), filename)); encoder.Save(file); }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
  private sealed class DeferredContext : SynchronizationContext
  {
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _pending = new();
    public override void Post(SendOrPostCallback callback, object? state) => _pending.Enqueue((callback, state));
    public void Drain() { while (_pending.TryDequeue(out var item)) item.Callback(item.State); }
  }
  private sealed class QueueBridge : IWallpaperImportQueue
  {
    private readonly ManagerImportQueue _queue;
    public QueueBridge(ManagerImportQueue queue) { _queue = queue; queue.StatusChanged += (_, snapshot) => ImportQueueChanged?.Invoke(this, snapshot); }
    public WallpaperImportQueueSnapshot ImportQueueStatus => _queue.Snapshot;
    public event EventHandler<WallpaperImportQueueSnapshot>? ImportQueueChanged;
    public async Task<WallpaperImportEnqueueResult> EnqueueWallpaperEngineAsync(IReadOnlyList<WallpaperEngineItem> items, CancellationToken cancellationToken = default) =>
      (await _queue.EnqueueAsync(items, null, cancellationToken)).Enqueued;
    public Task CancelWallpaperImportsAsync() => _queue.CancelAsync();
  }
  private sealed class FakeHost : IWallpaperHost
  {
    public bool IsActive => false; public bool IsPaused => false; public int RevealPercent => 25; public int Applies { get; private set; }
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> executables, CancellationToken token, WallpaperPresentation? presentation = null)
    { Applies++; throw new InvalidOperationException("Import fixture attempted native apply."); }
    public void SetReveal(int value) { } public void Pause() { } public void Resume() { } public void Remove() { } public void Dispose() { }
  }
}

// Shared only by offscreen UI regressions; queue correctness uses the real
// durable ManagerImportQueue above, not this display-state fixture.
internal sealed class ImportQueueUiFixture : IWallpaperImportQueue, INotifyPropertyChanged
{
  private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
  public WallpaperImportQueueSnapshot ImportQueueStatus { get; private set; } = WallpaperImportQueueSnapshot.Empty;
  public bool CanEnqueueImports { get; private set; } = true;
  public List<IReadOnlyList<WallpaperEngineItem>> Submissions { get; } = new();
  public int CancelCalls { get; private set; }
  public event EventHandler<WallpaperImportQueueSnapshot>? ImportQueueChanged;
  public event PropertyChangedEventHandler? PropertyChanged;
  public Task<WallpaperImportEnqueueResult> EnqueueWallpaperEngineAsync(IReadOnlyList<WallpaperEngineItem> items, CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested(); var snapshot = items.ToArray(); Submissions.Add(snapshot);
    var added = snapshot.Count(item => _pending.Add(ManagerImportQueue.KeyFor(item)));
    if (_pending.Count > 0) Publish(ImportQueueStatus with { IsProcessing = true, PendingCount = _pending.Count - 1,
      CurrentName = snapshot.FirstOrDefault()?.Name ?? "", Stage = "正在处理私有队列" });
    return Task.FromResult(new WallpaperImportEnqueueResult(added, snapshot.Length - added));
  }
  public Task CancelWallpaperImportsAsync()
  {
    CancelCalls++; var count = _pending.Count; _pending.Clear();
    Publish(ImportQueueStatus with { PendingCount = 0, IsProcessing = false, CancelledCount = ImportQueueStatus.CancelledCount + count, CurrentName = "", Stage = "" });
    return Task.CompletedTask;
  }
  public void Publish(WallpaperImportQueueSnapshot snapshot)
  { ImportQueueStatus = snapshot; if (!snapshot.IsBusy) _pending.Clear(); ImportQueueChanged?.Invoke(this, snapshot); }
  public void SetReserved(bool reserved)
  { CanEnqueueImports = !reserved; PropertyChanged?.Invoke(this, new(nameof(CanEnqueueImports))); }
}
