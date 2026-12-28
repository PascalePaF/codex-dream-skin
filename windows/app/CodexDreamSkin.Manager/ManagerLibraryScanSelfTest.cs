using System.Diagnostics;
using System.Windows.Threading;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerLibraryScanSelfTest
{
  internal static void Run(RuntimeProvisioner runtime, string root)
  {
    var previous = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      var store = new SettingsStore(Path.Combine(root, "settings.json"));
      var settings = new AppSettings { LibraryPath = root };
      var alpha = new WallpaperItem(Path.Combine(root, "A.png"), "A", ".png", WallpaperKind.Image, 1, DateTime.UnixEpoch);
      var beta = new WallpaperItem(Path.Combine(root, "B.png"), "B", ".png", WallpaperKind.Image, 1, DateTime.UnixEpoch.AddDays(1));
      var both = WallpaperLibraryState.CreateGroup(settings, "both");
      both.WallpaperKeys.AddRange([alpha.Path, beta.Path]);
      var one = WallpaperLibraryState.CreateGroup(settings, "one");
      one.WallpaperKeys.Add(beta.Path);
      store.Save(settings);

      var reads = 0;
      var failNext = false;
      TaskCompletionSource<IReadOnlyList<WallpaperItem>>? hold = null;
      CancellationToken heldToken = default;
      Task<IReadOnlyList<WallpaperItem>> Scan(string path, string? query, CancellationToken token)
      {
        reads++;
        if (failNext) { failNext = false; return Task.FromException<IReadOnlyList<WallpaperItem>>(new IOException("fixture")); }
        if (hold is { } pending) { hold = null; heldToken = token; return pending.Task; }
        return Task.FromResult<IReadOnlyList<WallpaperItem>>(query == "A" ? [alpha] : [alpha, beta]);
      }
      var clock = 0L;
      var host = new FixtureHost();
      using var model = new ManagerViewModel(new DreamSkinService(runtime, (_, _, _) =>
        throw new InvalidOperationException("Unexpected client command."), host, Path.Combine(root, "native"), () => false),
        store, enableStartupIntegration: false, loadLibrary: Scan) { LibraryClock = () => clock };
      model.SetLibraryThumbnailVisibility(false);
      Pump(model.InitializeAsync());
      model.SetPlaylistPanelOpen(true);
      Pump(model.PlaylistListingReady);
      var first = model.Groups.Single(g => g.Id == both.Id);
      var second = model.Groups.Single(g => g.Id == one.Id);
      void Settle() { Pump(model.GroupNavigationReady); Pump(model.PlaylistListingReady); Drain(); }
      bool Members(params string[] names) => model.PlaylistEntries.Select(row => row.Name).SequenceEqual(names);

      var baseline = reads;
      model.SelectedGroup = first;
      Settle();
      Require(reads == baseline && Members("B", "A") && model.CanSelectLibraryItems, "Warm group switch touched the disk.");
      model.SortOrder = LibrarySortOrder.Name;
      Settle();
      Require(reads == baseline + 1 && Members("A", "B"), "Sorting rescanned or retained stale ordering.");
      model.IsLightTheme = true;
      model.CardWidth = 180;
      model.SaveLayout(0.22, 0.6);
      model.SetPlaylistPanelOpen(true);
      Settle();
      Require(reads == baseline + 1, "A display preference invalidated the playlist.");

      var selected = model.Wallpapers.Single(card => card.Name == "B");
      model.SelectedWallpaper = selected;
      var draft = model.DraftPresentation;
      model.SelectedGroup = second;
      model.SelectedGroup = first;
      Settle();
      Require(reads == baseline + 1 && Members("A", "B") && model.Wallpapers[1] == selected &&
        model.SelectedWallpaper == selected && model.DraftPresentation == draft && selected.IsSelected,
        "Rapid cached navigation lost the selected identity, draft or ordering.");
      model.SelectedGroup = second;
      Settle();
      Require(reads == baseline + 1 && Members("B") && model.Wallpapers.Single() == selected,
        "The cached subset discarded a shared card or re-read the catalog.");
      model.SelectedGroup = first;
      Settle();
      Require(reads == baseline + 1 && Members("A", "B") && model.Wallpapers[1] == selected,
        "Returning to the larger group lost its order or re-read the catalog.");

      clock += model.LibraryIndexLifetimeMs;
      var stalled = hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
      model.SelectedGroup = second;
      var oldListing = model.PlaylistListingReady;
      Require(!oldListing.IsCompleted && !model.CanEditPlaylist, "Editor accepted changes during navigation.");
      Drain();
      Require(hold is null, "An expired group index suppressed a refresh.");
      model.SelectedGroup = first;
      stalled.SetResult([beta]);
      Settle();
      Pump(oldListing);
      Require(heldToken.IsCancellationRequested && Members("A", "B") && model.CanEditPlaylist && reads == baseline + 3,
        "A stale result or cancelled editor replaced the selected group.");

      clock += model.LibraryIndexLifetimeMs;
      failNext = true;
      model.SelectedGroup = second;
      Settle();
      Require(model.IsErrorMessage && Members("B") && reads == baseline + 5, "A failed listing stranded the editor.");
      model.SearchText = "A";
      Pump(model.ReloadLibraryAsync());
      baseline = reads;
      model.SelectedGroup = first;
      Settle();
      if (!model.CanSelectLibraryItems) Pump(WaitForResults());
      Require(reads == baseline + 1 && Members("A", "B") && model.Wallpapers.Single().Name == "A" && host.Attempted.Count == 0,
        "A filtered grid supplied an incomplete playlist or started playback.");
      model.SelectedGroup = second;
      Settle();
      Require(reads == baseline + 1 && Members("B") && model.Wallpapers.Count == 0 && model.CanSelectLibraryItems,
        "A filtered grid hid an editor member or repeated a full scan.");
      model.SelectedGroup = first;
      Settle();
      Require(reads == baseline + 1 && Members("A", "B") && model.Wallpapers.Single().Name == "A",
        "Returning to a filtered group lost the independent complete listing.");

      model.SearchText = "";
      Pump(model.ReloadLibraryAsync());
      Settle();
      baseline = reads;
      Pump(model.ToggleFavoriteAsync(model.Wallpapers.Single(card => card.Name == "A")));
      model.SelectedGroup = model.Groups.Single(group => group.Id == WallpaperLibraryState.FavoritesGroupId);
      Settle();
      Require(reads == baseline + 1 && Members("A") && model.Wallpapers.Single().Name == "A",
        "A favorite edit did not invalidate the cached group membership.");
      model.SelectedGroup = model.Groups.Single(group => group.Id == WallpaperLibraryState.UngroupedGroupId);
      Settle();
      Require(reads == baseline + 1 && Members() && model.Wallpapers.Count == 0,
        "The ungrouped index included members of custom groups.");
      model.SelectedGroup = model.Groups.Single(group => group.Id == WallpaperLibraryState.AllGroupId);
      Settle();
      Require(reads == baseline + 1 && Members("A", "B") && model.Wallpapers.Count == 2 && host.Attempted.Count == 0,
        "The cached all view lost members, touched disk or triggered playback.");

      if (Environment.GetEnvironmentVariable("CDS_GROUP_BENCHMARK") == "1")
      {
        // Keep the dispatch loop live throughout both runs. Pump's 2 ms
        // sleeps would otherwise inflate the slower asynchronous path.
        var frame = new DispatcherFrame();
        async Task RunBenchmark()
        {
          try { await BenchmarkAsync(runtime, Path.Combine(root, "navigation")); }
          finally { frame.Continue = false; }
        }
        var benchmark = RunBenchmark();
        if (!benchmark.IsCompleted) Dispatcher.PushFrame(frame);
        benchmark.GetAwaiter().GetResult();
      }

      async Task WaitForResults()
      {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!model.CanSelectLibraryItems) await Task.Delay(10, timeout.Token);
      }
    }
    finally { SynchronizationContext.SetSynchronizationContext(previous); }
  }

  // Compare the former rescan-on-every-switch policy with indexed navigation.
  // Both use the same physical fixture, dispatcher and current collection code.
  // This measures the browsing model, not monitor presentation or image decode.
  private static async Task BenchmarkAsync(RuntimeProvisioner runtime, string root)
  {
    const int count = 384, switches = 16;
    var library = Directory.CreateDirectory(Path.Combine(root, "images")).FullName;
    var settings = new AppSettings { LibraryPath = library };
    var left = WallpaperLibraryState.CreateGroup(settings, "left");
    var right = WallpaperLibraryState.CreateGroup(settings, "right");
    using var stream = new MemoryStream();
    using (var bitmap = new System.Drawing.Bitmap(2, 2)) bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
    var png = stream.ToArray();
    for (var i = 0; i < count; i++)
    {
      var path = Path.Combine(library, $"{i:0000}.png");
      File.WriteAllBytes(path, png);
      (i % 2 == 0 ? left : right).WallpaperKeys.Add(path);
    }
    var store = new SettingsStore(Path.Combine(root, "settings.json"));
    store.Save(settings);
    var catalog = new WallpaperCatalog();
    var full = await MeasureAsync(indexed: false);
    var warm = await MeasureAsync(indexed: true);
    Require(full.Reads == switches && warm.Reads == 0, "Unexpected full scan count in navigation benchmark.");
    var output = Path.Combine(Path.GetTempPath(), "cds-group-benchmark.txt");
    SettingsStore.EnsureNoReparsePoints(output);
    File.WriteAllText(output, FormattableString.Invariant(
      $"Library model: {count} PNGs, {switches} switches after warm-up, reload {full.Ms:F3} ms ({full.Reads} scans), indexed {warm.Ms:F3} ms ({warm.Reads} scans), {full.Ms / warm.Ms:F2}x, collection updates included, rendering and decode excluded."));

    async Task<(int Reads, double Ms)> MeasureAsync(bool indexed)
    {
      var reads = 0;
      Task<IReadOnlyList<WallpaperItem>> Scan(string path, string? search, CancellationToken token)
      {
        reads++;
        return catalog.LoadAsync(path, search, token);
      }
      var host = new FixtureHost();
      using var service = new DreamSkinService(runtime, (_, _, _) =>
        throw new InvalidOperationException("Unexpected client command."), host,
        Path.Combine(root, indexed ? "indexed" : "reload"), () => false);
      using var model = new ManagerViewModel(service, store, enableStartupIntegration: false, loadLibrary: Scan)
        { LibraryIndexLifetimeMs = indexed ? 30_000 : 0 };
      model.SetLibraryThumbnailVisibility(false);
      await model.InitializeAsync();
      var a = model.Groups.Single(group => group.Id == left.Id);
      var b = model.Groups.Single(group => group.Id == right.Id);
      var logicalChanges = 0;
      var pageChanges = 0;
      model.Wallpapers.CollectionChanged += (_, _) => logicalChanges++;
      model.LibraryPageCards.CollectionChanged += (_, _) => pageChanges++;
      async Task Switch(int i)
      {
        model.SelectedGroup = i % 2 == 0 ? a : b;
        await model.GroupNavigationReady;
        Require(model.CanSelectLibraryItems && !model.IsErrorMessage && model.Wallpapers.Count == count / 2 &&
          model.LibraryPageCards.Count == ManagerViewModel.LibraryPageSize &&
          int.Parse(model.Wallpapers[0].Name) % 2 == i % 2, "Incorrect group projection in benchmark.");
      }
      for (var i = 0; i < 4; i++) await Switch(i);
      reads = logicalChanges = pageChanges = 0;
      var timer = Stopwatch.StartNew();
      for (var i = 0; i < switches; i++) await Switch(i);
      timer.Stop();
      Require(logicalChanges == switches && pageChanges == switches && host.Attempted.Count == 0 &&
        model.ThumbnailStatistics.Decodes == 0, "Unbatched updates, playback or decoding during benchmark.");
      return (reads, timer.Elapsed.TotalMilliseconds);
    }
  }

  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("Library scans: " + message); }
}
