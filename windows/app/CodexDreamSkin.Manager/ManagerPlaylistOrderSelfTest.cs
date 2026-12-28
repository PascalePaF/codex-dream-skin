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
      var small = WallpaperLibraryState.CreateGroup(settings, "常用");
      small.WallpaperKeys.AddRange(paths.Skip(1));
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
      model.StopPlaylist();
      CheckOrder(LibrarySortOrder.Name, names);
      // A transient null from WPF must preserve the user selection. Exercise the
      // unselected start before any Choose call instead of trying to clear a draft.
      Require(model.SelectedWallpaper is null, "Expected a genuinely unselected preview.");
      model.PlaylistMode = PlaylistMode.ReverseOnce;
      model.PlaylistEntries.Single(row => row.Key == names[3]).Included = false;
      Require(model.PlaybackStartLabel == "首张 · C" && model.PreviewGroupSummary.Contains("倒序"),
        $"Reverse preview did not start from the last checked member: {model.PlaybackStartLabel} / {model.PreviewGroupSummary}");
      host.Played.Clear();
      Pump(model.ApplyPreviewAsync());
      Require(model.ActivePlaybackSummary.Contains("倒序播放一次") && model.ActivePlaybackSummary.Contains("名称") &&
        store.Load().GroupPlaylists[group.Id].Mode == PlaylistMode.ReverseOnce, "The active or saved reverse mode was incorrect.");
      Next(); Next(); Next();
      Require(!model.PlaylistRunning && host.Played.SequenceEqual(names.Take(3).Reverse()) &&
        model.Wallpapers.Single(c => c.IsCurrent).Key == names[0], "Reverse once replayed, skipped or removed the final frame.");
      model.SelectPlaylistMembers(true);
      void Choose(string path) => model.SelectedWallpaper = model.Wallpapers.Single(c => c.Key == path);
      void Start(PlaylistMode mode, string path)
      {
        host.Played.Clear();
        Choose(path);
        model.PlaylistMode = mode;
        Require(model.CommitPlaylistInterval("30") && model.CanApplyPreview, "Expected a playable draft.");
        Pump(model.ApplyPreviewAsync());
        Require(host.Played.SequenceEqual(new[] { path }) && model.Wallpapers.Single(c => c.IsCurrent).Key == path,
          $"{mode} did not begin on the selected member.");
      }
      Start(PlaylistMode.Sequential, names[2]);
      Next(); Next();
      Require(!model.PlaylistRunning && host.Played.SequenceEqual(names.Skip(2)), "Sequential wrapped or skipped the tail.");
      Start(PlaylistMode.Sequential, names[3]);
      Next();
      Require(!model.PlaylistRunning && host.Played.Count == 1, "Sequential repeated after starting at the end.");
      Start(PlaylistMode.Loop, names[2]);
      for (var i = 0; i < 6; i++) Next();
      Require(host.Played.SequenceEqual(names.Skip(2).Concat(names).Append(names[0])) &&
        model.SelectedWallpaper?.Key == names[2] && model.Wallpapers.Single(c => c.IsCurrent).Key == names[0],
        "Loop did not wrap to A or changed the editor selection on advance.");
      Start(PlaylistMode.RepeatOne, names[1]);
      Next(); Next();
      Require(host.Played.Count == 1 && model.PlaylistRunning, "Repeat One restarted the stream or advanced.");
      report.Add("PASS selected C plays C D stop, selected D stops at D, loop C D A B C D A, Repeat One stays on B");
      model.SelectedWallpaper = null;
      Require(model.SelectedWallpaper?.Key == names[1], "A null from rebinding erased the selected start.");
      Start(PlaylistMode.ReverseOnce, names[1]);
      Next(); Next();
      Require(!model.PlaylistRunning && host.Played.SequenceEqual(new[] { names[1], names[0] }), "Reverse once ignored B or wrapped past A.");
      Start(PlaylistMode.ReverseOnce, names[0]);
      Next();
      Require(!model.PlaylistRunning && host.Played.Count == 1, "Reverse once repeated after starting at the first member.");
      Start(PlaylistMode.ReverseLoop, names[2]);
      model.PlaylistMode = PlaylistMode.Sequential;
      Require(model.ActivePlaybackSummary.Contains("倒序播放") && model.PreviewGroupSummary.Contains("待应用"),
        "An unapplied draft replaced the active reverse mode.");
      for (var i = 0; i < 6; i++) Next();
      Require(model.PlaylistRunning && host.Played.SequenceEqual(names.Take(3).Reverse().Concat(names.Reverse())) &&
        model.SelectedWallpaper?.Key == names[2] && model.Wallpapers.Single(c => c.IsCurrent).Key == names[0],
        "Reverse loop did not wrap to D or changed the editor selection.");
      report.Add("PASS reverse starts at last checked C, once stops on A, selected B A stop, loop C B A D C B A despite pending draft");
      Start(PlaylistMode.Shuffle, names[2]);
      for (var i = 1; i < 32; i++)
      {
        if (i % 3 == 0) Next(); else Pump(model.ApplyPreviewAsync());
        Require(host.Played.Count == i + 1 && host.Played[^1] != host.Played[^2], "Shuffle repeated across an Apply or lap.");
      }
      Require(host.Played.Chunk(4).All(lap => lap.Order().SequenceEqual(names)), "A manual reshuffle reset an unfinished lap.");
      if (host.Played[^1] == names[2]) Next();
      model.ReaffirmPlaylistStart(model.SelectedWallpaper!);
      Pump(model.ApplyPreviewAsync());
      Require(host.Played[^1] == names[2], "Clicking the highlighted preview did not re-anchor shuffle.");
      var newStart = names.First(path => path != names[2] && path != host.Played[^1]);
      Start(PlaylistMode.Shuffle, newStart);
      model.SelectPlaylistMembers(false);
      Require(model.PreviewExcluded && !model.CanApplyPreview, "An unchecked selection was applicable.");
      model.PlaylistEntries.Single(r => r.Key == names[2]).Included = true;
      Pump(model.ApplyPreviewAsync());
      Require(host.Played.Count == 1 && !model.CanApplyPreview, "Unchecked selection silently fell back to a different wallpaper.");
      model.IncludePreviewInPlayback();
      Require(model.CanApplyPreview && !model.PreviewExcluded, "Including the preview did not enable Apply.");
      Pump(model.ApplyPreviewAsync());
      Next();
      Require(host.Played[^2] == newStart && host.Played[^1] == names[2], "Included member was not the new start.");
      model.PlaylistEntries.Single(r => r.Key == names[2]).Included = false;
      Pump(model.ApplyPreviewAsync());
      Next(); Next();
      Require(host.Played[^1] == newStart && host.Played.Count == 4 && model.PreviewGroupSummary.Contains("仅 1 张"),
        "Single-member shuffle silently restarted the stream or lacked an explanation.");
      report.Add("PASS 8 shuffle laps mixing manual re-apply and timeouts, fresh selection, unchecked, opt-in and singleton cases");

      void WaitForGroup() { Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady); Drain(); }
      model.PreviewPlaybackGroupId = small.Id;
      WaitForGroup();
      Require(model.SelectedGroup?.Id == small.Id && model.PlaylistEntries.Count == 3, "Right picker did not retarget the library.");
      Start(PlaylistMode.RepeatOne, names[3]);
      model.SelectedGroup = model.Groups.Single(g => g.Id == WallpaperLibraryState.AllGroupId);
      WaitForGroup();
      Require(model.PreviewPlaybackGroupId == WallpaperLibraryState.AllGroupId && model.PlaylistEntries.Count == 4 &&
        model.ActivePlaybackSummary.Contains("常用"), "Left picker did not retarget preview or changed the submitted group.");
      Start(PlaylistMode.Sequential, names[2]);
      Require(!small.WallpaperKeys.Contains(names[2]) && model.ActivePlaybackSummary.Contains("顺序"), "Fixture must exercise the old group mismatch.");
      model.PreviewPlaybackGroupId = small.Id;
      WaitForGroup();
      Require(model.SelectedWallpaper is null && model.PreviewPlaybackGroupId == small.Id && model.PlaylistMode == PlaylistMode.RepeatOne,
        "The foreign selection or previous group's draft leaked into the smaller group.");
      Next();
      Require(host.Played.SequenceEqual(names.Skip(2)), "Changing groups before Apply hijacked the running order.");
      Pump(model.TogglePauseAsync());
      Require(model.IsPaused && model.ActivePlaybackSummary.Contains("已暂停"), "Pause was not reflected in the active label.");
      Start(PlaylistMode.Loop, names[1]);
      Require(!model.IsPaused && host.IsActive, "Explicit replacement blocked on the old manual pause.");
      report.Add("PASS both selectors follow the same group, foreign selection cleared, existing order plays until Apply, replacement resumes manual pause");

      var prior = host.Played.Count;
      Choose(names[3]);
      host.WindowPending = true;
      Pump(model.ApplyPreviewAsync());
      Require(host.Played.Count == prior && model.ActivePlaybackSummary.Contains("等待"), "Lost window did not defer start.");
      host.WindowPending = false;
      Pump(model.ThumbnailsReady);
      var hidden = names[3] + ".unavailable";
      File.Move(names[3], hidden);
      try
      {
        Pump(model.TickPlaylistAsync());
        Require(model.PlaylistRunning && host.Played.Count == prior && model.PlaylistStatus.Contains("不可用"),
          "A missing requested start silently substituted another member or discarded the previous queue.");
      }
      finally { File.Move(hidden, names[3]); }
      Next();
      Require(host.Played[^1] == names[3], "Old session's order changed on failed replacement.");
      host.RollBack();
      model.RefreshStatus();
      Next();
      Require(!model.PlaylistRunning && model.Wallpapers.Single(c => c.IsCurrent).Key == names[1] &&
        model.PlaylistStatus.Contains("decoder failure"), "Late decoder fallback left a stale badge or timer.");
      report.Add("PASS unavailable start during window retry keeps previous queue, late decoder rollback stops the timer and moves the badge");

      var original = host.Presentation;
      Choose(names[1]);
      model.Brightness = 17;
      Start(PlaylistMode.Loop, names[1]);
      Require(host.Presentation != original, "The same-card fallback test must change presentation.");
      host.RollBack();
      model.RefreshStatus();
      Require(!model.PlaylistRunning && host.Presentation == original && model.Brightness == 17 &&
        model.Wallpapers.Single(c => c.IsCurrent).Key == names[1] && model.PlaylistStatus.Contains("decoder failure"),
        "A same-card rollback kept the timer running or replaced the editor's submitted settings.");

      // The playlist timer can run before the slower status panel observes a
      // decoder failure. It must not submit the next wallpaper in that gap.
      foreach (var failed in new[] { names[1], names[3] })
      {
        Start(PlaylistMode.Loop, failed);
        var attempts = host.Attempted.Count;
        host.RollBack();
        Next();
        Require(!model.PlaylistRunning && host.Attempted.Count == attempts && host.Presentation == original &&
          model.PlaylistStatus.Contains("decoder failure"), "A deadline raced ahead of decoder rollback detection.");
        model.RefreshStatus();
        Require(model.Wallpapers.Single(c => c.IsCurrent).Key == names[1], "Rollback restored the wrong current card.");
      }
      Start(PlaylistMode.Loop, names[3]);
      var beforeScan = host.Attempted.Count;
      var rolledBack = false;
      void OnSwitching(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
      {
        if (rolledBack || args.PropertyName != nameof(model.CanApplyPlaylist) || model.CanApplyPlaylist || model.IsApplying) return;
        rolledBack = true;
        host.RollBack();
        host.Pause(); host.Resume(); // Native Resume clears LastError, not the generation change.
      }
      model.PropertyChanged += OnSwitching;
      try { Next(); }
      finally { model.PropertyChanged -= OnSwitching; }
      Require(rolledBack && !model.PlaylistRunning && host.Attempted.Count == beforeScan && host.Presentation == original,
        "A decoder rollback while reopening the group still submitted a new wallpaper.");
      report.Add("PASS same-card and cross-card rollback stop playback before or during a switch, preserving the editor");

      Start(PlaylistMode.Shuffle, names[3]);
      host.RollBack();
      // An explicit click can beat both timers. Never continue a failed bag.
      Pump(model.ApplyPreviewAsync());
      Require(model.PlaylistRunning && host.Played.SequenceEqual(new[] { names[3], names[3] }),
        "Apply after a decoder rollback continued the stale shuffle instead of starting at the selection.");
      report.Add("PASS explicit Apply immediately after rollback restarts shuffle at the selected wallpaper");

      Choose(names[1]);
      model.Brightness = 23;
      Start(PlaylistMode.Loop, names[1]);
      var submitted = host.Presentation;
      clock.Advance(8); Pump(model.TickPlaylistAsync());
      var remaining = TimeSpan.FromSeconds(22);
      Require(model.ActivePlaylistRemaining == remaining && submitted.Brightness == 23,
        "The window-loss fixture did not reach its intended remaining interval.");
      model.Brightness = -27;
      host.Remove();
      host.WindowPending = true;
      clock.Advance(5); Pump(model.TickPlaylistAsync());
      Require(model.PlaylistRunning && !host.IsActive && model.ActivePlaylistRemaining == remaining,
        "Pending reconnect changed the remaining interval.");
      host.WindowPending = false;
      clock.Advance(2); Pump(model.TickPlaylistAsync());
      Require(model.PlaylistRunning && host.IsActive && host.Played.SequenceEqual(new[] { names[1], names[1] }) &&
        host.Presentation == submitted && model.Brightness == -27 && model.ActivePlaylistRemaining == remaining,
        "Losing the host consumed time, skipped the active card or applied the newer preview draft.");
      clock.Advance(21); Pump(model.TickPlaylistAsync());
      Require(host.Played.Count == 2 && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(1),
        "The resumed wallpaper did not retain its full remaining interval.");
      clock.Advance(1); Pump(model.TickPlaylistAsync());
      Require(host.Played.SequenceEqual(new[] { names[1], names[1], names[3] }) && model.PlaylistRunning,
        "Restoring the host consumed or reordered the next playlist member.");
      report.Add("PASS lost host reopens the same submitted wallpaper and preserves 22 seconds and the next member");
      Pump(model.ThumbnailsReady);
      model.StopPlaylist();
      model.PreviewPlaybackGroupId = group.Id;
      WaitForGroup();
      var all = names.Select(path => model.Wallpapers.Single(card => card.Key == path)).ToArray();
      var target = model.Groups.Single(g => g.Id == small.Id);
      model.PreviewPlaybackGroupId = target.Id;
      WaitForGroup();
      model.SelectPlaylistMembers(true);
      model.PlaylistEntries.Single(row => row.Key == names[3]).Included = false;
      Pump(model.RemoveFromGroupAsync(all[1], target)); WaitForGroup();
      Require(model.PlaylistEntries.Count == 2 && model.PlaylistEntries.Count(row => row.Included) == 1,
        "A group edit unexpectedly expanded the explicit subset.");
      model.PlaylistEntries.Single(row => row.Key == names[3]).Included = true;
      Start(PlaylistMode.Loop, names[3]);
      Require(store.Load().GroupPlaylists[target.Id].Members is null,
        "Removed member kept the last checkbox from following future group additions.");
      Pump(model.AddToGroupAsync(all[2], target)); WaitForGroup();
      Require(model.PlaylistEntries.Count == 3 && model.PlaylistEntries.All(row => row.Included),
        "A new member did not follow checking the whole edited group.");
      Next(); Next();
      Require(host.Played.SequenceEqual(new[] { names[3], names[0], names[3] }),
        "Editing the group changed the already submitted queue.");
      model.StopPlaylist();
      var offline = names[2] + ".offline";
      Pump(model.ThumbnailsReady);
      File.Move(names[2], offline);
      try
      {
        model.PlaylistEntries.Single(row => row.Key == names[2]).Included = false;
        WaitForGroup();
        model.PlaylistEntries.Single(row => row.Key == names[0]).Included = false;
        model.PlaylistEntries.Single(row => row.Key == names[0]).Included = true;
      }
      finally { File.Move(offline, names[2]); }
      WaitForGroup();
      Require(!model.PlaylistEntries.Single(row => row.Key == names[2]).Included,
        "Temporarily unavailable unchecked item was silently opted in.");
      model.PlaylistEntries.Single(row => row.Key == names[0]).Included = false;
      Pump(model.AddToGroupAsync(all[1], target)); WaitForGroup();
      Require(model.PlaylistEntries.Count == 4 && !model.PlaylistEntries.Single(row => row.Key == names[1]).Included,
        "An explicit subset unexpectedly expanded to include a new item.");
      Pump(model.ThumbnailsReady);
      report.Add("PASS removed group member does not block follow-all, saved group grows, running queue and explicit subsets stay fixed");
      CheckImageFailures(runtime, root, report);
      CheckVideoFailures(runtime, root, report);
      ManagerPlaylistWarmupSelfTest.Run(runtime);
      report.Add("PASS read-only order, bounded playlist warm-up, verified audio-safe cache hit, preemption and fallback");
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
  private static void CheckImageFailures(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var library = Directory.CreateDirectory(Path.Combine(root, "pictures")).FullName;
    var paths = "ABCD".Select(letter => Path.Combine(library, letter + ".png")).ToArray();
    foreach (var path in paths) WriteImage(path, 0);
    var store = new SettingsStore(Path.Combine(root, "picture-settings.json"));
    store.Save(new AppSettings { LibraryPath = library });
    var host = new FixtureHost();
    var clock = new FixtureClock();
    var commands = new List<string>();
    string? removeAtRead = null;
    string? brokenStore = null;
    Task<ProcessResult> Execute(string _, IReadOnlyList<string> args, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      var list = args.ToList();
      var action = list[list.IndexOf("-Action") + 1];
      var path = action == "SetWallpaper" ? list[list.IndexOf("-Path") + 1] : "";
      if (action == "SetWallpaper")
      {
        commands.Add(path);
        if (path == removeAtRead) { File.Move(path, path + ".offline"); removeAtRead = null; }
        if (path == brokenStore || (File.Exists(path) && new FileInfo(path).Length < 8))
          return Task.FromResult(new ProcessResult(1, "", "fixture rejected"));
      }
      object response = action switch
      {
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fixture-client.exe") } },
        "SetWallpaper" => new { themeId = "fixture", name = "Picture", mediaType = "image", mediaPath = path },
        "Pause" => new { paused = true },
        _ => throw new InvalidOperationException("Unexpected image test command")
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(response), ""));
    }
    using var service = new DreamSkinService(runtime, Execute, host, Path.Combine(root, "picture-native"), () => true);
    using var model = new ManagerViewModel(service, store, false);
    model.PlaylistClock = clock;
    Pump(model.InitializeAsync());
    model.SortOrder = LibrarySortOrder.Name;
    model.PreviewPlaybackGroupId = WallpaperLibraryState.AllGroupId;
    Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady); Pump(model.ThumbnailsReady);
    void Tick(int seconds = 1) { clock.Advance(seconds); Pump(model.TickPlaylistAsync()); }
    void Begin(PlaylistMode mode)
    {
      model.StopPlaylist();
      commands.Clear(); host.Played.Clear();
      model.SelectedWallpaper = model.Wallpapers.Single(c => c.Key == paths[0]);
      model.PlaylistMode = mode;
      Require(model.CommitPlaylistInterval("30") && model.CanApplyPreview, "Invalid picture fixture.");
      Pump(model.ApplyPreviewAsync());
      Require(model.PlaylistRunning && host.Played.SequenceEqual(paths.Take(1)), "Picture fixture did not start on A.");
    }

    Begin(PlaylistMode.Sequential);
    File.WriteAllBytes(paths[1], [1, 2, 3]);
    try
    {
      _ = WallpaperItemException.Read(() => WallpaperImageSource.Read(paths[1]));
      throw new InvalidOperationException("A damaged image was decoded.");
    }
    catch (WallpaperItemException error) when (error.InnerException is not null) { }
    removeAtRead = paths[2];
    Tick(30); Tick(); Tick();
    Require(commands.SequenceEqual(paths) && host.Played.SequenceEqual(new[] { paths[0], paths[3] }) &&
      model.PlaylistRunning && !model.WallpaperHasError && model.SelectedWallpaper?.Key == paths[0],
      "Invalid PNG and disappeared file must consume exactly their own slots.");
    Tick(30);
    Require(!model.PlaylistRunning && commands.Count == 4, "Sequential must stop after the last good picture.");
    File.Move(paths[2] + ".offline", paths[2]);
    report.Add("PASS corrupt PNG and disappearance between scan and commit skip once without changing the draft");

    Begin(PlaylistMode.Loop);
    Tick(30);
    File.Move(paths[2], paths[2] + ".offline");
    File.Move(paths[3], paths[3] + ".offline");
    Tick(); Tick(29);
    Require(model.PlaylistRunning && host.Played.Count == 1 && commands.Count == 2 &&
      model.ActivePlaylistRemaining == TimeSpan.FromSeconds(1), "Disappearing candidates dropped the only good frame.");
    WriteImage(paths[1], 1);
    Tick();
    Require(host.Played.SequenceEqual(paths.Take(2)), "Loop failed to resume after repairing the missing candidate.");
    File.Move(paths[2] + ".offline", paths[2]);
    File.Move(paths[3] + ".offline", paths[3]);
    report.Add("PASS membership change during recovery retains A and retries B after a full interval");

    foreach (var mode in new[] { PlaylistMode.Loop, PlaylistMode.ReverseLoop, PlaylistMode.Shuffle })
    {
      Begin(mode);
      foreach (var path in paths.Skip(1)) File.WriteAllBytes(path, [3, 2, 1]);
      Tick(30); Tick(); Tick(); Tick(29);
      Require(model.PlaylistRunning && host.Played.Count == 1 && commands.Count == 4 &&
        commands.Distinct().Count() == 4 && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(1),
        "A failing lap must try each other file once and retain the good frame.");
      foreach (var path in paths.Skip(1)) WriteImage(path, 2);
      Tick();
      Require(host.Played.Count == 2 && host.Played[1] != paths[0] && (mode != PlaylistMode.Loop || host.Played[1] == paths[1]) &&
        (mode != PlaylistMode.ReverseLoop || host.Played[1] == paths[^1]),
        "The visible picture was needlessly replayed after the other files recovered.");
    }
    report.Add("PASS loop and shuffle retry immediately after the survivor interval without repeating the visible image");

    Begin(PlaylistMode.Loop);
    Tick(7);
    clock.Advance(1); // The failed replacement arrives between polls.
    File.WriteAllBytes(paths[2], [1, 2, 3]);
    model.SelectedWallpaper = model.Wallpapers.Single(c => c.Key == paths[2]);
    Pump(model.ApplyPreviewAsync());
    Require(model.PlaylistRunning && host.Played.Count == 1 && commands.SequenceEqual(new[] { paths[0], paths[2] }) &&
      model.ActivePlaylistRemaining == TimeSpan.FromSeconds(22), "Failed manual start replaced the previous playlist.");
    Tick(22);
    Require(host.Played.SequenceEqual(paths.Take(2)), "Previous queue did not resume from its own cursor.");
    WriteImage(paths[2], 1);
    brokenStore = paths[2];
    Tick(30); Tick();
    Require(!model.PlaylistRunning && model.WallpaperHasError && host.Played.Count == 2 && commands.Count == 4,
      "A command failure with valid media must not be mistaken for a bad file.");
    report.Add("PASS manual failure preserves prior queue and duration, generic theme-store failure stops safely");
    brokenStore = null;
    CheckQueuedReferences(runtime, root, paths, Execute);
    report.Add("PASS bounded reference checks, missing head, paused retry, selected start, shuffled and loop boundaries");
  }

  private static void CheckQueuedReferences(RuntimeProvisioner runtime, string root, string[] paths,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> execute)
  {
    var settings = new AppSettings { LibraryPath = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName,
      LocalWallpaperPaths = paths.ToList() };
    // A full reference pass consults the injected Workshop roots for this
    // offline card. A known pair of local references has no reason to do so.
    settings.WallpaperEngineImports.Add(new() { WorkshopRoot = Path.Combine(root, "steamapps", "workshop", "content", "431960"),
      WorkshopId = "123", RelativePath = "project.json", Name = "Offline", ProjectType = WorkshopProjectType.Web });
    var store = new SettingsStore(Path.Combine(root, "queued-settings.json"));
    store.Save(settings);
    var host = new FixtureHost();
    var clock = new FixtureClock();
    var fullChecks = 0;
    using var service = new DreamSkinService(runtime, execute, host, Path.Combine(root, "queued-native"), () => true,
      steamLibraries: () => { Interlocked.Increment(ref fullChecks); return Array.Empty<string>(); });
    var catalog = new WallpaperCatalog();
    var checkMs = 0;
    using var model = new ManagerViewModel(service, store, false, loadLibrary: (path, query, token) =>
    {
      clock.AdvanceMilliseconds(checkMs);
      return catalog.LoadAsync(path, query, token);
    }) { PlaylistClock = clock };
    Pump(model.InitializeAsync());
    model.SortOrder = LibrarySortOrder.Name;
    model.PreviewPlaybackGroupId = WallpaperLibraryState.AllGroupId;
    Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady); Pump(model.ThumbnailsReady);
    void Tick(int seconds = 30) { clock.Advance(seconds); Pump(model.TickPlaylistAsync()); }
    void Start(PlaylistMode mode, int index = 0)
    {
      model.StopPlaylist(); host.Played.Clear();
      model.SelectedWallpaper = model.Wallpapers.Single(c => c.Key == paths[index]);
      model.PlaylistMode = mode;
      var before = fullChecks;
      Require(model.CommitPlaylistInterval("30") && model.CanApplyPreview, "Invalid reference fixture.");
      Pump(model.ApplyPreviewAsync());
      Require(host.Played.SequenceEqual([paths[index]]) && fullChecks > before,
        "The selected start bypassed the full group check.");
    }

    Start(PlaylistMode.Loop, 1);
    var baseline = fullChecks;
    checkMs = 65;
    Tick();
    Require(fullChecks == baseline && host.Played[^1] == paths[2] &&
      model.LastPlaylistTiming is { } first && first.Check == TimeSpan.FromMilliseconds(65) &&
      first.DispatchDelay == TimeSpan.Zero && first.Apply == TimeSpan.Zero,
      "An unrelated Workshop card was reopened, or catalog time counted as late dispatch.");
    checkMs = 0;
    Tick(); Tick();
    Require(fullChecks > baseline && host.Played.SequenceEqual([paths[1], paths[2], paths[3], paths[0]]),
      "A bounded lookup changed the checked loop order.");
    Start(PlaylistMode.Shuffle);
    baseline = fullChecks;
    Tick(); Tick();
    Require(fullChecks == baseline && host.Played.Distinct().Count() == 3, "A lookup redrew the current shuffle.");
    Tick(); Tick();
    Require(fullChecks > baseline && host.Played.Take(4).Distinct().Count() == 4 && host.Played[4] != host.Played[3],
      "Shuffle crossed a boundary without a fresh eligible set.");

    Start(PlaylistMode.Sequential);
    baseline = fullChecks;
    Pump(model.ThumbnailsReady);
    var away = paths[1] + ".offline";
    File.Move(paths[1], away);
    try
    {
      Tick();
      Require(fullChecks > baseline && host.Played.SequenceEqual([paths[0], paths[2]]),
        "A missing head was consumed without reopening the group.");
    }
    finally { File.Move(away, paths[1]); }
    Tick(); Tick();
    Require(!model.PlaylistRunning && host.Played.SequenceEqual([paths[0], paths[2], paths[3]]),
      "A repaired but already skipped member rewound the sequence.");

    Start(PlaylistMode.Loop);
    host.WindowPending = true;
    Tick();
    baseline = fullChecks;
    host.WindowPending = false;
    Tick(3);
    Require(fullChecks > baseline && host.Played.SequenceEqual(paths.Take(2)) && model.LastPlaylistTiming is { } retry &&
      retry.Retry == TimeSpan.FromSeconds(3) && retry.DispatchDelay == TimeSpan.Zero && host.MaxConcurrent == 1,
      "Window retry skipped a member, bypassed validation or changed the original deadline.");
    Pump(model.ThumbnailsReady);
  }

  private static void CheckVideoFailures(RuntimeProvisioner runtime, string root, List<string> report)
  {
    string[] ids = ["A", "B", "C", "D"];
    var failed = new HashSet<string>(["D"], StringComparer.OrdinalIgnoreCase);
    var shuffle = new PlaylistOrder(PlaylistMode.Shuffle, null, new Random(19));
    shuffle.Resume("D", ["C", "A", "B"]);
    Require(shuffle.NextAfterFailure(ids, failed, "C") == "A" && shuffle.Next(ids) == "B" && shuffle.Next(ids) == "C",
      "A failed shuffle start replayed the still-visible item or permanently dropped it.");
    foreach (var mode in new[] { PlaylistMode.Loop, PlaylistMode.Shuffle })
    {
      var order = new PlaylistOrder(mode, null, new Random(19));
      order.Resume("D", []);
      var first = order.NextAfterFailure(ids, failed, "C");
      Require(first is "A" or "B" && order.RemainingKeys.Contains("D") && order.RemainingKeys.Length == 3,
        "A failed last candidate was excluded for an entire extra lap.");
    }
    report.Add("PASS new lap retains a rejected final video and never replays the still-visible shuffle item first");
    var library = Directory.CreateDirectory(Path.Combine(root, "videos")).FullName;
    var paths = "ABCD".Select(letter => Path.Combine(library, letter + ".mp4")).ToArray();
    WallpaperVideoEncoder.EncodeFixture(paths[0], 320, 180,
      Enumerable.Repeat(Enumerable.Repeat((byte)190, 320 * 180 * 4).ToArray(), 12).ToArray());
    foreach (var copy in paths.Skip(1)) File.Copy(paths[0], copy);
    var store = new SettingsStore(Path.Combine(root, "video-settings.json"));
    store.Save(new AppSettings { LibraryPath = library });
    var host = new FixtureHost();
    var clock = new FixtureClock();
    Task<ProcessResult> Execute(string _, IReadOnlyList<string> args, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      var list = args.ToList();
      object response = list[list.IndexOf("-Action") + 1] switch
      {
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fixture-client.exe") } },
        "SetWallpaper" => new { themeId = "fixture", name = "Video", mediaType = "video", mediaPath = list[list.IndexOf("-Path") + 1] },
        "Pause" => new { paused = true },
        var action => throw new InvalidOperationException("Unexpected video test action: " + action)
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(response), ""));
    }
    using var service = new DreamSkinService(runtime, Execute, host, Path.Combine(root, "video-native"), () => true);
    var catalog = new WallpaperCatalog();
    var scans = 0;
    using var model = new ManagerViewModel(service, store, false, loadLibrary: (path, query, token) =>
    {
      Interlocked.Increment(ref scans);
      return catalog.LoadAsync(path, query, token);
    });
    model.PlaylistClock = clock;
    Pump(model.InitializeAsync());
    model.SortOrder = LibrarySortOrder.Name;
    model.PreviewPlaybackGroupId = WallpaperLibraryState.AllGroupId;
    Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady); Pump(model.ThumbnailsReady);
    void Tick(int seconds = 1) { clock.Advance(seconds); Pump(model.TickPlaylistAsync()); }
    void Begin(PlaylistMode mode)
    {
      model.StopPlaylist();
      host.RejectVideo = null;
      host.Attempted.Clear(); host.Played.Clear();
      model.SelectedWallpaper = model.Wallpapers.Single(c => c.Key == paths[0]);
      model.MediaMode = WallpaperMediaMode.Motion;
      model.PlaylistMode = mode;
      Require(model.CommitPlaylistInterval("30") && model.CanApplyPreview, "Unplayable video fixture.");
      Pump(model.ApplyPreviewAsync());
      Require(host.Played.SequenceEqual(paths.Take(1)), $"Wrong video start for {mode}: {model.PlaylistStatus}, {model.Message}.");
    }
    Begin(PlaylistMode.Shuffle);
    host.RejectVideo = _ => host.Attempted.Count == 2;
    Tick(30);
    Require(model.PlaylistRunning && host.Played.Count == 1 && host.Attempted.Count == 2,
      "One failed video stopped shuffle or started an unbounded retry.");
    Tick(); Tick(30);
    Require(model.PlaylistRunning && host.Attempted.Distinct().Count() == 4 && host.Played.Count == 3 &&
      host.Played.SequenceEqual(host.Attempted.Where((_, index) => index != 1)), "Skipped video rewound the shuffle bag.");
    Tick(30);
    Require(host.Played[^1] != host.Played[^2], "Recovery repeated the visible wallpaper at the next shuffle boundary.");
    report.Add("PASS failed shuffle candidate consumed once, remaining members unique, no boundary repeat");

    Begin(PlaylistMode.Loop);
    host.RejectVideo = p => p == paths[1];
    Tick(30); Tick();
    Require(host.Played.SequenceEqual(new[] { paths[0], paths[2] }), "Loop did not skip only B.");
    host.RejectVideo = null;
    Tick(30); Tick(30); Tick(30);
    Require(host.Played[^1] == paths[1], "A transient decoder failure became a permanent exclusion.");
    host.InterruptVideo(rollback: true);
    model.RefreshStatus(); model.RefreshStatus();
    Pump(model.TogglePauseAsync()); Tick(90);
    Require(model.PlaylistRunning && host.Played[^1] == paths[1] && host.IsPaused, "Recovery ignored manual pause.");
    Pump(model.TogglePauseAsync());
    service.DisplaySession.Update(locked: true); Tick(90);
    Require(host.Played[^1] == paths[1], "Recovery decoded while the session was locked.");
    service.DisplaySession.Update(locked: false); Tick();
    Require(model.PlaylistRunning && host.Played[^1] == paths[2] && host.MaxConcurrent == 1,
      $"Late rollback did not resume once: {model.PlaylistStatus}, {host.Played.Count} commits, {host.Attempted.Count} attempts.");
    report.Add("PASS loop retries next lap, late rollback deduplicated across status, pause and screen lock");

    Begin(PlaylistMode.Sequential);
    host.InterruptVideo(rollback: false);
    Tick(); Tick();
    Require(model.PlaylistRunning && host.Played.SequenceEqual(paths.Take(2)) && !host.IsPaused,
      "Failure without fallback remained stuck in the paused state.");
    host.RejectVideo = _ => true;
    Tick(30); Tick(); Tick();
    Require(!model.PlaylistRunning && host.Attempted.SequenceEqual(paths), "Sequential wrapped or retried its failed tail.");
    Begin(PlaylistMode.Shuffle);
    host.RejectVideo = _ => true;
    host.InterruptVideo(rollback: false);
    for (var i = 0; i < 8; i++) Tick();
    Require(!model.PlaylistRunning && host.Attempted.Count == 4 && host.Attempted.Distinct().Count() == 4,
      "All-broken shuffle retried a failed member or stayed alive.");
    Begin(PlaylistMode.RepeatOne);
    host.InterruptVideo(rollback: false); Tick(); Tick();
    Require(!model.PlaylistRunning && host.Attempted.Count == 1, "Repeat-one substituted an unrelated video.");
    report.Add("PASS no-fallback failure resumes, sequential ends, all-broken shuffle bounded, repeat-one never substitutes");

    Begin(PlaylistMode.Loop); Tick(30);
    Pump(model.TogglePauseAsync());
    host.InterruptVideo(rollback: false);
    model.RefreshStatus(); Tick(90);
    Require(host.IsPaused && host.Attempted.Count == 2 && model.PlaylistRunning,
      "A failure without a usable rollback overrode the user's earlier pause.");
    Pump(model.TogglePauseAsync()); Tick();
    Require(host.Played.SequenceEqual(paths.Take(3)), "Explicit resume did not skip the failed paused video.");

    Begin(PlaylistMode.Loop);
    host.RejectVideo = p => p == paths[3];
    model.SelectedWallpaper = model.Wallpapers.Single(c => c.Key == paths[3]);
    Pump(model.ApplyPreviewAsync()); Tick(30);
    Require(host.Attempted.SequenceEqual(new[] { paths[0], paths[3], paths[1] }) &&
      host.Played.SequenceEqual(paths.Take(2)), "Failed explicit start consumed or replaced an old queue.");
    host.RejectVideo = _ => true; Tick(30); model.StopPlaylistManually(); Tick(30);
    Require(!model.PlaylistRunning && host.Attempted.Count == 4, "Stop resurrected a failed queue.");
    report.Add("PASS failed explicit start keeps old cursor, manual Stop cancels recovery");
    foreach (var entry in model.PlaylistEntries.Skip(2)) entry.Included = false;
    foreach (var mode in new[] { PlaylistMode.Loop, PlaylistMode.ReverseLoop, PlaylistMode.Shuffle })
    {
      Begin(mode);
      host.RejectVideo = _ => true;
      Tick(30); Tick(29);
      Require(model.PlaylistRunning && host.Played.Count == 1 && host.Attempted.Count == 2 &&
        model.ActivePlaylistRemaining == TimeSpan.FromSeconds(1) && !model.WallpaperHasError,
        "A two-card playlist stopped or retried without waiting for the current interval.");
      host.RejectVideo = null;
      Tick(); Tick(30);
      Require(host.Played.SequenceEqual(new[] { paths[0], paths[1], paths[0] }), "Two-card playlist lost its retry or cursor.");
    }
    report.Add("PASS two-card loop and shuffle keep the good video, wait a full interval, retry and continue");
    foreach (var mode in new[] { PlaylistMode.Loop, PlaylistMode.ReverseLoop, PlaylistMode.Shuffle })
    {
      Begin(mode); Tick(30);
      host.InterruptVideo(rollback: true);
      model.RefreshStatus(); model.RefreshStatus(); Tick(29);
      Require(!model.WallpaperHasError && model.ActivePlaybackSummary.Contains("当前播放") &&
        model.ActivePlaybackSummary.Contains(service.ActiveSelection!.Name),
        "The restored video still displayed a stale runtime error or stale queue label.");
      Require(model.PlaylistRunning && host.Attempted.Count == 2 && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(1) &&
        model.Wallpapers.Single(card => card.IsCurrent).Key == paths[0] && service.ActiveSelection?.Path == paths[0],
        $"{mode} failed to hold A after B broke mid-playback: {model.PlaylistStatus}.");
      host.RejectVideo = _ => true;
      Tick(); Tick(29);
      Require(model.PlaylistRunning && host.Attempted.Count == 3 && host.Played.Count == 2 &&
        model.ActivePlaylistRemaining == TimeSpan.FromSeconds(1), "A failed retry must wait another full interval.");
      host.RejectVideo = null;
      Tick(); Tick(30);
      Require(host.Played.SequenceEqual(new[] { paths[0], paths[1], paths[1], paths[0] }),
        "The recovered two-card queue did not continue past its retry.");
      host.InterruptVideo(rollback: true);
      Tick(); Pump(model.TogglePauseAsync()); Tick(90);
      Require(model.PlaylistRunning && host.IsPaused && host.Attempted.Count == 5, "A retry ignored a manual pause.");
      Pump(model.TogglePauseAsync());
      model.StopPlaylistManually(); Tick(90);
      Require(!model.PlaylistRunning && host.Attempted.Count == 5, "Stop did not cancel a late retry.");
    }
    report.Add("PASS late two-card rollback retains the visible item, deduplicates events, retries once per interval and respects pause/stop");

    Begin(PlaylistMode.RepeatOne);
    var before = scans;
    for (var cycle = 0; cycle < 10; cycle++) Tick(30);
    Require(scans == before && model.PlaylistRunning && host.Played.Count == 1,
      $"Ten stable single-video intervals loaded the catalog {scans - before} times.");
    Tick(600);
    Require(scans == before + 1 && host.Played.Count == 1, "Periodic availability check stopped or restarted the healthy decoder.");
    model.SelectedWallpaper = model.Wallpapers.Single(card => card.Key == paths[1]);
    Pump(model.ApplyPreviewAsync());
    Require(host.Played.SequenceEqual(paths.Take(2)) && scans > before + 1,
      "A manual Apply reused the prior repeat shortcut instead of validating the selected start.");
    Begin(PlaylistMode.RepeatOne);
    before = scans;
    Pump(model.ThumbnailsReady);
    var replacement = Path.Combine(root, "replacement.mp4");
    WallpaperVideoEncoder.EncodeFixture(replacement, 320, 180,
      Enumerable.Repeat(Enumerable.Repeat((byte)80, 320 * 180 * 4).ToArray(), 12).ToArray());
    File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(paths[0]).AddMinutes(2));
    File.Move(replacement, paths[0], overwrite: true);
    Tick(30);
    Require(scans == before + 1 && host.Played.SequenceEqual(new[] { paths[0], paths[0] }),
      "A same-path source change did not revalidate and reload the selected wallpaper.");
    Tick(30);
    Require(scans == before + 1 && host.Played.Count == 2, "The reloaded wallpaper did not return to low-I/O repeat.");
    Pump(model.ThumbnailsReady);
    var away = paths[0] + ".offline";
    File.Move(paths[0], away);
    try
    {
      Tick(30);
      Require(scans == before + 2 && !model.PlaylistRunning && host.Played.Count == 2,
        "Missing repeat source failed to stop or was silently replaced.");
    }
    finally { File.Move(away, paths[0]); }
    report.Add("PASS ten 30-second intervals without full scans, periodic validation, source replacement and disconnect");

    var firstCard = model.Wallpapers.Single(c => c.Key == paths[0]);
    Pump(model.CreateGroupAsync("单项复查", firstCard));
    var single = model.Groups.Single(g => g.Name == "单项复查");
    model.PreviewPlaybackGroupId = single.Id;
    Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady); Pump(model.ThumbnailsReady);
    Begin(PlaylistMode.Loop);
    before = scans;
    Tick(30);
    Require(scans == before && host.Played.Count == 1, "A one-member loop rescanned an unchanged library.");
    Pump(model.RemoveFromGroupAsync(firstCard, single));
    Pump(model.PlaylistListingReady); Pump(model.ThumbnailsReady);
    before = scans;
    Tick(30);
    Require(scans == before + 1 && !model.PlaylistRunning && host.Played.Count == 1,
      "Removing the only member did not invalidate the repeat check.");
    report.Add("PASS singleton rotation observes group removal even when the video still exists");
  }
  private static void Require(bool value, string why)
  {
    if (!value) throw new InvalidOperationException("Playback order: " + why);
  }
}
