using System.Text.Json;
using System.Windows.Threading;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerPlaylistOrderSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-playback-order-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var previous = SynchronizationContext.Current;
    var report = new List<string>();
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      var library = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
      var paths = new[] { "C", "A", "D", "B" }.Select(name => Path.Combine(library, name + ".png")).ToArray();
      for (var i = 0; i < paths.Length; i++)
      {
        WriteImage(paths[i], i % 3);
        File.SetLastWriteTimeUtc(paths[i], new DateTime(2025, 1, 10 - i, 12, 0, 0, DateTimeKind.Utc));
      }
      var store = new SettingsStore(Path.Combine(root, "settings.json"));
      var settings = new AppSettings { LibraryPath = library };
      var group = WallpaperLibraryState.CreateGroup(settings, "本次播放");
      group.WallpaperKeys.AddRange(paths.Reverse());
      store.Save(settings);
      var host = new FixtureHost();
      var clock = new FixtureClock();
      Task<ProcessResult> Execute(string _, IReadOnlyList<string> args, CancellationToken token)
      {
        token.ThrowIfCancellationRequested();
        var list = args.ToList();
        object response = list[list.IndexOf("-Action") + 1] switch {
          "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fixture-client.exe") } },
          "SetWallpaper" => new { themeId = "fixture", name = "Fixture", mediaType = "image", mediaPath = list[list.IndexOf("-Path") + 1] },
          "Pause" => new { paused = true },
          var action => throw new InvalidOperationException("Unexpected test action: " + action)
        };
        return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(response), ""));
      }
      using var model = new ManagerViewModel(new DreamSkinService(runtime, Execute, host, Path.Combine(root, "native"), () => true), store, false);
      model.PlaylistClock = clock;
      Pump(model.InitializeAsync());
      model.SelectedGroup = model.Groups.Single(g => g.Id == group.Id);
      model.PreviewPlaybackGroupId = group.Id;
      void CheckOrder(LibrarySortOrder sort, IEnumerable<string> expected)
      {
        model.SortOrder = sort;
        Require(store.Load().LibrarySort == sort, "The next launch would use a different library order.");
        Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady); Drain();
        Require(model.Wallpapers.Select(card => card.Key).SequenceEqual(expected) &&
          model.PlaylistEntries.Select(row => row.Key).SequenceEqual(expected), $"Library and group order disagree for {sort}.");
      }
      CheckOrder(LibrarySortOrder.Largest, paths.OrderByDescending(p => new FileInfo(p).Length).ThenBy(p => p));
      CheckOrder(LibrarySortOrder.Name, paths.OrderBy(p => p));
      CheckOrder(LibrarySortOrder.Newest, paths);
      report.Add("PASS newest, name and size use identical ordering for library and group");
      void Next() { clock.Advance(30); Pump(model.TickPlaylistAsync()); }
      model.PlaylistMode = PlaylistMode.Sequential;
      model.PlaylistEntries.Single(row => row.Key == paths[1]).Included = false;
      Require(model.CommitPlaylistInterval("30"), "Interval rejected.");
      Pump(model.ApplyPreviewAsync());
      Require(host.Played.SequenceEqual(paths.Take(1)), "Sequential did not start with most recently modified member C.");
      CheckOrder(LibrarySortOrder.Name, paths.OrderBy(p => p));
      model.PlaylistMode = PlaylistMode.Shuffle;
      Require(model.ActivePlaybackSummary.Contains("顺序") && model.ActivePlaybackSummary.Contains("最近修改") &&
        model.PreviewGroupSummary.Contains("待应用"), "Unapplied sort or mode replaced the active order label.");
      Next(); Next(); Next();
      Require(!model.PlaylistRunning && host.Played.SequenceEqual(new[] { paths[0], paths[2], paths[3] }),
        "Sequential must play C, D, B only, ignoring unchecked A and subsequent edits.");
      report.Add("PASS checked C D B in modification order, stopped after one traversal even after editing mode and sort");
      host.Played.Clear();
      model.PlaylistMode = PlaylistMode.Loop;
      model.SelectPlaylistMembers(true);
      Pump(model.ApplyPreviewAsync());
      File.SetLastWriteTimeUtc(paths[2], DateTime.UtcNow);
      CheckOrder(LibrarySortOrder.Newest, new[] { paths[2], paths[0], paths[1], paths[3] });
      for (var n = 0; n < 7; n++) Next();
      var names = paths.OrderBy(p => p).ToArray();
      Require(model.PlaylistRunning && host.Played.SequenceEqual(names.Concat(names)), "Metadata edits or resorting reshuffled a running loop.");
      report.Add("PASS name loop A B C D repeated in order across two laps despite a metadata and sort change");
      Pump(model.ThumbnailsReady);
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-playback-order-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(root).StartsWith("codex-playback-order-", StringComparison.Ordinal))
        throw new IOException("Unexpected fixture path.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var file in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(file);
      Directory.Delete(root, recursive: true);
    }
  }
  private static void Require(bool value, string why)
  {
    if (!value) throw new InvalidOperationException("Playback order: " + why);
  }
}
