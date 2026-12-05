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
      for (var i = 0; i < paths.Length; i++) WriteImage(paths[i], i);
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
      Press(window.ApplyButton);
      Check(host.Played.Count == 0 && !model.PlaylistRunning && model.PlaylistStatus.Contains("30 秒"), "Invalid input started playback.");
      panel.IntervalEditor.SetCurrentValue(Controls.TextBox.TextProperty, "30 秒");
      Press(window.ApplyButton);
      var applied = Saved().GroupPlaylists[first.Id];
      Check(model.PlaylistRunning && host.Played.SequenceEqual(paths.Take(1)) && !model.HasPlaylistChanges &&
        applied.Mode == PlaylistMode.Loop && applied.IntervalSeconds == 30 && applied.Durations![paths[1]] == 60,
        $"Regular Apply: running={model.PlaylistRunning}, plays={host.Played.Count}, pending={model.HasPlaylistChanges}, " +
        $"mode={applied.Mode}, groupSeconds={applied.IntervalSeconds}, memberSeconds={applied.Durations?.GetValueOrDefault(paths[1])}, status={model.PlaylistStatus}.");
      report.Add("PASS A14 migration, independent in-memory group drafts, validation and regular preview Apply");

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
      host.Fail = true; Press(window.ExpandedApplyButton); host.Fail = false;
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
      clock.Advance(44); Pump(model.TickPlaylistAsync()); Check(host.Played.Count == count, "New plan advanced early.");
      clock.Advance(1); Pump(model.TickPlaylistAsync()); Check(host.Played.Count == count + 1, "New draft replaced the submitted time.");
      Press(window.ExpandedApplyButton);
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
      Check(!window.IsVisible && new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero, "Fixture created a desktop window.");
      report.Add("PASS drawer Apply, failed-job retry, in-flight edits, explicit Stop, persisted time and ordinary single-wallpaper Apply");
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
  private static void Check(bool valid, string issue)
  { if (!valid) throw new InvalidOperationException("A15 playlist: " + issue); }
}
