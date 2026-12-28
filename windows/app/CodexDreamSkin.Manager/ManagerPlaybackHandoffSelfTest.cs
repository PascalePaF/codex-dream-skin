using System.Text.Json;
using System.Windows.Threading;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerPlaybackHandoffSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-update-playback-" + Guid.NewGuid().ToString("N"));
    var previous = SynchronizationContext.Current;
    Directory.CreateDirectory(root);
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      var playing = new WallpaperPlaybackDiagnostics(new(3840, 2160), new(1280, 720), new(1280, 720), true, false, true, true, "");
      var label = ManagerWindow.DescribePlayback(playing);
      Require(label.Title.Contains("壁纸 · 节能 1280 × 720") && label.Detail.Contains("3840 × 2160") &&
        ManagerWindow.DescribePlayback(playing with { IsShared = false, IsPreparing = true }).Title.Contains("正在准备") &&
        ManagerWindow.DescribePlayback(playing with { IsProxy = false, Reason = "保留音轨" }).Title.Contains("保留音轨") &&
        ManagerWindow.DescribePlayback(null).Title == "", "Playback diagnostics did not track the actual player.");
      var install = ManagerA12UpdateSelfTest.Installation(Path.Combine(root, "install"));
      Directory.CreateDirectory(install.Cache);
      var library = Directory.CreateDirectory(Path.Combine(root, "photos")).FullName;
      var paths = new[] { "A", "B", "C" }.Select(name => Path.Combine(library, name + ".png")).ToArray();
      for (var i = 0; i < paths.Length; i++)
      {
        WriteImage(paths[i], i);
        File.SetLastWriteTimeUtc(paths[i], new DateTime(2025, 1, 10 - i, 12, 0, 0, DateTimeKind.Utc));
      }
      var store = new SettingsStore(Path.Combine(root, "manager.json"));
      var settings = new AppSettings { LibraryPath = library };
      var group = WallpaperLibraryState.CreateGroup(settings, "雪原");
      group.WallpaperKeys.AddRange(paths);
      store.Save(settings);
      var clock = new FixtureClock();
      Task<ProcessResult> Execute(string script, IReadOnlyList<string> arguments, CancellationToken cancellation)
      {
        var args = arguments.ToList();
        cancellation.ThrowIfCancellationRequested();
        object response = args[args.IndexOf("-Action") + 1] switch {
          "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "test.exe") } },
          "SetWallpaper" => new { themeId = "fixture", name = "test", mediaType = "image", mediaPath = args[args.IndexOf("-Path") + 1] },
          "Pause" => new { paused = true },
          var action => throw new InvalidDataException("Unexpected playback command " + action)
        };
        return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(response), ""));
      }
      ManagerViewModel Open(FixtureHost host) => new(new DreamSkinService(runtime, Execute, host, Path.Combine(root, "native"), () => true), store, false) { PlaylistClock = clock };
      ManagerUpdateTicket Ticket() => new(1, Guid.NewGuid().ToString("N"), install.Root, install.Manifest.InstallationId,
        "V1.0.0.A11", install.ManifestSha256, install.Manifest.Version, "fixture", 1, new string('1', 64), 1, 1, DateTime.UtcNow.Ticks);
      string Stage(ManagerUpdateTicket handoff)
      {
        ManagerUpdateProtocol.WriteNew(ManagerUpdateProtocol.TicketPath(handoff), handoff);
        ManagerUpdateProtocol.WriteNew(Path.Combine(install.Cache, "claimed-" + handoff.Id + ".json"), new { handoff.Id, handoff.Version });
        return handoff.Id + "." + handoff.PlaybackSha256;
      }

      var host = new FixtureHost();
      ManagerPlaybackHandoff snapshot;
      long receiptAt;
      using (var model = Open(host))
      {
        Pump(model.InitializeAsync());
        Require(!model.PlaylistRunning && host.Played.Count == 0, "Ordinary launch unexpectedly applied a wallpaper.");
        model.SelectedGroup = model.Groups.Single(g => g.Id == group.Id);
        model.SetPlaylistPanelOpen(true); Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady);
        model.PlaylistMode = PlaylistMode.Sequential; model.CommitPlaylistInterval("30");
        model.SelectedGroup = model.Groups.Single(g => g.Id == WallpaperLibraryState.AllGroupId);
        Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady);
        Require(!model.CanReserveUpdate && !model.ReserveUpdate(), "A hidden group draft was not protected.");
        model.SelectedGroup = model.Groups.Single(g => g.Id == group.Id);
        Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady);
        Pump(model.ApplyPlaylistAsync()); clock.Advance(8);
        Require(model.PlaylistRunning && host.Played.Single() == paths[0],
          $"Fixture playback failed. State={model.PlaylistStatus}, count={host.Played.Count}, message={model.Message}.");
        model.SelectedWallpaper = model.Wallpapers.Single(card => card.Item.Name == "C");
        model.Brightness = 32;
        Require(model.ReserveUpdate(), "The applied group prevented a normal update.");
        var ticket = model.SaveUpdatePlayback(Ticket());
        var token = Stage(ticket);
        var sidecar = Path.Combine(install.Cache, "playback-" + ticket.Id + ".json");
        Require(!File.ReadAllText(sidecar).Contains("photos", StringComparison.OrdinalIgnoreCase), "The playback record included a user path.");
        Reject(() => ManagerPlaybackHandoff.Claim(ticket.Id + "." + new string('0', 64), install));
        Reject(() => ManagerPlaybackHandoff.Claim(token, install with { Manifest = install.Manifest with { InstallationId = Guid.NewGuid().ToString("N") } }));
        var bytes = File.ReadAllBytes(sidecar);
        File.AppendAllText(sidecar, " ");
        Reject(() => ManagerPlaybackHandoff.Claim(token, install));
        File.WriteAllBytes(sidecar, bytes);
        snapshot = ManagerPlaybackHandoff.Claim(token, install, clock, out receiptAt);
        Require(!File.Exists(sidecar), "Consumed playback handoff was not retired.");
        File.WriteAllBytes(sidecar, bytes);
        Reject(() => ManagerPlaybackHandoff.Claim(token, install));
        model.ReleaseUpdateReservation();
      }
      host = new FixtureHost();
      using (var model = Open(host))
      {
        Pump(model.InitializeAsync());
        clock.Advance(1);
        host.Hold();
        var restore = model.RestoreUpdatePlaybackAsync(snapshot, default, receiptAt);
        Pump(host.Entered); clock.Advance(3); host.Release(); Pump(restore);
        Require(model.PlaylistRunning && host.Played.Single() == paths[0], "Current wallpaper or playlist was not restored.");
        Require(model.ActivePlaylistRemaining == TimeSpan.FromSeconds(22) && model.LastPlaylistTiming is null,
          "Receipt handling or restoration time was charged to playback.");
        model.SelectedWallpaper = model.Wallpapers.Single(card => card.Item.Name == "C");
        Require(model.Brightness == 32 && model.CanUndo, "Unapplied per-wallpaper draft was lost.");
        clock.Advance(21); Pump(model.TickPlaylistAsync());
        Require(host.Played.Count == 1, "The playlist jumped before the remaining time elapsed.");
        clock.Advance(1); host.Hold();
        var switching = model.TickPlaylistAsync();
        Pump(host.Entered); clock.Advance(2);
        Require(model.LastPlaylistTiming is null && ReferenceEquals(switching, model.TickPlaylistAsync()),
          "A pending Apply was counted as complete or began a second switch.");
        host.Release(); Pump(switching);
        Require(host.Played.SequenceEqual(paths.Take(2)), "The original sequence and 22 remaining seconds were not restored.");
        Require(model.LastPlaylistTiming == new PlaylistSwitchTiming(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(22),
          TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(2)) &&
          model.ActivePlaylistRemaining == TimeSpan.FromSeconds(30) && host.MaxConcurrent == 1 &&
          !model.PlaylistTimingSummary.Contains("photos") && !model.PlaylistTimingSummary.Contains(group.Name),
          "Upgrade work, dispatch and Apply were not separated, or timing revealed private information.");
        Pump(model.TogglePauseAsync());
        Require(model.ReserveUpdate(), "Paused update was blocked.");
        var paused = ManagerPlaybackHandoff.Claim(Stage(model.SaveUpdatePlayback(Ticket())), install);
        Require(paused.Item is null && paused.Queue is null, "Paused playback would be reactivated.");
        model.ReleaseUpdateReservation();
      }
      // A15 did not save the sort key. Only its unplayed entries may be
      // reordered, without replaying the current item or resetting its time.
      var missing = paths[1] + ".missing";
      File.Move(paths[1], missing);
      try
      {
        host = new FixtureHost();
        using var model = Open(host);
        Pump(model.InitializeAsync()); Pump(model.RestoreUpdatePlaybackAsync(snapshot, default));
        clock.Advance(22); Pump(model.TickPlaylistAsync());
        Require(model.PlaylistRunning && host.Played.SequenceEqual(new[] { paths[0], paths[2] }),
          "A missing future member discarded the entire update queue or restarted at the beginning.");
        clock.Advance(30); Pump(model.TickPlaylistAsync());
        Require(!model.PlaylistRunning && host.Played.Count == 2, "Restored sequential queue wrapped.");
        Pump(model.ThumbnailsReady);
      }
      finally { File.Move(missing, paths[1]); }
      var originalQueue = snapshot.Queue ?? throw new InvalidDataException("Missing playback queue.");
      Require(originalQueue.Sort == LibrarySortOrder.Newest && originalQueue.Remaining.Length == 2, "Incomplete order snapshot.");
      host = new FixtureHost();
      using (var model = Open(host))
      {
        Pump(model.InitializeAsync());
        var fractional = snapshot with { Queue = originalQueue with { Ticks = TimeSpan.FromMilliseconds(21600).Ticks } };
        Pump(model.RestoreUpdatePlaybackAsync(fractional, default));
        clock.Advance(21); Pump(model.TickPlaylistAsync());
        Require(model.PlaylistPollInterval == TimeSpan.FromMilliseconds(600), "Fractional deadline rounded up to a full poll.");
        var pollChanges = 0;
        model.PlaylistPollChanged += () => pollChanges++;
        clock.AdvanceMilliseconds(150); Pump(model.TogglePauseAsync());
        clock.AdvanceMilliseconds(300); Pump(model.TogglePauseAsync());
        Require(pollChanges == 2 && model.PlaylistPollInterval == TimeSpan.FromMilliseconds(450),
          "A pause and resume between polls corrupted the fractional remainder.");
        clock.AdvanceMilliseconds(440); Pump(model.TickPlaylistAsync());
        Require(host.Played.Count == 1 && model.PlaylistPollInterval == TimeSpan.FromMilliseconds(16),
          "A near deadline switched early or scheduled a zero-delay loop.");
        clock.AdvanceMilliseconds(90); Pump(model.TickPlaylistAsync());
        Require(host.Played.SequenceEqual(paths.Take(2)) && model.LastPlaylistTiming is { } timing &&
          timing.DispatchDelay == TimeSpan.FromMilliseconds(80) && timing.Suspended == TimeSpan.FromMilliseconds(300) &&
          timing.Budget == TimeSpan.FromMilliseconds(21600) && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(30),
          "Fractional timing mixed dispatch delay, paused time or the next card's duration.");
      }
      var legacy = snapshot with { Queue = originalQueue with { Sort = null, Remaining = originalQueue.Remaining.Reverse().ToArray() } };
      host = new FixtureHost();
      using (var model = Open(host))
      {
        Pump(model.InitializeAsync()); Pump(model.RestoreUpdatePlaybackAsync(legacy, default));
        clock.Advance(21); Pump(model.TickPlaylistAsync());
        Require(host.Played.SequenceEqual(paths.Take(1)), "Legacy upgrade changed the remaining duration.");
        clock.Advance(1); Pump(model.TickPlaylistAsync());
        Require(host.Played.SequenceEqual(paths.Take(2)), "Legacy order was not aligned to the library.");
      }
      host = new FixtureHost();
      using (var model = Open(host))
      {
        File.SetLastWriteTimeUtc(paths[0], DateTime.UtcNow.AddHours(-2));
        Pump(model.InitializeAsync()); Pump(model.RestoreUpdatePlaybackAsync(snapshot, default));
        Require(host.Played.Count == 0 && !model.PlaylistRunning, "A modified source was activated after the update.");
      }

      // Roll back before either timer observes the failure. Both cards are in
      // the group: membership alone cannot tell which generation is visible.
      ManagerPlaybackHandoff recovered;
      host = new FixtureHost();
      using (var model = Open(host))
      {
        Pump(model.InitializeAsync());
        model.PreviewPlaybackGroupId = group.Id;
        Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady);
        model.SelectedWallpaper = model.Wallpapers.Single(card => card.Key == paths[0]);
        model.Brightness = 14;
        Pump(model.ApplyAsync());
        var original = host.Presentation;
        model.SelectedWallpaper = model.Wallpapers.Single(card => card.Key == paths[1]);
        model.Brightness = 37;
        Pump(model.ApplyPreviewAsync());
        Require(model.PlaylistRunning && host.Played.SequenceEqual(paths.Take(2)) && host.Presentation.Brightness == 37,
          "The rollback fixture never committed its replacement.");
        host.RollBack();
        Require(host.Presentation == original && model.ReserveUpdate(), "Rollback did not retain the previous presentation.");
        recovered = ManagerPlaybackHandoff.Claim(Stage(model.SaveUpdatePlayback(Ticket())), install);
        Require(recovered.Queue is null && recovered.RecoveredPresentation == original,
          "Handoff kept a failed queue or lost the visible parameters.");
        model.ReleaseUpdateReservation();
      }
      host = new FixtureHost();
      using (var model = Open(host))
      {
        Pump(model.InitializeAsync()); Pump(model.RestoreUpdatePlaybackAsync(recovered, default));
        clock.Advance(31); Pump(model.TickPlaylistAsync());
        Require(!model.PlaylistRunning && host.Played.Single() == paths[0] && host.Presentation.Brightness == 14,
          "An update after rollback lost the visible wallpaper or revived the failed timer.");
        model.SelectedWallpaper = model.Wallpapers.Single(card => card.Key == paths[1]);
        Require(model.Brightness == 37, "Restoring the visible wallpaper overwrote the failed card's own settings.");
      }

      ManagerPlaybackHandoff shuffled;
      host = new FixtureHost();
      using (var model = Open(host))
      {
        Pump(model.InitializeAsync()); Pump(model.PlaylistListingReady);
        // The successful restore changed preferences back to A. The old
        // handoff, which expected B, must now be rejected.
        Pump(model.RestoreUpdatePlaybackAsync(recovered, default));
        Require(host.Attempted.Count == 0, "Recovered parameters bypassed a changed preference digest.");
        model.SelectedWallpaper = model.Wallpapers.Single(card => card.Key == paths[0]);
        model.PlaylistMode = PlaylistMode.Shuffle;
        Pump(model.ApplyPreviewAsync());
        Require(model.PlaylistRunning && model.ReserveUpdate(), "Unable to stage a shuffled playlist.");
        shuffled = ManagerPlaybackHandoff.Claim(Stage(model.SaveUpdatePlayback(Ticket())), install);
        model.ReleaseUpdateReservation();
      }
      host = new FixtureHost();
      using (var model = Open(host))
      {
        Pump(model.InitializeAsync()); Pump(model.PlaylistListingReady);
        var requested = paths.Single(path => ManagerPlaybackHandoff.Key(path) == shuffled.Queue!.Remaining[1]);
        model.SelectedWallpaper = model.Wallpapers.Single(card => card.Key == requested);
        Pump(model.RestoreUpdatePlaybackAsync(shuffled, default));
        Require(model.PlaylistRunning && host.Played.Single() == paths[0], "Shuffle restore changed the current wallpaper.");
        Pump(model.ApplyPreviewAsync());
        Require(host.Played.SequenceEqual(new[] { paths[0], requested }), "A startup selection was mistaken for shuffle continuation.");
        Pump(model.ThumbnailsReady);
      }
      var sequence = new PlaylistOrder(PlaylistMode.Shuffle, null, new Random(55));
      var first = sequence.Next(paths)!;
      var restored = new PlaylistOrder(PlaylistMode.Shuffle, null, Random.Shared);
      restored.Resume(first, sequence.RemainingKeys);
      Require(restored.Next(paths) == sequence.Next(paths) && restored.Next(paths) == sequence.Next(paths), "Lost shuffle order.");
      foreach (var mode in new[] { PlaylistMode.ReverseLoop, PlaylistMode.ReverseOnce })
      {
        ManagerPlaybackHandoff reverse;
        host = new FixtureHost();
        using (var model = Open(host))
        {
          Pump(model.InitializeAsync());
          model.PreviewPlaybackGroupId = group.Id;
          model.SortOrder = LibrarySortOrder.Name;
          Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady);
          model.SelectedWallpaper = model.Wallpapers.Single(card => card.Key == paths[2]);
          model.PlaylistMode = mode;
          model.CommitPlaylistInterval("30");
          Pump(model.ApplyPreviewAsync());
          clock.Advance(7);
          Require(model.PlaylistRunning && model.ReserveUpdate(), "Unable to stage reverse playback.");
          reverse = ManagerPlaybackHandoff.Claim(Stage(model.SaveUpdatePlayback(Ticket())), install);
          Require(reverse.Queue is { } queue && queue.Members.SequenceEqual(paths.Select(ManagerPlaybackHandoff.Key)) &&
            queue.Remaining.SequenceEqual(paths.Take(2).Reverse().Select(ManagerPlaybackHandoff.Key)),
            "The snapshot mixed up library order and the unplayed reverse tail.");
          model.ReleaseUpdateReservation();
        }
        host = new FixtureHost();
        using (var model = Open(host))
        {
          Pump(model.InitializeAsync()); Pump(model.RestoreUpdatePlaybackAsync(reverse, default));
          Require(model.PlaylistRunning && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(23),
            "Reverse handoff restarted the timer or dropped the group.");
          clock.Advance(23); Pump(model.TickPlaylistAsync());
          clock.Advance(30); Pump(model.TickPlaylistAsync());
          Require(host.Played.SequenceEqual(paths.Reverse()), "An update reversed the remaining queue twice.");
          clock.Advance(30); Pump(model.TickPlaylistAsync());
          Require(mode == PlaylistMode.ReverseLoop
            ? model.PlaylistRunning && host.Played.SequenceEqual(paths.Reverse().Append(paths[2]))
            : !model.PlaylistRunning && host.Played.SequenceEqual(paths.Reverse()),
            "A restored reverse queue lost its lap boundary.");
          Pump(model.ThumbnailsReady);
        }
      }
      File.WriteAllText(Path.Combine(Path.GetTempPath(), "codex-playback-handoff.log"),
        "PASS hidden draft, unchanged selection, single-use digest, tamper, identity, remaining 22 s, missing future member, shuffle, unsaved adjustment, paused state, changed source, decoder rollback, startup selection and both reverse modes");
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }
  private static void Reject(Action action)
  {
    try { action(); }
    catch (Exception error) when (error is IOException or InvalidDataException) { return; }
    throw new InvalidOperationException("Invalid playback handoff was accepted.");
  }
  private static void Require(bool valid, string text) { if (!valid) throw new InvalidOperationException(text); }
}
