using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerA15PlaylistSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a15-playlist-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var previous = SynchronizationContext.Current;
    var report = new List<string>();
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      var library = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
      var paths = new[] { "A", "B", "C" }.Select(name => Path.Combine(library, name + ".png")).ToArray();
      for (var i = 0; i < paths.Length; i++)
      {
        WriteImage(paths[i], i);
        File.SetLastWriteTimeUtc(paths[i], new DateTime(2025, 1, 10 - i, 12, 0, 0, DateTimeKind.Utc));
      }
      var store = new SettingsStore(Path.Combine(root, "settings.json"));
      var settings = new AppSettings { LibraryPath = library };
      var first = WallpaperLibraryState.CreateGroup(settings, "雪原");
      var second = WallpaperLibraryState.CreateGroup(settings, "海滨");
      first.WallpaperKeys.AddRange(paths.Take(2)); second.WallpaperKeys.Add(paths[2]);
      settings.GroupPlaylists[first.Id] = new() { Mode = PlaylistMode.RepeatOne, IntervalSeconds = 90 };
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
      var restartRoot = Directory.CreateDirectory(Path.Combine(root, "restart")).FullName;
      var restartStore = new SettingsStore(Path.Combine(restartRoot, "settings.json"));
      var baseline = store.Load();
      baseline.GroupPlaylists[first.Id].Durations = new() { [paths[1]] = 75 };
      restartStore.Save(baseline);
      var restartHost = new FixtureHost();
      CheckPlaylistMemory(() => new ManagerViewModel(
        new DreamSkinService(runtime, Execute, restartHost, Path.Combine(restartRoot, "native"), () => true),
        new SettingsStore(restartStore.SettingsPath), false), first.Id, second.Id);
      Check(restartHost.Played.Count == 0 && restartStore.Load().GroupPlaylists[first.Id].HasSameOptions(baseline.GroupPlaylists[first.Id]),
        "Editing or restarting committed timing, membership or playback without Apply.");
      report.Add("PASS restart remembers pinned group and last valid timings only, without playback, member changes or stale deletions");
      using var model = new ManagerViewModel(new DreamSkinService(runtime, Execute, host, Path.Combine(root, "native"), () => true), store, false);
      model.PlaylistClock = clock;
      Pump(model.InitializeAsync());
      using var window = new ManagerWindow(model, enableTray: false, previewCacheRoot: Path.Combine(root, "preview"));
      var view = window.RootView; window.Content = null; view.DataContext = model;
      using var visual = new OffscreenSource(view);
      window.SetAdvancedOpen(true); window.SetPlaylistOpen(true);
      void SelectGroup(string id)
      {
        model.SelectedGroup = model.Groups.Single(group => group.Id == id);
        Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady); Drain();
      }
      void Press(Controls.Button button)
      {
        Drain(); Check(button.IsEnabled, "Disabled Apply button: " + button.Name);
        Click(button); Pump(model.TickPlaylistAsync());
        WaitForApply();
      }
      void WaitForApply()
      {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (model.IsApplying && timeout.Elapsed < TimeSpan.FromSeconds(20)) { Drain(); Thread.Sleep(2); }
        Check(!model.IsApplying, "A wallpaper Apply did not complete."); Drain();
      }
      AppSettings Saved() => new SettingsStore(store.SettingsPath).Load();
      SelectGroup(first.Id);
      Check(model.PlaylistMode == PlaylistMode.RepeatOne && model.PlaylistIntervalText == "90 秒" && !model.HasPlaylistChanges,
        "A14 group options did not open as the last applied choices.");
      model.PlaylistMode = PlaylistMode.Loop;
      model.CommitPlaylistInterval("30"); model.CommitMemberInterval(model.PlaylistEntries[1], "60");
      SelectGroup(second.Id); model.PlaylistMode = PlaylistMode.RepeatOne; model.CommitPlaylistInterval("45");
      SelectGroup(first.Id);
      Check(model.HasPlaylistChanges && model.PlaylistMode == PlaylistMode.Loop && model.PlaylistIntervalText == "30 秒" &&
        !model.PlaylistRunning && host.Played.Count == 0 && Saved().GroupPlaylists[first.Id].IntervalSeconds == 90 &&
        !Saved().GroupPlaylists.ContainsKey(second.Id), "Opening, editing or browsing applied or persisted a group draft.");
      var panel = window.PlaylistPanel;
      panel.IntervalEditor.SetCurrentValue(Controls.TextBox.TextProperty, "29 秒");
      Drain();
      Check(!panel.PlayButton.IsEnabled && host.Played.Count == 0 && !model.PlaylistRunning &&
        model.PlaylistStatus.Contains("30 秒"), "Invalid input started playback.");
      panel.IntervalEditor.SetCurrentValue(Controls.TextBox.TextProperty, "30 秒");
      Press(panel.PlayButton);
      var applied = Saved().GroupPlaylists[first.Id];
      Check(model.PlaylistRunning && host.Played.SequenceEqual(paths.Take(1)) && !model.HasPlaylistChanges &&
        applied.Mode == PlaylistMode.Loop && applied.IntervalSeconds == 30 && applied.Durations![paths[1]] == 60,
        $"Regular Apply: running={model.PlaylistRunning}, plays={host.Played.Count}, pending={model.HasPlaylistChanges}, " +
        $"mode={applied.Mode}, groupSeconds={applied.IntervalSeconds}, memberSeconds={applied.Durations?.GetValueOrDefault(paths[1])}, status={model.PlaylistStatus}.");
      Check(model.HasAnyPlaylistChanges, "Applying one group hid another group's unpublished draft.");
      report.Add("PASS A14 migration, independent group drafts, validation and explicit playlist Apply");

      model.PlaylistEntries[1].Included = false; model.PlaylistMode = PlaylistMode.RepeatOne; model.CommitPlaylistInterval("90");
      SelectGroup(second.Id);
      window.SetPlaylistOpen(false); clock.Advance(30); Pump(model.TickPlaylistAsync());
      Check(host.Played.SequenceEqual(paths.Take(2)), "Editing another plan or closing the drawer interrupted the committed members.");
      clock.Advance(59); Pump(model.TickPlaylistAsync());
      Check(host.Played.Count == 2, "Draft duration changed the running item's deadline.");
      clock.Advance(1); Pump(model.TickPlaylistAsync());
      Check(host.Played.Count == 3 && host.Played[^1] == paths[0], "Running traversal read an unapplied mode or membership.");
      window.SetPlaylistOpen(true); Pump(model.PlaylistListingReady);
      window.SetExpandedPreview(true);
      host.Fail = true; Press(panel.PlayButton); host.Fail = false;
      Check(model.PlaylistRunning && model.HasPlaylistChanges && model.PlaylistStatus.Contains("fixture failure") &&
        !Saved().GroupPlaylists.ContainsKey(second.Id), "A failed replacement discarded the previous plan, saved bad choices or lost the retry.");
      clock.Advance(30); Pump(model.TickPlaylistAsync());
      Check(host.Played.Count == 4 && host.Played[^1] == paths[1], "A failed Apply interrupted the preceding schedule.");
      report.Add("PASS running members, order and individual time survive editing, switching groups, closing and a failed expanded-preview Apply");

      host.Hold(); Click(panel.PlayButton); Pump(host.Entered);
      Check(!model.CanApply && !model.CanApplyPlaylist && model.CanEditPlaylist, "A pending native Apply locked the editors or allowed double submission.");
      model.CommitPlaylistInterval("75"); host.Release(); Pump(model.TickPlaylistAsync());
      Check(model.PlaylistRunning && host.Played[^1] == paths[2] && Saved().GroupPlaylists[second.Id].IntervalSeconds == 45 &&
        model.HasPlaylistChanges && model.PlaylistIntervalText == "75 秒", "Edits during Apply changed the captured plan or were lost on completion.");
      var count = host.Played.Count;
      clock.Advance(44); Pump(model.TickPlaylistAsync());
      Check(host.Played.Count == count && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(1), "New plan advanced early.");
      clock.Advance(1); Pump(model.TickPlaylistAsync());
      Check(host.Played.Count == count && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(45),
        "Single-member loop restarted the stream or replaced the submitted time.");
      Press(panel.PlayButton);
      Check(Saved().GroupPlaylists[second.Id].IntervalSeconds == 75 && !model.HasPlaylistChanges, "Expanded preview did not commit the latest draft.");
      SelectGroup(first.Id);
      Check(model.HasPlaylistChanges && model.PlaylistMode == PlaylistMode.RepeatOne && !model.PlaylistEntries[1].Included,
        "Returning to another group lost its unapplied draft.");
      Click(panel.StopPlaybackButton);
      count = host.Played.Count; clock.Advance(300); Pump(model.TickPlaylistAsync());
      Check(host.Played.Count == count && !model.PlaylistRunning && Saved().GroupPlaylists[first.Id].Mode == PlaylistMode.Loop,
        "Stop changed saved settings or continued applying.");
      window.SetPlaylistOpen(false);
      model.SelectedWallpaper = model.Wallpapers.Single(row => row.Item.Path == paths[1]); model.Brightness = 12;
      Press(window.ExpandedApplyButton);
      Check(!model.PlaylistRunning && host.Played.Count == count + 1 && host.Played[^1] == paths[1] && host.Presentation.Brightness == 12,
        "Closing the group editor did not return to ordinary single-wallpaper Apply.");
      report.Add("PASS drawer Apply, failed-job retry, in-flight edits, explicit Stop, persisted time and ordinary single-wallpaper Apply");

      window.SetExpandedPreview(false); window.SetPlaylistOpen(true); Pump(model.PlaylistListingReady); Drain();
      Check(window.ApplyButton.Content as string == "应用壁纸" && window.ExpandedApplyButton.Content as string == "应用壁纸" &&
        panel.PlayButton.Content as string == "播放勾选项", "Preview and schedule commands are ambiguous.");
      model.PlaylistDetail = model.PlaylistEntries[1];
      model.CommitMemberInterval(model.PlaylistDetail, "120");
      panel.IntervalEditor.SetCurrentValue(Controls.TextBox.TextProperty, "29 秒");
      Check(panel.HasPendingTextEdit && model.HasAnyPlaylistChanges, "Pending schedule edits were not protected from updates.");
      Press(panel.DiscardDraftButton); Drain();
      Check(!model.HasAnyPlaylistChanges && !panel.HasPendingTextEdit && model.PlaylistMode == PlaylistMode.Loop &&
        model.PlaylistIntervalText == "30 秒" && model.PlaylistDetailInterval == "1 分钟" && model.PlaylistEntries.All(row => row.Included),
        "Discard did not restore interval, mode, overrides and membership.");
      model.CommitPlaylistInterval("44"); SelectGroup(second.Id); model.CommitPlaylistInterval("42");
      Press(panel.DiscardDraftButton);
      Check(model.HasAnyPlaylistChanges && !model.HasPlaylistChanges && model.PlaylistIntervalText == "75 秒",
        "Discard crossed group boundaries or lost another group's update guard.");
      SelectGroup(first.Id); Check(model.PlaylistIntervalText == "44 秒", "Switching groups lost a draft.");
      Press(panel.DiscardDraftButton); Check(!model.HasAnyPlaylistChanges, "An empty draft incorrectly blocked updates.");
      report.Add("PASS invalid text guard and restoring one group without losing another group's draft");

      var profiles = Path.Combine(root, "native", "wallpaper-presentations.json");
      WallpaperPresentation? SavedFor(int index) => new WallpaperPresentationProfiles(profiles).Load().GetValueOrDefault(paths[index]);
      model.SelectedWallpaper = model.Wallpapers.Single(row => row.Item.Path == paths[0]);
      model.Brightness = 32; model.RevealPercent = 66;
      var preview = model.DraftPresentation;
      count = host.Played.Count;
      Press(panel.PlayButton);
      Check(model.IsPlaylistChoicePending && model.HasAnyPlaylistChanges && !model.PlaylistRunning && SavedFor(0) is null &&
        host.Played.Count == count && panel.UseSavedButton.Content as string == "用默认参数", "A draft was silently used or ignored.");
      CheckChoiceLayout(view, panel);
      Click(panel.CancelChoiceButton); Drain();
      Check(!model.IsPlaylistChoicePending && !model.HasAnyPlaylistChanges && model.DraftPresentation == preview &&
        host.Played.Count == count, "Cancelling changed playback or lost the wallpaper draft.");
      Press(panel.PlayButton); host.Fail = true; Press(panel.UsePreviewButton); host.Fail = false;
      Check(!model.PlaylistRunning && SavedFor(0) is null && model.DraftPresentation == preview && host.Played.Count == count,
        "Failed playback committed the draft before the host accepted it.");
      Press(panel.PlayButton); model.UndoSettings();
      Check(!model.IsPlaylistChoicePending && model.RevealPercent != 66, "Undo left a stale playlist prompt.");
      model.RedoSettings(); Press(panel.PlayButton); Press(panel.UseSavedButton);
      Check(model.PlaylistRunning && host.Played[^1] == paths[0] && host.Presentation == WallpaperPresentation.Default &&
        SavedFor(0) is null && model.DraftPresentation == preview && model.CanUndo, "Using defaults applied or discarded a draft.");
      Press(window.ApplyButton);
      Check(!model.PlaylistRunning && host.Presentation == preview && SavedFor(0) == preview && model.CanUndo,
        "With the group panel open, regular preview Apply failed to take over with exactly the visible draft.");
      model.Brightness = 24; model.SaveParametersOnApply = false;
      Press(panel.PlayButton);
      Check(panel.UseSavedButton.Content as string == "用已存参数" && model.PlaylistPreviewHint.Contains("关闭"),
        "Saved profile or session-only warning missing.");
      host.Hold(); Click(panel.UsePreviewButton); Pump(host.Entered);
      model.Brightness = 25; model.SaveParametersOnApply = true; host.Release(); Pump(model.TickPlaylistAsync());
      Check(model.PlaylistRunning && host.Presentation.Brightness == 24 && SavedFor(0) == preview && model.Brightness == 25,
        "In-flight settings changed the submitted preview or enabled a write after opt-out.");
      Press(panel.PlayButton); Press(panel.UseSavedButton);
      Check(host.Presentation == preview && model.Brightness == 25, "An explicit saved-profile choice used the new preview.");
      model.SelectedWallpaper = model.Wallpapers.Single(row => row.Item.Path == paths[1]); model.Brightness = 14;
      Press(panel.PlayButton); Press(panel.UsePreviewButton);
      Check(host.Played[^1] == paths[1] && host.Presentation.Brightness == 14 && SavedFor(0) == preview && SavedFor(1)?.Brightness == 14,
        "Group acceptance did not start with the selected member and save only its preview.");
      count = host.Played.Count;
      clock.Advance(59); Pump(model.TickPlaylistAsync());
      Check(host.Played.Count == count, "Selected start lost the member duration.");
      clock.Advance(1); Pump(model.TickPlaylistAsync());
      Check(host.Played.Count == count + 1 && host.Played[^1] == paths[0] && host.Presentation == preview,
        "Loop did not wrap after the selected end member.");
      clock.Advance(30); Pump(model.TickPlaylistAsync());
      Check(host.Played[^1] == paths[1] && host.Presentation.Brightness == 14 && SavedFor(1)?.Brightness == 14,
        "The selected member did not play with its submitted preview.");
      report.Add("PASS explicit default / saved / preview choices, undo, cancellation, immediate per-member save and opt-out");

      window.SetExpandedPreview(true); Drain();
      model.SelectedWallpaper = model.Wallpapers.Single(row => row.Item.Path == paths[0]);
      count = host.Played.Count;
      clock.Advance(17); host.Hold(); Click(window.ExpandedApplyButton); Pump(host.Entered);
      clock.Advance(80); Pump(model.TickPlaylistAsync());
      host.Fail = true; host.Release();
      WaitForApply(); host.Fail = false;
      Check(model.ApplyState == WallpaperApplyState.Failed && model.PlaylistRunning && host.Played.Count == count &&
        SavedFor(0) == preview, "Failed single-wallpaper Apply stopped playback or saved the draft.");
      clock.Advance(42); Pump(model.TickPlaylistAsync()); Check(host.Played.Count == count, "Failed manual Apply consumed the prior interval.");
      clock.Advance(1); Pump(model.TickPlaylistAsync());
      count++;
      Check(host.Played.Count == count && host.Played[^1] == paths[0] && host.Presentation == preview,
        "Failed manual Apply restarted or skipped the preceding schedule.");
      clock.Advance(12); host.Hold(); var pendingManual = model.ApplyAsync(); Pump(host.Entered);
      Pump(model.TogglePauseAsync()); Pump(pendingManual);
      clock.Advance(75); Pump(model.TickPlaylistAsync());
      Check(model.PlaylistRunning && model.IsPaused && host.Played.Count == count, "Pause during takeover dropped the schedule.");
      Pump(model.TogglePauseAsync()); Pump(model.TickPlaylistAsync());
      clock.Advance(17); Pump(model.TickPlaylistAsync()); Check(host.Played.Count == count, "A cancelled takeover consumed paused time.");
      clock.Advance(1); Pump(model.TickPlaylistAsync());
      count++;
      Check(host.Played.Count == count && host.Played[^1] == paths[1], "Cancellation lost the exact remaining interval.");
      Press(window.ExpandedApplyButton);
      Check(!model.PlaylistRunning && host.Played[^1] == paths[0] && host.Presentation.Brightness == 25 && SavedFor(0)?.Brightness == 25,
        "Expanded preview applied the schedule instead of the selected single wallpaper.");
      Press(panel.PlayButton); host.Hold(); pendingManual = model.ApplyAsync(); Pump(host.Entered);
      Pump(model.RestoreAsync()); Pump(pendingManual);
      count = host.Played.Count; clock.Advance(90); Pump(model.TickPlaylistAsync());
      Check(!model.PlaylistRunning && host.Played.Count == count && !host.IsActive && host.MaxConcurrent == 1,
        "Restoring while a manual takeover was in flight revived a cancelled schedule.");
      report.Add("PASS failed and cancelled single-wallpaper takeovers retain the exact remaining time, Restore explicitly stops");
      // Exercise the real preview bindings, with the full playlist drawer closed.
      window.SetExpandedPreview(false); window.SetPlaylistOpen(false); window.SetAdvancedOpen(false);
      SelectGroup(second.Id); model.SelectedWallpaper = null;
      void Choose(string group)
      {
        window.QuickGroupSelector.SetCurrentValue(Controls.Primitives.Selector.SelectedValueProperty, group);
        Drain();
        if (!model.CanSelectLibraryItems) Pump(model.ReloadLibraryAsync());
        Pump(model.PlaylistListingReady); Drain();
        Check(model.PreviewPlaybackGroupId == group, "The preview did not bind the group selection.");
      }
      void Order(PlaylistMode mode)
      {
        window.QuickOrderSelector.SetCurrentValue(Controls.Primitives.Selector.SelectedValueProperty, mode); Drain();
        Check(model.PlaylistMode == mode, "The preview did not bind the playback mode.");
      }
      void Advance(int seconds) { clock.Advance(seconds); Pump(model.TickPlaylistAsync()); Drain(); }
      var intervals = window.QuickIntervals;
      void Enter(Controls.TextBox box, string value)
      {
        box.SetCurrentValue(Controls.TextBox.TextProperty, value); Drain();
      }
      count = host.Played.Count;
      Check(window.QuickGroupSelector.Items.Count == model.Groups.Count + 1 && !model.UsePreviewGroup &&
        !window.ApplyButton.IsEnabled, "The single-wallpaper default or group selector was unavailable.");
      Choose(first.Id);
      Check(model.SelectedGroup?.Id == first.Id && model.PlaylistEntries.Count == 2 &&
        window.ApplyButton.Content as string == "应用播放",
        "The preview group did not move both selectors to the same library group.");
      PlaybackOrderChoice[] choices = [
        new(PlaylistMode.Shuffle, "随机播放"), new(PlaylistMode.Loop, "顺序播放"),
        new(PlaylistMode.ReverseLoop, "倒序播放"), new(PlaylistMode.RepeatOne, "单个循环"),
        new(PlaylistMode.Sequential, "顺序播放一次"), new(PlaylistMode.ReverseOnce, "倒序播放一次")
      ];
      Check(window.QuickOrderSelector.Items.Cast<PlaybackOrderChoice>().SequenceEqual(choices) &&
        panel.ModeSelector.Items.Cast<PlaybackOrderChoice>().SequenceEqual(choices),
        "Preview and group playback must offer the same six modes in display order.");
      model.SelectPlaylistMembers(true);
      model.CommitPlaylistInterval("120");
      model.CommitMemberInterval(model.PlaylistEntries[0], "");
      model.CommitMemberInterval(model.PlaylistEntries[1], "60");
      Order(PlaylistMode.Loop);
      Enter(intervals.IntervalEditor, "29");
      Check(model.HasIntervalError && !window.ApplyButton.IsEnabled && !panel.PlayButton.IsEnabled,
        "An undersized interval was applicable.");
      Enter(intervals.IntervalEditor, "");
      Check(!model.CanApplyPreview && panel.IntervalEditor.Text.Length == 0, "Blank interval accepted or not shared.");
      Enter(intervals.IntervalEditor, "604801");
      Check(!model.CanApplyPreview, "An interval longer than a week was applicable.");
      Enter(intervals.IntervalEditor, "7 天");
      Check(model.CanApplyPreview && panel.IntervalEditor.Text == "7 天",
        "A boundary time or shared field was unavailable.");
      window.SetAdvancedOpen(true); window.SetPlaylistOpen(true); Pump(model.PlaylistListingReady); Drain();
      Order(PlaylistMode.ReverseLoop);
      Check(panel.ModeSelector.SelectedValue is PlaylistMode.ReverseLoop, "Group selector lost the reverse loop draft.");
      panel.ModeSelector.SetCurrentValue(Controls.Primitives.Selector.SelectedValueProperty, PlaylistMode.ReverseOnce); Drain();
      Check(window.QuickOrderSelector.SelectedValue is PlaylistMode.ReverseOnce && host.Played.Count == count,
        "Reverse once was not shared with preview, or changing the draft started playback.");
      Order(PlaylistMode.Loop);
      Enter(panel.IntervalEditor, "30 秒");
      Check(intervals.IntervalEditor.Text == "30 秒" && host.Played.Count == count &&
        Saved().GroupPlaylists[first.Id].LoopIntervalSeconds is null, "A draft started playback, persisted or failed to synchronize.");
      CheckQuickLayout(view, window, 1720, 980);
      window.SetPlaylistOpen(false); window.SetAdvancedOpen(false); Drain();
      CheckQuickLayout(view, window, 1260, 920);
      Press(window.ApplyButton);
      applied = Saved().GroupPlaylists[first.Id];
      Check(host.Played.Count == ++count && host.Played[^1] == paths[0] && applied.IntervalSeconds == 30 &&
        applied.LoopIntervalSeconds is null && applied.ShuffleIntervalSeconds is null && !model.IsPlaylistChoicePending,
        "One click with no selected card did not start the configured group.");
      Order(PlaylistMode.Shuffle);
      Check(intervals.IntervalEditor.Text == "30 秒" && model.ActivePlaybackSummary.Contains("顺序播放 ·") &&
        model.PreviewGroupSummary.Contains("待应用"), "An edit changed the running mode or lost the shared duration.");
      Enter(intervals.IntervalEditor, "45 秒");
      Advance(29); Check(host.Played.Count == count, "Loop advanced early.");
      Advance(1); Check(host.Played.Count == ++count && host.Played[^1] == paths[1], "A draft overrode the active loop.");
      Advance(59); Check(host.Played.Count == count, "A per-wallpaper interval was lost.");
      Advance(1); Check(host.Played.Count == ++count && host.Played[^1] == paths[0], "The loop did not wrap.");
      model.CommitMemberInterval(model.PlaylistEntries[1], "");
      host.Fail = true; Press(window.ApplyButton); host.Fail = false;
      Check(model.PlaylistRunning && Saved().GroupPlaylists[first.Id].Mode == PlaylistMode.Loop &&
        host.Played.Count == count, "A failed preview switch replaced the committed plan.");
      Advance(30); Check(host.Played.Count == ++count && host.Played[^1] == paths[1], "Failed switch stopped the original group.");
      Press(window.ApplyButton);
      Check(host.Played.Count == ++count && Saved().GroupPlaylists[first.Id].Mode == PlaylistMode.Shuffle,
        "Preview did not start shuffle.");
      Advance(44); Check(host.Played.Count == count, "Shuffle advanced early.");
      Advance(1); Check(host.Played.Count == ++count && host.Played[^1] != host.Played[^2], "Shuffle missed the newly applied group deadline.");
      report.Add("PASS preview Apply, shared intervals, boundary validation, failed switch recovery, loop, shuffle and per-member timing");

      SelectGroup(first.Id); model.SelectedWallpaper = model.Wallpapers.Single(row => row.Item.Path == paths[0]);
      model.Brightness = 18; Order(PlaylistMode.Loop);
      Check(intervals.IntervalEditor.Text == "45 秒", "Changing back to loop revived an old interval.");
      Enter(intervals.IntervalEditor, "120");
      Press(window.ApplyButton);
      Check(host.Presentation.Brightness == 18 && !model.IsPlaylistChoicePending &&
        Saved().GroupPlaylists[first.Id].IntervalSeconds == 120, "One-click Apply ignored a selected member or the shared interval.");
      count = host.Played.Count;
      Advance(119); Check(host.Played.Count == count, "The shared interval elapsed early.");
      Advance(1); Check(host.Played.Count == ++count, "The group default was not honored.");
      SelectGroup(second.Id);
      Pump(model.RenameGroupAsync(model.Groups.Single(group => group.Id == first.Id), "雪山"));
      Pump(model.PlaylistListingReady); Drain();
      Check((string?)window.QuickGroupSelector.SelectedValue == second.Id && model.PlaylistGroupName == "海滨" &&
        model.SelectedGroup?.Id == second.Id && model.SelectedWallpaper is null && model.ActivePlaybackSummary.Contains("雪山"),
        "Left group did not update the preview or browsing replaced the submitted plan.");
      Pump(model.CreateGroupAsync("空分组")); Drain();
      var empty = model.Groups.Single(group => group.Name == "空分组");
      window.QuickGroupSelector.SetCurrentValue(Controls.Primitives.Selector.SelectedValueProperty, second.Id);
      Choose(empty.Id);
      Check(!window.ApplyButton.IsEnabled && model.PlaylistEntries.Count == 0 && model.PlaylistRunning,
        "An empty group retained stale members or stopped playback.");
      Pump(model.DeleteGroupAsync(empty)); Drain();
      Check(!model.UsePreviewGroup && window.ApplyButton.Content as string == "应用壁纸" && model.PlaylistRunning,
        "Deleting an unrelated preview target did not safely return to single mode.");
      Choose(first.Id);
      Check(window.RemoveButton.Visibility == Wpf.Visibility.Collapsed && window.QuickStopButton.IsEnabled,
        "The preview exposed removal while a group was selected.");
      Click(window.QuickStopButton); Advance(125);
      Check(host.IsActive && !model.PlaylistRunning && host.Played.Count == count && File.Exists(paths[0]) &&
        Saved().GroupPlaylists.ContainsKey(first.Id), "Quick Stop cleared the wallpaper, removed a group or left a timer running.");
      Choose("");
      Check(window.RemoveButton.Visibility == Wpf.Visibility.Visible && window.QuickStopButton.Visibility == Wpf.Visibility.Collapsed,
        "The single-wallpaper controls did not return.");
      report.Add("PASS direct member preview, inherited default, linked selectors, rename, fast switching, empty and deleted groups, safe stop");
      SelectGroup(first.Id); Choose(first.Id);
      model.SelectedWallpaper = model.Wallpapers.Single(row => row.Item.Path == paths[0]);
      model.Brightness = 40;
      model.SelectedWallpaper = model.Wallpapers.Single(row => row.Item.Path == paths[1]);
      model.Brightness = 31;
      host.Hold(); Click(window.ApplyButton); Pump(host.Entered);
      Check(SavedFor(1)?.Brightness == 14, "Direct Apply committed a later member before the host accepted playback.");
      model.Brightness = 32; host.Release(); Pump(model.TickPlaylistAsync()); WaitForApply();
      Check(host.Played[^1] == paths[1] && host.Presentation.Brightness == 31 && SavedFor(0)?.Brightness == 18 &&
        SavedFor(1)?.Brightness == 31 && model.Brightness == 32,
        "Direct Apply did not isolate the submitted member, another member's draft and edits made during Apply.");
      Drain();
      Check(window.ActivePlaybackLabel.Text.Contains("顺序播放 ·") && model.Wallpapers.Single(c => c.IsCurrent).Key == paths[1],
        "Active member badge or active playback label failed to follow the accepted selection.");
      RenderPlaylist(view, new Wpf.Size(1260, 920), "codex-start-at-selection");
      Click(window.QuickStopButton); Drain();
      Check(!model.PlaylistRunning && SavedFor(1)?.Brightness == 31, "Stopping after playing the selected member lost its parameters.");
      report.Add("PASS direct Apply of a later member preserves its snapshot on immediate Stop and leaves other drafts alone");
      // Drive actual controls: group, playback combo, ListBoxItem and Apply.
      // A model-only test cannot catch stale selection during a WPF rebind.
      window.GroupsList.SetCurrentValue(Controls.Primitives.Selector.SelectedItemProperty,
        model.Groups.Single(g => g.Id == WallpaperLibraryState.AllGroupId));
      model.SortOrder = LibrarySortOrder.Name;
      void Reload()
      {
        Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady); Drain();
        Check(model.CanSelectLibraryItems, "The library did not finish rebinding.");
      }
      Reload();
      Check(model.SelectedGroup?.Id == WallpaperLibraryState.AllGroupId &&
        (string?)window.QuickGroupSelector.SelectedValue == WallpaperLibraryState.AllGroupId &&
        model.PlaylistEntries.Select(row => row.Key).SequenceEqual(paths), "All wallpapers did not match the visible order.");
      Enter(intervals.IntervalEditor, "30 秒");
      void Pick(string key)
      {
        CheckQuickLayout(view, window, 1260, 920);
        var card = model.LibraryPageCards.Single(c => c.Key == key);
        var container = (Controls.ListBoxItem)window.WallpaperItems.ItemContainerGenerator.ContainerFromItem(card);
        Check(container is not null && window.WallpaperItems.IsHitTestVisible, "The library card is not interactive.");
        container!.SetCurrentValue(Controls.ListBoxItem.IsSelectedProperty, true);
        Drain();
        Check(ReferenceEquals(window.WallpaperItems.SelectedItem, card) && model.SelectedWallpaper?.Key == key &&
          model.Wallpapers.Single(c => c.IsSelected).Key == key && window.PreviewStartLabel.Text.Contains(card.Name),
          "Picking a thumbnail failed to update the start label and selection.");
      }
      Order(PlaylistMode.Loop);
      Pick(paths[2]);
      var startPosition = host.Played.Count;
      Press(window.ApplyButton);
      Advance(29); Check(host.Played.Skip(startPosition).SequenceEqual(new[] { paths[2] }), "All did not start at selected C.");
      Advance(1); Advance(30); Advance(30);
      Check(host.Played.Skip(startPosition).SequenceEqual(new[] { paths[2], paths[0], paths[1], paths[2] }),
        "All did not loop C A B C in the user's order.");
      Pick(paths[1]); Press(window.ApplyButton);
      Check(host.Played[^1] == paths[1], "A new selection within the active loop was ignored.");
      model.SearchText = "A.png";
      Check(!model.CanApplyPreview && !model.CanApplyPlaylist, "Apply was allowed on stale cards before search completed.");
      Reload();
      Check(model.Wallpapers.Count == 1 && model.PlaylistEntries.Count == paths.Length, "Search replaced the playlist.");
      model.SearchText = ""; Reload();
      Check(model.SelectedWallpaper?.Key == paths[1], "Clearing the search lost the selected start.");
      window.SetExpandedPreview(true); Order(PlaylistMode.Sequential); Press(window.ExpandedApplyButton);
      startPosition = host.Played.Count;
      Advance(30); Advance(30);
      Check(!model.PlaylistRunning && host.Played.Count == startPosition + 1 && host.Played[^2] == paths[1] &&
        host.Played[^1] == paths[2], "Expanded Apply did not play B C then stop.");
      window.SetExpandedPreview(false);
      report.Add("PASS All via group control, actual card selection and both Apply buttons: C A B C, reselect B, search, B C stop");

      window.SetAdvancedOpen(true); window.SetPlaylistOpen(true);
      Pump(model.PlaylistListingReady); Drain();
      var chosen = model.PlaylistEntries.Single(row => row.Key == paths[2]);
      chosen.Included = false;
      panel.MembersList.SetCurrentValue(Controls.Primitives.Selector.SelectedItemProperty, chosen);
      Drain();
      Check(model.SelectedWallpaper?.Key == paths[1] && panel.ChooseStartButton.IsEnabled,
        "Editing a duration stole the previously selected start.");
      Press(panel.ChooseStartButton);
      Check(chosen.Included && model.SelectedWallpaper?.Key == paths[2] && !model.PlaylistRunning,
        "Explicit start did not include and preview a member, or began playback early.");
      Order(PlaylistMode.Shuffle);
      model.Brightness = 29;
      Press(panel.PlayButton);
      Check(model.IsPlaylistChoicePending, "The fixture needs distinct saved and preview parameters.");
      Press(panel.UseSavedButton);
      Check(host.Played[^1] == paths[2] && host.Presentation.Brightness != 29, "Saved shuffle did not start on C.");
      Press(window.ApplyButton);
      Check(host.Played[^1] == paths[2] && host.Presentation.Brightness == 29,
        "Switching from saved to preview parameters was treated as continuing shuffle.");
      host.WindowPending = true;
      startPosition = host.Played.Count;
      Advance(30);
      var deferred = host.Attempted[^1];
      Check(host.Played.Count == startPosition && deferred != paths[2], "Failed to defer the next shuffled member.");
      host.WindowPending = false;
      Press(window.ApplyButton);
      Check(host.Played[^1] == deferred, "Reapplying skipped the deferred member.");
      Advance(30);
      Check(host.Played.TakeLast(3).Order().SequenceEqual(paths), "A deferred shuffle lost a member.");
      Click(window.QuickStopButton);
      window.SetPlaylistOpen(false); window.SetAdvancedOpen(false); Drain();
      report.Add("PASS explicit advanced start, saved vs preview shuffle, retry pending member and complete the same lap");

      // A full catalog refresh must adopt newly added files and timestamps,
      // even if no setting changed and no sort control was touched.
      model.SortOrder = LibrarySortOrder.Newest;
      Reload();
      var added = Path.Combine(library, "new.png");
      WriteImage(added, 2);
      File.SetLastWriteTimeUtc(added, new DateTime(2025, 1, 11, 12, 0, 0, DateTimeKind.Utc));
      Reload();
      Check(model.PlaylistEntries.Select(row => row.Key).SequenceEqual(model.Wallpapers.Select(card => card.Key)) &&
        model.PlaylistEntries[0].Key == added && model.PlaylistEntries[0].Included &&
        Saved().GroupPlaylists[WallpaperLibraryState.AllGroupId].Members is null,
        "Checking all members one by one did not preserve full-group playback for a newly added file.");
      Order(PlaylistMode.Loop); Pick(paths[2]); Press(window.ApplyButton);
      Advance(30);
      Check(host.Played[^2] == paths[2] && host.Played[^1] == added, "Loop used a stale first item after catalog refresh.");
      Click(window.QuickStopButton);
      report.Add("PASS newly added file becomes the first item on the next lap with no settings change");
      Check(!window.IsVisible && new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero, "Fixture created a desktop window.");
      // A final group change schedules thumbnail reads of the same temporary images.
      // Let these readers finish before the fixture removes their directory.
      Pump(model.ThumbnailsReady);
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a15-playlist-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(root).StartsWith("codex-a15-playlist-", StringComparison.Ordinal))
        throw new IOException("Unexpected fixture path.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var file in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(file);
      Directory.Delete(root, recursive: true);
    }
  }
  private static void CheckPlaylistMemory(Func<ManagerViewModel> create, string first, string second)
  {
    ManagerViewModel Open()
    {
      var editor = create();
      Pump(editor.InitializeAsync()); Pump(editor.PlaylistListingReady); Pump(editor.ThumbnailsReady); Drain();
      Check(!editor.PlaylistRunning, "Restoring the preview started a group.");
      return editor;
    }
    using (var editor = Open())
    {
      editor.PreviewPlaybackGroupId = second; Pump(editor.PlaylistListingReady);
      editor.PlaylistMode = PlaylistMode.ReverseOnce;
      Check(editor.CommitPlaylistInterval("41"), "Could not edit the second group's default.");
      editor.PreviewPlaybackGroupId = first; Pump(editor.PlaylistListingReady);
      editor.PlaylistMode = PlaylistMode.Shuffle;
      Check(editor.CommitPlaylistInterval("150") && editor.CommitMemberInterval(editor.PlaylistEntries[1], "100"),
        "Could not edit the first group's default or individual interval.");
      editor.SelectPlaylistMembers(false);
      editor.PlaylistIntervalInput = "55"; editor.PlaylistIntervalInput = "2";
      Check(editor.HasIntervalError, "The partial value unexpectedly passed validation.");
    }
    using (var editor = Open())
    {
      Check(editor.PreviewPlaybackGroupId == first && editor.HasPlaylistChanges && editor.PlaylistMode == PlaylistMode.Shuffle &&
        editor.PlaylistIntervalText == "55 秒" && editor.PlaylistIntervalInput == "55 秒" &&
        !editor.HasIntervalError && editor.PlaylistEntries.Count == 2 && editor.PlaylistEntries.All(row => row.Included),
        "Restart lost valid timing, replayed invalid text or restored uncommitted membership.");
      editor.PlaylistDetail = editor.PlaylistEntries[1];
      Check(editor.PlaylistDetailInterval == "75 秒", "An unapplied individual duration replaced the last saved duration.");
      editor.DiscardPlaylistDraft();
      editor.PreviewPlaybackGroupId = second; Pump(editor.PlaylistListingReady);
      Check(editor.PlaylistMode == PlaylistMode.ReverseOnce && editor.PlaylistIntervalText == "41 秒" &&
        editor.HasPlaylistChanges, "Restart or discard removed a different group's reverse draft.");
      editor.PreviewPlaybackGroupId = "";
    }
    using (var editor = Open())
    {
      Check(!editor.UsePreviewGroup, "An explicit single-wallpaper choice was lost.");
      editor.PreviewPlaybackGroupId = first; Pump(editor.PlaylistListingReady);
      Check(!editor.HasPlaylistChanges && editor.PlaylistMode == PlaylistMode.RepeatOne && editor.PlaylistIntervalText == "90 秒" &&
        editor.PlaylistIntervalInput == "90 秒", "Discarded group timings returned after restart.");
      editor.PreviewPlaybackGroupId = second; Pump(editor.PlaylistListingReady);
      Pump(editor.DeleteGroupAsync(editor.Groups.Single(group => group.Id == second))); Pump(editor.ThumbnailsReady);
    }
    using var final = Open();
    Check(!final.UsePreviewGroup && !final.HasAnyPlaylistChanges && !final.Groups.Any(group => group.Id == second),
      "A deleted group or its timing override survived restart.");
  }
  private static void CheckQuickLayout(Wpf.FrameworkElement view, ManagerWindow window, int width, int height)
  {
    var size = new Wpf.Size(width, height);
    for (var pass = 0; pass < 3; pass++) { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); }
    foreach (var field in new Controls.Control[] { window.QuickGroupSelector, window.QuickOrderSelector,
      window.QuickIntervals.IntervalEditor })
    {
      var bounds = field.TransformToAncestor(view).TransformBounds(new Wpf.Rect(field.RenderSize));
      Check(bounds.Width >= 82 && bounds.Height >= 30 && bounds.Right <= width + 1 && bounds.Bottom <= height + 1,
        $"Quick playback field {field.Name} was clipped at {size}: {bounds}.");
    }
    RenderPlaylist(view, size, "codex-preview-playback");
  }
  private static void CheckChoiceLayout(Wpf.FrameworkElement view, WallpaperPlaylistPanel panel)
  {
    foreach (var size in new[] { new Wpf.Size(820, 680), new Wpf.Size(1040, 680), new Wpf.Size(1580, 800) })
    {
      for (var pass = 0; pass < 3; pass++) { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); }
      foreach (var button in new[] { panel.UsePreviewButton, panel.UseSavedButton, panel.CancelChoiceButton })
      {
        var bounds = button.TransformToAncestor(view).TransformBounds(new Wpf.Rect(button.RenderSize));
        var label = new Controls.TextBlock { Text = button.Content as string, FontSize = button.FontSize,
          FontFamily = button.FontFamily, FontWeight = button.FontWeight };
        label.Measure(new Wpf.Size(double.PositiveInfinity, double.PositiveInfinity));
        Check(bounds.Width >= label.DesiredSize.Width + button.Padding.Left + button.Padding.Right &&
          bounds.Right <= size.Width + 1 && bounds.Bottom <= size.Height + 1 && panel.MembersList.ActualHeight > 60,
          $"Playlist draft choice clipped at {size}, {button.Name}={bounds}.");
      }
      RenderPlaylist(view, size, "codex-a8-playlist-choice");
    }
  }
  private static void Check(bool valid, string issue)
  { if (!valid) throw new InvalidOperationException("A15 playlist: " + issue); }
}
