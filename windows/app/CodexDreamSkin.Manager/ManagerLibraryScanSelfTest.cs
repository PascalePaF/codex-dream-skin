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
      var host = new FixtureHost();
      using var model = new ManagerViewModel(new DreamSkinService(runtime, (_, _, _) =>
        throw new InvalidOperationException("Unexpected client command."), host, Path.Combine(root, "native"), () => false),
        store, enableStartupIntegration: false, loadLibrary: Scan);
      model.SetLibraryThumbnailVisibility(false);
      Pump(model.InitializeAsync());
      model.SetPlaylistPanelOpen(true);
      Pump(model.PlaylistListingReady);
      var first = model.Groups.Single(g => g.Id == both.Id);
      var second = model.Groups.Single(g => g.Id == one.Id);
      void Settle() { Pump(model.PlaylistListingReady); Drain(); }
      bool Members(params string[] names) => model.PlaylistEntries.Select(row => row.Name).SequenceEqual(names);

      var baseline = reads;
      model.SelectedGroup = first;
      Settle();
      Require(reads == baseline + 1 && Members("B", "A") && model.CanSelectLibraryItems, "Group switch scanned twice.");
      model.SortOrder = LibrarySortOrder.Name;
      Settle();
      Require(reads == baseline + 2 && Members("A", "B"), "Sorting rescanned or retained stale ordering.");
      model.IsLightTheme = true;
      model.CardWidth = 180;
      model.SaveLayout(0.22, 0.6);
      model.SetPlaylistPanelOpen(true);
      Settle();
      Require(reads == baseline + 2, "A display preference invalidated the playlist.");

      var stalled = hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
      model.SelectedGroup = second;
      var oldListing = model.PlaylistListingReady;
      Require(!oldListing.IsCompleted && !model.CanEditPlaylist, "Editor accepted changes during navigation.");
      model.SelectedGroup = first;
      stalled.SetResult([beta]);
      Settle();
      Pump(oldListing);
      Require(heldToken.IsCancellationRequested && Members("A", "B") && model.CanEditPlaylist && reads == baseline + 4,
        "A stale result or cancelled editor replaced the selected group.");

      failNext = true;
      model.SelectedGroup = second;
      Settle();
      Require(model.IsErrorMessage && Members("B") && reads == baseline + 6, "A failed listing stranded the editor.");
      model.SearchText = "A";
      Pump(model.ReloadLibraryAsync());
      baseline = reads;
      model.SelectedGroup = first;
      Settle();
      if (!model.CanSelectLibraryItems) Pump(WaitForResults());
      Require(reads == baseline + 2 && Members("A", "B") && model.Wallpapers.Single().Name == "A" && host.Attempted.Count == 0,
        "A filtered grid supplied an incomplete playlist or started playback.");

      async Task WaitForResults()
      {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!model.CanSelectLibraryItems) await Task.Delay(10, timeout.Token);
      }
    }
    finally { SynchronizationContext.SetSynchronizationContext(previous); }
  }

  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("Library scans: " + message); }
}
