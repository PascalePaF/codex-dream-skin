using System.Collections.Specialized;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Drawing = System.Drawing;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// Real catalog, collection bindings, thumbnails and detached WPF containers.
// No desktop HWND, official client, source deletion or user settings are used.
internal static class ManagerA9LibrarySelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "STA is required.");
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var root = Path.Combine(Path.GetTempPath(), "codex-a9-library-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var report = new List<string>();
    try
    {
      using var fixture = new Fixture(runtime, root);
      RemovalPreservesView(fixture, report);
      RefreshOnlyChangedMedia(fixture, report);
      StaleScansCannotReinsert(fixture, report);
      CancelWallpaperEngineQuery(fixture, report);
      LargeLibrary(runtime, Path.Combine(root, "large"), report);
      Require(fixture.Host.ApplyCount == 0 && !fixture.Window.IsVisible &&
        new System.Windows.Interop.WindowInteropHelper(fixture.Window).Handle == IntPtr.Zero,
        "The library fixture applied wallpaper or created a desktop window.");
      report.Add("PASS no desktop HWND, real client commands, source deletion or implicit Apply");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a9-library-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(root).StartsWith("codex-a9-library-fixture-", StringComparison.Ordinal) &&
        (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0, "Unexpected fixture cleanup path.");
      Directory.Delete(root, recursive: true);
    }
  }

  private static void LargeLibrary(RuntimeProvisioner runtime, string root, List<string> report)
  {
    using var fixture = new Fixture(runtime, root, large: true);
    var model = fixture.Model;
    var list = Named<Controls.ListBox>(fixture.View, "WallpaperItems");
    var scroll = Descendants(list).OfType<Controls.ScrollViewer>().First();
    const int size = ManagerViewModel.LibraryPageSize;
    void Click(string name)
    {
      var button = Named<Controls.Button>(fixture.View, name);
      Require(button.IsEnabled && button.Visibility == Wpf.Visibility.Visible && button.ActualWidth > 0, name + " is unavailable.");
      button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
      Layout(fixture.View);
    }
    void CheckPlaylist()
    {
      model.SetPlaylistPanelOpen(true);
      Pump(model.PlaylistListingReady);
      Require(model.PlaylistEntries.Count == model.Wallpapers.Count &&
        model.PlaylistEntries.Select(row => row.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
          .SetEquals(model.Wallpapers.Select(card => card.Key)), "The library and playlist see different paths.");
      model.SetPlaylistPanelOpen(false);
    }
    Require(model.Wallpapers.Count == 1005 && model.LibraryPageCount == 7 && list.Items.Count == size &&
      model.ThumbnailStatistics.Decodes <= 96 && model.Wallpapers.Skip(size).All(card => card.Thumbnail is null),
      "The large result was truncated, realized beyond one page or decoded cards outside the viewport.");
    var ready = Enumerable.Range(0, size).Count(i =>
      list.ItemContainerGenerator.ContainerFromIndex(i) is Wpf.FrameworkElement item &&
      ResponsiveWallpaperPanel.GetCardReady(item));
    Require(ready > 0 && ready < size, "The first page eagerly built every tile or failed to materialize the first row.");
    if (Environment.GetEnvironmentVariable("CDS_GROUP_BENCHMARK") == "1")
    {
      var path = Path.Combine(Path.GetTempPath(), "cds-library-cards.txt");
      SettingsStore.EnsureNoReparsePoints(path);
      File.WriteAllText(path, $"WPF initial page: {ready} of {size} full templates, {size - ready} deferred.");
    }
    CheckPlaylist();
    var oldest = model.Wallpapers[^1];
    Require(oldest.Name == "same" && model.IsFavorite(oldest), "The oldest physical favorite was truncated.");
    var selected = model.Wallpapers[3]; model.SelectedWallpaper = selected; model.RevealPercent = 42;
    model.IsBatchMode = true; Layout(fixture.View);
    scroll.ScrollToVerticalOffset(440); Layout(fixture.View);
    var offset = scroll.VerticalOffset;
    Require(offset > 300, "No scrolled page to test.");
    model.MarkWallpaper(model.Wallpapers[size - 2], true);
    Click("NextLibraryPageButton");
    Require(model.CurrentLibraryPage == 2 && scroll.VerticalOffset < 1 && ReferenceEquals(list.Items[0], model.Wallpapers[size]),
      "Next page did not show its first result.");
    model.MarkWallpaper(model.LibraryPageCards[1], true, extend: true);
    Require(model.BatchSelection().SequenceEqual(model.Wallpapers.Skip(size - 2).Take(4)), "Shift lost its cross-page anchor.");
    Click("BatchSelectPageButton");
    Require(model.BatchSelectionCount == size + 2 && model.BatchSelectionLabel.Contains($"本页 {size} 项"),
      "Select-page discarded marks from another page or gave an incorrect total.");
    Click("PreviousLibraryPageButton");
    Require(Math.Abs(scroll.VerticalOffset - offset) < 1 && ReferenceEquals(model.SelectedWallpaper, selected) &&
      model.RevealPercent == 42 && ReferenceEquals(list.SelectedItem, selected), "Page navigation lost the scroll offset or draft.");
    Click("BatchSelectAllButton");
    Require(model.BatchSelectionCount == 1005 && model.BatchSelection().Length == 1005, "Select-all only selected the current page.");
    model.ClearBatchSelection();
    var pageEditor = Named<InlineEditText>(fixture.View, "LibraryPageEditor");
    pageEditor.BeginEdit(); pageEditor.Editor.Text = "8"; pageEditor.CommitEdit(); Layout(fixture.View);
    Require(model.CurrentLibraryPage == 1 && !pageEditor.IsEditing, "Invalid page changed the list or trapped the editor.");
    pageEditor.BeginEdit(); pageEditor.Editor.Text = "7"; pageEditor.CommitEdit(); Layout(fixture.View);
    Require(model.CurrentLibraryPage == 7, "Direct page navigation did not reach the requested page.");
    Require(model.LibraryPageCards.Count == 45 && model.LibraryPageCards[^1] == oldest && !model.CanGoForwardPage,
      "The final incomplete page lost its last entry.");
    var survivor = model.LibraryPageCards[6];
    var container = list.ItemContainerGenerator.ContainerFromItem(survivor);
    scroll.ScrollToVerticalOffset(240); Layout(fixture.View);
    model.MarkWallpaper(model.LibraryPageCards[0], true);
    Pump(model.RemoveLibraryItemAsync(model.LibraryPageCards[0])); Layout(fixture.View);
    Require(model.CurrentLibraryPage == 7 && model.LibraryPageCards.Count == 44 && container is not null &&
      ReferenceEquals(container, list.ItemContainerGenerator.ContainerFromItem(survivor)) && Math.Abs(scroll.VerticalOffset - 240) < 1,
      "Removal changed the page, survivor container or scroll offset.");
    report.Add("PASS 1005 physical files / bounded page and thumbnails / identical playlist / per-page scroll, drafts and cross-page Shift, page and result selection");

    model.MarkWallpaper(survivor, true, extend: true);
    Require(model.BatchSelection().SequenceEqual([survivor]), "A removed Shift anchor swallowed a click inside the same group.");
    model.SelectedGroup = model.Groups.Single(group => group.Id == WallpaperLibraryState.FavoritesGroupId);
    model.SelectVisibleForBatch();
    Require(!model.CanSelectLibraryItems && model.BatchSelectionCount == 0, "A pending group switch accepted stale selections.");
    Pump(model.ReloadLibraryAsync()); Layout(fixture.View);
    Require(model.CurrentLibraryPage == 1 && !model.HasLibraryPages && model.Wallpapers.Single().Key == oldest.Key &&
      scroll.VerticalOffset < 1, "A filtered favorite after item 1000 disappeared.");
    CheckPlaylist();
    model.MarkWallpaper(model.Wallpapers.Single(), true, extend: true);
    Require(model.BatchSelectionCount == 1, "A stale Shift anchor swallowed the first click.");
    model.SelectedGroup = model.Groups.Single(group => group.Name == "Source");
    Pump(model.ReloadLibraryAsync()); Layout(fixture.View);
    Require(model.BatchSelectionCount == 0 && model.Wallpapers.Count == 2 && model.Wallpapers.All(card => card.Name == "same") &&
      model.HasBatchMoveTargets, "A shared member stayed checked after switching groups or a namesake was dropped.");
    var moving = model.Wallpapers.Single(card => card.Key == oldest.Key);
    var remaining = model.Wallpapers.Single(card => card != moving);
    model.MarkWallpaper(moving, true, extend: true);
    Pump(model.MoveBatchToGroupAsync(model.Groups.Single(group => group.Name == "Target")));
    var saved = fixture.Store.Load();
    Require(model.Wallpapers.Single().Key == remaining.Key && saved.LibraryGroups.Single(group => group.Name == "Target").WallpaperKeys.Single() == moving.Key &&
      saved.LibraryGroups.Single(group => group.Name == "Other").WallpaperKeys.Single() == moving.Key &&
      saved.FavoriteWallpaperKeys.Single() == moving.Key && File.Exists(moving.Key) && File.Exists(remaining.Key),
      "Moving one namesake touched another, its other memberships, favorite or media.");
    model.MarkWallpaper(model.Wallpapers.Single(), true); model.SearchText = "same"; Pump(model.ReloadLibraryAsync());
    Require(model.BatchSelectionCount == 0 && model.Wallpapers.Count == 1, "A new query retained marks.");
    var target = model.Groups.Single(group => group.Name == "Target");
    var menu = fixture.Window.BuildWallpaperContextMenu(model.Wallpapers.Single());
    var move = menu.Items.OfType<Controls.MenuItem>().Single(item => Equals(item.Header, "移动到分组"));
    Require(move.Items.OfType<Controls.MenuItem>().Any(item => Equals(item.Header, target.Name)), "Missing single-item move command.");
    Pump(model.MoveToGroupAsync(model.Wallpapers.Single(), target));
    Require(model.Wallpapers.Count == 0 && fixture.Store.Load().LibraryGroups.Single(group => group.Id == target.Id)
      .WallpaperKeys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals([moving.Key, remaining.Key]) &&
      fixture.Host.ApplyCount == 0 && new System.Windows.Interop.WindowInteropHelper(fixture.Window).Handle == IntPtr.Zero,
      "Single-item move merged two namesakes, applied wallpaper or created a desktop window.");
    report.Add("PASS oldest favorite / pending query guard / expired Shift anchor / group and search reset / independent namesake move with favorites and other groups intact");
  }

  private static void RemovalPreservesView(Fixture fixture, List<string> report)
  {
    var model = fixture.Model;
    var selected = model.Wallpapers[30];
    model.SelectedWallpaper = selected; model.RevealPercent = 53; model.FitMode = WallpaperFitMode.Tile;
    model.ZoomPercent = 137; model.OffsetXPercent = -23;
    Pump(fixture.Window.PreviewReady);
    Layout(fixture.View);
    var list = Named<Controls.ListBox>(fixture.View, "WallpaperItems");
    var scroll = Descendants(list).OfType<Controls.ScrollViewer>().First();
    Require(scroll.ScrollableHeight > 700, "The fixture cannot exercise a scrolled wallpaper library.");
    scroll.ScrollToVerticalOffset(350); Layout(fixture.View);
    var offset = scroll.VerticalOffset;
    var container = list.ItemContainerGenerator.ContainerFromItem(selected);
    Require(container is not null && offset > 100, "The selected container or nonzero scroll position is missing.");
    var cards = Snapshot(model);
    var preview = fixture.Window.PreviewReady;
    var presentation = model.DraftPresentation;
    var changedProperties = new List<string?>();
    model.PropertyChanged += OnChanged;
    var events = new List<NotifyCollectionChangedEventArgs>();
    model.Wallpapers.CollectionChanged += OnCollectionChanged;
    try
    {
      Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady); Layout(fixture.View);
      Require(events.Count == 0, "A no-op reload raised a collection event.");
      AssertRetained(model, cards);
      var removed = model.Wallpapers[0];
      var source = File.ReadAllBytes(removed.Item.Path);
      Pump(model.RemoveLibraryItemAsync(removed)); Pump(model.ThumbnailsReady); Layout(fixture.View);
      AssertSingleRemove(events, removed);
      cards.Remove(removed.Item.Path); AssertRetained(model, cards);
      Require(ReferenceEquals(selected, model.SelectedWallpaper) && ReferenceEquals(presentation, model.DraftPresentation) &&
        ReferenceEquals(preview, fixture.Window.PreviewReady) &&
        !changedProperties.Contains(nameof(ManagerViewModel.SelectedWallpaper)) &&
        !changedProperties.Contains(nameof(ManagerViewModel.DraftPresentation)) &&
        !changedProperties.Contains(nameof(ManagerViewModel.SelectedGroup)),
        "Removing an unrelated wallpaper reset the selection, draft or preview.");
      Require(ReferenceEquals(container, list.ItemContainerGenerator.ContainerFromItem(selected)) &&
        Math.Abs(scroll.VerticalOffset - offset) < .5,
        $"An unrelated removal recreated its container or moved scrolling ({offset} -> {scroll.VerticalOffset}).");
      Require(File.ReadAllBytes(removed.Item.Path).SequenceEqual(source) &&
        fixture.Store.Load().ExcludedWallpaperKeys.Contains(removed.Item.Path, StringComparer.OrdinalIgnoreCase),
        "Library removal deleted source data or failed to persist the exclusion.");
      report.Add("PASS no-op refresh emits no collection events; unrelated removal emits one Remove and preserves card/item/thumbnail/container identity, selection, draft, preview and scrolling");

      events.Clear(); changedProperties.Clear();
      fixture.Window.SetExpandedPreview(true);
      var another = model.Wallpapers.First(card => !ReferenceEquals(card, selected));
      Pump(model.RemoveLibraryItemAsync(another)); Pump(model.ThumbnailsReady);
      AssertSingleRemove(events, another);
      Require(fixture.Window.IsExpandedPreview && ReferenceEquals(preview, fixture.Window.PreviewReady),
        "Removing an unrelated card closed or reloaded the expanded preview.");
      fixture.Window.SetExpandedPreview(false); Layout(fixture.View);

      events.Clear(); changedProperties.Clear(); cards = Snapshot(model);
      Pump(model.RemoveLibraryItemAsync(selected)); Pump(model.ThumbnailsReady); Pump(fixture.Window.PreviewReady);
      AssertSingleRemove(events, selected);
      cards.Remove(selected.Item.Path); AssertRetained(model, cards);
      Require(model.SelectedWallpaper is null && !model.CanApply && ReferenceEquals(presentation, model.DraftPresentation) &&
        changedProperties.Count(name => name == nameof(ManagerViewModel.SelectedWallpaper)) == 1,
        "Removing the selected wallpaper did not clear exactly its selection while preserving presentation settings.");
      report.Add("PASS unrelated removal preserves expanded preview; selected removal clears only selection and retains reveal/fit/advanced draft settings");
    }
    finally
    {
      model.PropertyChanged -= OnChanged;
      model.Wallpapers.CollectionChanged -= OnCollectionChanged;
    }
    void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => changedProperties.Add(args.PropertyName);
    void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => events.Add(args);
  }

  private static void RefreshOnlyChangedMedia(Fixture fixture, List<string> report)
  {
    var model = fixture.Model;
    var changed = model.Wallpapers[12];
    var originalThumbnail = changed.Thumbnail;
    var cards = Snapshot(model);
    var events = new List<NotifyCollectionChangedEventArgs>();
    model.Wallpapers.CollectionChanged += OnChanged;
    try
    {
      CreatePicture(changed.Item.Path, Drawing.Color.Lime, 125, 77);
      File.SetLastWriteTimeUtc(changed.Item.Path, DateTime.UtcNow.AddMinutes(2));
      Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady);
      Require(ReferenceEquals(model.Wallpapers[0], changed) && changed.Thumbnail is { IsFrozen: true } &&
        !ReferenceEquals(changed.Thumbnail, originalThumbnail), "Changed source content did not update and reorder its existing card.");
      Require(events.Count == 1 && events[0].Action == NotifyCollectionChangedAction.Move,
        "Changing one image rebuilt or replaced unrelated cards.");
      cards.Remove(changed.Item.Path); AssertRetained(model, cards);
      events.Clear(); cards = Snapshot(model);
      var added = Path.Combine(fixture.Library, "Beta-new.png");
      CreatePicture(added, Drawing.Color.Gold); File.SetLastWriteTimeUtc(added, DateTime.UtcNow.AddMinutes(3));
      Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady);
      Require(events.Count == 1 && events[0].Action == NotifyCollectionChangedAction.Add &&
        ((WallpaperCard)events[0].NewItems![0]!).Item.Path == added, "A new image caused more than its single Add.");
      AssertRetained(model, cards);
      report.Add("PASS source edits update only the affected thumbnail and Move its original card; adding a file emits only Add and preserves unchanged images");
    }
    finally { model.Wallpapers.CollectionChanged -= OnChanged; }
    void OnChanged(object? sender, NotifyCollectionChangedEventArgs args) => events.Add(args);
  }

  private static void StaleScansCannotReinsert(Fixture fixture, List<string> report)
  {
    var model = fixture.Model;
    var cards = Snapshot(model);
    var first = model.Wallpapers[4]; var second = model.Wallpapers[7]; var selected = model.Wallpapers[20];
    model.SelectedWallpaper = selected;
    Pump(fixture.Window.PreviewReady);
    var events = new List<NotifyCollectionChangedEventArgs>();
    model.Wallpapers.CollectionChanged += OnChanged;
    try
    {
      var oldGate = fixture.Catalog.HoldNext();
      var oldScan = model.ReloadLibraryAsync(); Pump(oldGate.Entered.Task);
      var firstGate = fixture.Catalog.HoldNext();
      var firstRemoval = model.RemoveLibraryItemAsync(first); Pump(firstGate.Entered.Task);
      var secondGate = fixture.Catalog.HoldNext();
      var secondRemoval = model.RemoveLibraryItemAsync(second); Pump(secondGate.Entered.Task);
      model.RevealPercent = 42; model.ZoomPercent = 164;
      var draft = model.DraftPresentation; var preview = fixture.Window.PreviewReady;
      Require(oldGate.Token.IsCancellationRequested && firstGate.Token.IsCancellationRequested,
        "Starting newer deletions did not cancel older library requests.");
      firstGate.Release(); oldGate.Release(); Pump(firstRemoval); Pump(oldScan);
      Require(!oldScan.Result && events.Count == 0, "A cancelled snapshot repainted cards before the newest request completed.");
      secondGate.Release(); Pump(secondRemoval); Pump(model.ThumbnailsReady);
      Require(events.Count == 2 && events.All(change => change.Action == NotifyCollectionChangedAction.Remove) &&
        !model.Wallpapers.Any(card => ReferenceEquals(card, first) || ReferenceEquals(card, second)),
        "Out-of-order scans restored deleted cards or rebuilt the collection.");
      cards.Remove(first.Item.Path); cards.Remove(second.Item.Path); AssertRetained(model, cards);
      Require(ReferenceEquals(model.SelectedWallpaper, selected) && ReferenceEquals(model.DraftPresentation, draft) &&
        ReferenceEquals(fixture.Window.PreviewReady, preview), "Concurrent deletions discarded a newer selection or draft.");
      report.Add("PASS two concurrent removals reject out-of-order snapshots, retain latest edits and emit only the two affected Remove events");

      events.Clear();
      var queryGate = fixture.Catalog.HoldNext();
      var queryScan = model.ReloadLibraryAsync(); Pump(queryGate.Entered.Task);
      model.SearchText = "Alpha";
      Require(queryGate.Token.IsCancellationRequested, "Search changes did not immediately cancel the prior scan before debounce.");
      var newestGate = fixture.Catalog.HoldNext();
      var newestScan = model.ReloadLibraryAsync(); Pump(newestGate.Entered.Task);
      queryGate.Release(); Pump(queryScan);
      Require(!queryScan.Result && events.Count == 0, "A late query snapshot repainted the library.");
      newestGate.Release(); Pump(newestScan); Pump(model.ThumbnailsReady);
      Require(model.Wallpapers.Count > 0 && model.Wallpapers.All(card => card.Name.Contains("Alpha", StringComparison.Ordinal)) &&
        events.All(change => change.Action == NotifyCollectionChangedAction.Remove),
        "The latest search returned stale or rebuilt matching results.");
      AssertRetained(model, cards, onlyCurrent: true);
      Require(ReferenceEquals(model.SelectedWallpaper, selected) && ReferenceEquals(model.DraftPresentation, draft),
        "Filtering a selected wallpaper cleared its draft.");
      model.SearchText = ""; Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady);
      Require(model.Wallpapers.Contains(selected) && ReferenceEquals(model.SelectedWallpaper, selected),
        "Returning from a filter lost the selected card identity.");
      report.Add("PASS search invalidates old work before debounce, accepts only the latest snapshot and preserves matching/selected card identity");
    }
    finally { model.Wallpapers.CollectionChanged -= OnChanged; }
    void OnChanged(object? sender, NotifyCollectionChangedEventArgs args) => events.Add(args);
  }

  private static void CancelWallpaperEngineQuery(Fixture fixture, List<string> report)
  {
    using var cancellation = new CancellationTokenSource();
    var query = fixture.Model.GetWallpaperEngineAsync(cancellation.Token);
    Pump(fixture.QueryEntered.Task); cancellation.Cancel();
    try { Pump(query); throw new InvalidOperationException("The cancelled Wallpaper Engine query completed successfully."); }
    catch (OperationCanceledException) { }
    Require(fixture.QueryToken.IsCancellationRequested && !fixture.Model.IsErrorMessage,
      "Caller cancellation did not reach the read-only service query or changed the UI into an error state.");
    report.Add("PASS cancellable Wallpaper Engine query propagates caller cancellation without applying or changing the library");
  }

  private sealed record CardState(WallpaperCard Card, WallpaperItem Item, Media.ImageSource Thumbnail);
  private static Dictionary<string, CardState> Snapshot(ManagerViewModel model) => model.Wallpapers.ToDictionary(
    card => card.Item.Path, card => new CardState(card, card.Item, card.Thumbnail ?? throw new InvalidOperationException("Missing fixture thumbnail.")),
    StringComparer.OrdinalIgnoreCase);
  private static void AssertRetained(ManagerViewModel model, Dictionary<string, CardState> before, bool onlyCurrent = false)
  {
    foreach (var entry in before)
    {
      var card = model.Wallpapers.SingleOrDefault(item => item.Item.Path.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
      if (card is null && onlyCurrent) continue;
      Require(card is not null && ReferenceEquals(card, entry.Value.Card) && ReferenceEquals(card.Item, entry.Value.Item) &&
        ReferenceEquals(card.Thumbnail, entry.Value.Thumbnail), "An unchanged card, item or thumbnail was recreated: " + entry.Value.Card.Name);
    }
  }
  private static void AssertSingleRemove(List<NotifyCollectionChangedEventArgs> events, WallpaperCard removed) =>
    Require(events.Count == 1 && events[0].Action == NotifyCollectionChangedAction.Remove &&
      events[0].OldItems?.Count == 1 && ReferenceEquals(events[0].OldItems![0], removed),
      "Removing one wallpaper raised Reset, Replace, Add or events for unaffected cards.");
  private static void CreatePicture(string path, Drawing.Color color, int width = 96, int height = 64)
  {
    using var image = new Drawing.Bitmap(width, height);
    using var graphics = Drawing.Graphics.FromImage(image);
    graphics.Clear(color); graphics.FillRectangle(Drawing.Brushes.White, 0, 0, 12, height);
    image.Save(path, Drawing.Imaging.ImageFormat.Png);
  }
  private static IEnumerable<Wpf.DependencyObject> Descendants(Wpf.DependencyObject root)
  {
    yield return root;
    for (var index = 0; index < Media.VisualTreeHelper.GetChildrenCount(root); index++)
      foreach (var child in Descendants(Media.VisualTreeHelper.GetChild(root, index))) yield return child;
  }
  private static T Named<T>(Wpf.DependencyObject root, string name) where T : Wpf.FrameworkElement =>
    Descendants(root).OfType<T>().Single(element => element.Name == name);
  private static void Layout(Wpf.FrameworkElement view)
  {
    var size = new Wpf.Size(1360, 840);
    view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); view.UpdateLayout();
  }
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
      var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
      timer.Tick += (_, _) => frame.Continue = false;
      _ = task.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false)),
        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
      timer.Start(); try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
      if (!task.IsCompleted) throw new TimeoutException("A9 library fixture timed out.");
    }
    task.GetAwaiter().GetResult(); Drain();
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A9 library fixture: " + message); }

  private sealed class ScanGate
  {
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<IReadOnlyList<WallpaperItem>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public IReadOnlyList<WallpaperItem> Items { get; set; } = Array.Empty<WallpaperItem>();
    public CancellationToken Token { get; set; }
    public void Release() => Completion.TrySetResult(Items);
  }
  private sealed class HeldCatalog
  {
    private readonly WallpaperCatalog _catalog = new();
    private readonly Queue<ScanGate> _gates = new();
    public ScanGate HoldNext() { var gate = new ScanGate(); _gates.Enqueue(gate); return gate; }
    public async Task<IReadOnlyList<WallpaperItem>> LoadAsync(string path, string? query, CancellationToken token)
    {
      var gate = _gates.Count > 0 ? _gates.Dequeue() : null;
      var result = await _catalog.LoadAsync(path, query, gate is null ? token : CancellationToken.None);
      if (gate is null) return result;
      gate.Items = result; gate.Token = token; gate.Entered.TrySetResult();
      // Intentionally finish after cancellation, as a slow directory provider
      // can do. The view model must reject this successfully completed snapshot.
      return await gate.Completion.Task;
    }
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
  private sealed class Fixture : IDisposable
  {
    public string Library { get; }
    public SettingsStore Store { get; }
    public ManagerViewModel Model { get; }
    public ManagerWindow Window { get; }
    public Wpf.FrameworkElement View { get; }
    public HeldCatalog Catalog { get; } = new();
    public FakeHost Host { get; } = new();
    public TaskCompletionSource QueryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken QueryToken { get; private set; }
    private readonly DreamSkinService _service;
    private readonly OffscreenSource _presentation;
    public Fixture(RuntimeProvisioner runtime, string root, bool large = false)
    {
      Library = Path.Combine(root, "library"); Directory.CreateDirectory(Library);
      for (var index = 0; index < 64; index++)
      {
        var path = Path.Combine(Library, $"{(index % 2 == 0 ? "Alpha" : "Beta")}-{index:00}.png");
        CreatePicture(path, Drawing.Color.FromArgb(45 + index, 115, 165));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.Date.AddMinutes(-index));
      }
      var settings = new AppSettings { LibraryPath = Library };
      if (large)
      {
        var template = Path.Combine(Library, "Alpha-00.png");
        for (var index = 64; index < 1003; index++) File.Copy(template, Path.Combine(Library, $"extra-{index:0000}.png"));
        var both = WallpaperLibraryState.CreateGroup(settings, "Source");
        WallpaperLibraryState.CreateGroup(settings, "Target");
        var other = WallpaperLibraryState.CreateGroup(settings, "Other");
        foreach (var folder in new[] { "left", "right" })
        {
          var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Library, folder)).FullName, "same.png");
          File.Copy(template, path); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.Date.AddDays(-1));
          both.WallpaperKeys.Add(path);
          if (folder == "right") { settings.FavoriteWallpaperKeys.Add(path); other.WallpaperKeys.Add(path); }
        }
      }
      Store = new SettingsStore(Path.Combine(root, "settings.json")); Store.Save(settings);
      async Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
      {
        Require(script == runtime.ManagerCommandScript && args.Count == 2 && args[0] == "-Action" && args[1] == "ListWallpaperEngine",
          "Library operations requested an unexpected client command.");
        QueryToken = token; QueryEntered.TrySetResult();
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException("The fake query must be cancelled.");
      }
      _service = new DreamSkinService(runtime, Execute, Host, Path.Combine(root, "native-cache"), clientRunningProbe: () => true);
      Model = new ManagerViewModel(_service, Store, enableStartupIntegration: false, loadLibrary: Catalog.LoadAsync);
      var thread = Environment.CurrentManagedThreadId;
      Model.PropertyChanged += (_, _) => Require(Environment.CurrentManagedThreadId == thread, "Notifications left the UI dispatcher.");
      Pump(Model.InitializeAsync()); Pump(Model.ThumbnailsReady);
      if (!large)
        Require(Model.Wallpapers.Count == 64 && Model.Wallpapers.All(card => card.Thumbnail is { IsFrozen: true }),
          "Real private images did not load as frozen thumbnails.");
      Window = new ManagerWindow(Model, enableTray: false, previewCacheRoot: Path.Combine(root, "preview-cache"));
      View = Window.RootView; Window.Content = null; View.DataContext = Model;
      Wpf.Documents.TextElement.SetFontFamily(View, Window.FontFamily);
      _presentation = new OffscreenSource(View); Layout(View);
    }
    public void Dispose()
    {
      _presentation.Dispose(); Window.RequestExit(); Window.Dispose(); Model.Dispose(); _service.Dispose(); Drain();
    }
  }
  private sealed class FakeHost : IWallpaperHost
  {
    public int ApplyCount { get; private set; }
    public bool IsActive => false;
    public bool IsPaused => false;
    public int RevealPercent => 25;
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> official, CancellationToken token,
      WallpaperPresentation? presentation = null)
    { ApplyCount++; throw new InvalidOperationException("Library updates cannot apply wallpaper."); }
    public void SetReveal(int value) { }
    public void Pause() { }
    public void Resume() { }
    public void Remove() { }
    public void Dispose() { }
  }
}
