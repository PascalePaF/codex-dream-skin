using System.Windows.Threading;
using Wpf = System.Windows;
using Fixture = CodexDreamSkin.Manager.ManagerA11StateSelfTest.Fixture;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerBatchColorSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var parent = Path.GetFullPath(Path.GetTempPath());
    var root = Directory.CreateDirectory(Path.Combine(parent, "codex-batch-color-" + Guid.NewGuid().ToString("N"))).FullName;
    var report = new List<string>();
    var previous = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      CheckColors(runtime, Path.Combine(root, "colors"));
      report.Add("PASS separate colors from light/dark frames, manual edits protected, single and batch undo, retry after locked profile, preview and saved colors on reopen");
      CheckRaces(runtime, Path.Combine(root, "races"));
      report.Add("PASS cancel and deselect leave no partial edits, edits during analysis, missing images, save opt-out, stale review, explicit confirmation");
      CheckSourceChanges(runtime, Path.Combine(root, "files"));
      report.Add("PASS a cancelled file check cannot finish a newer review, deleted and replaced files preserve all saved profiles and undo");
      CheckApplyAndExit(runtime, Path.Combine(root, "apply"), Path.Combine(root, "exit"));
      report.Add("PASS delayed Apply keeps its submitted parameters, later batch drafts survive reopen, exit during progress cancels without partial drafts");
      CheckLibraryEdits(runtime, Path.Combine(root, "library"));
      report.Add("PASS independent full catalog, guarded confirmation, separate saved/draft/preview fields, reveal bounds, undo and reopen");
      CheckLibraryPlayback(runtime, Path.Combine(root, "playback"));
      report.Add("PASS hidden and excluded items, stale source, later edits, current playback and next playlist entry");
      CheckLibraryPlaybackLaps(runtime, Path.Combine(root, "laps"));
      report.Add("PASS direct A-B-A loops merge and undo reveal and colors without leaking drafts or changing the current frame");
      CheckLibraryPages(runtime, Path.Combine(root, "pages"));
      report.Add("PASS second-page selection, full-library cancellation, 100% reveal and reversal of newly created profiles");
      CheckControls(runtime, Path.Combine(root, "controls"));
      report.Add("PASS batch toolbar, inline confirmation, undo, narrow and wide views");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      File.WriteAllLines(Path.Combine(parent, "codex-batch-color-self-test.log"), report);
      Check(Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(parent) &&
        Path.GetFileName(root).StartsWith("codex-batch-color-", StringComparison.Ordinal));
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void CheckColors(RuntimeProvisioner runtime, string root)
  {
    var media = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
    foreach (var (name, tone) in new[] { ("A", 28), ("B", 228) })
    {
      using var image = new System.Drawing.Bitmap(36, 24);
      using var graphics = System.Drawing.Graphics.FromImage(image);
      graphics.Clear(System.Drawing.Color.FromArgb(tone, tone, tone));
      image.Save(Path.Combine(media, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
    }
    WallpaperPresentation afterA, afterB;
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model;
      vm.SelectedWallpaper = f.A; vm.ZoomPercent = 126; vm.RevealPercent = 42; vm.PlaybackSpeed = 1.5;
      Pump(vm.ApplyAsync()); var applied = f.ReadProfiles()[f.A.Key];
      vm.RevealPercent = 64; vm.ZoomPercent = 135; var before = vm.DraftPresentation;
      vm.SelectedWallpaper = f.B; vm.Temperature = 13; vm.PauseOnBattery = true;
      vm.SelectedWallpaper = f.A; vm.MarkWallpaper(f.A, true); vm.MarkWallpaper(f.B, true);
      Pump(vm.BatchAutoColorAsync()); afterA = vm.DraftPresentation;
      Check(vm.SelectedWallpaper == f.A && vm.BatchColorProgress == 2 && !vm.IsBatchColoring && vm.HasBatchColorUndo);
      Check(afterA.Exposure == before.Exposure && afterA.Brightness > 0 && WallpaperColorPresets.WithColors(afterA, before) == before);
      Check(f.Host.Requests == 1 && f.Host.Presentation == applied && f.ReadProfiles()[f.A.Key] == applied);
      vm.UndoSettings(); Check(vm.DraftPresentation == before); vm.RedoSettings(); Check(vm.DraftPresentation == afterA);
      vm.SelectedWallpaper = f.B; afterB = vm.DraftPresentation;
      Check(afterB.Exposure == 0 && afterB.Brightness == 0 && afterB.Highlights < 0 && afterB.PauseOnBattery && afterB.Temperature == 0);
      vm.Exposure = 1.4; vm.UndoBatchColors(); Check(vm.Exposure == 1.4 && !vm.HasBatchColors);
      vm.SelectedWallpaper = f.A; Check(vm.DraftPresentation == before);
      Pump(vm.BatchAutoColorAsync()); Check(vm.DraftPresentation == afterA);
      vm.SelectedWallpaper = f.B;
      Check(vm.Exposure == 1.4 && vm.DraftPresentation == (afterB with { Exposure = 1.4 }));
      afterB = vm.DraftPresentation;
      vm.SelectedWallpaper = f.A;
      vm.RequestColorSave(); Check(vm.IsColorSavePending && !vm.CanReserveUpdate);
      vm.CancelColorSave(); Check(!vm.IsColorSavePending && f.ReadProfiles().Count == 1);
      vm.RequestColorSave();
      using (File.Open(f.ProfilesPath, FileMode.Open, FileAccess.Read, FileShare.None)) Pump(vm.ConfirmColorSaveAsync());
      Check(vm.HasBatchColorUndo && f.ReadProfiles()[f.A.Key] == applied && f.ReadProfiles().Count == 1);
      vm.RequestColorSave(); Pump(vm.ConfirmColorSaveAsync());
      var saved = f.ReadProfiles();
      Check(saved.Count == 2 && saved[f.A.Key] == WallpaperColorPresets.WithColors(applied, afterA));
      Check(saved[f.B.Key].Exposure == 0 && saved[f.B.Key] == WallpaperColorPresets.WithColors(WallpaperPresentation.Default, afterB));
      Check(!vm.HasBatchColors && !vm.IsColorSavePending && f.Host.Requests == 1 && f.Host.Presentation == applied);
    }
    using var reopened = new Fixture(runtime, root); Pump(reopened.Initialize());
    reopened.Model.SelectedWallpaper = reopened.A; Check(reopened.Model.DraftPresentation == afterA);
    reopened.Model.SelectedWallpaper = reopened.B; Check(reopened.Model.DraftPresentation == afterB);
    reopened.Model.SelectedWallpaper = reopened.C; Check(reopened.Model.DraftPresentation == WallpaperPresentation.Default);
  }

  private static void CheckRaces(RuntimeProvisioner runtime, string root)
  {
    WallpaperPresentation saved;
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model;
      vm.SaveParametersOnApply = false; vm.SelectedWallpaper = f.A; vm.Temperature = 31;
      vm.MarkWallpaper(f.A, true); vm.MarkWallpaper(f.B, true);
      void DuringAnalysis(Action change)
      {
        var triggered = false;
        void OnProgress(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
          if (args.PropertyName != nameof(vm.BatchColorProgress) || vm.BatchColorProgress != 1 || triggered) return;
          triggered = true;
          Check(!vm.CanReserveUpdate);
          change();
        }
        vm.PropertyChanged += OnProgress;
        try { Pump(vm.BatchAutoColorAsync()); }
        finally { vm.PropertyChanged -= OnProgress; }
        Check(triggered && !vm.IsBatchColoring);
      }
      DuringAnalysis(vm.CancelBatchColor);
      Check(!vm.HasBatchColors && vm.Temperature == 31);
      DuringAnalysis(() => vm.MarkWallpaper(f.B, false));
      Check(!vm.HasBatchColors && vm.Temperature == 31 && vm.BatchSelectionCount == 1);
      vm.MarkWallpaper(f.B, true);
      DuringAnalysis(() => vm.Temperature = 29);
      Check(vm.HasBatchColors && vm.Temperature == 29 && vm.Message.Contains("跳过"));
      vm.UndoBatchColors(); Check(vm.Temperature == 29);
      vm.MarkWallpaper(f.C, true); File.Delete(f.C.Item.Path);
      Pump(vm.BatchAutoColorAsync());
      Check(vm.Message.Contains("无法读取 1 张") && vm.Temperature == 0 && !File.Exists(f.ProfilesPath));
      vm.RequestColorSave(); vm.Temperature = 32; Pump(vm.ConfirmColorSaveAsync());
      Check(!File.Exists(f.ProfilesPath) && !vm.IsColorSavePending);
      vm.RequestColorSave(); Pump(vm.ConfirmColorSaveAsync());
      Check(f.ReadProfiles().Count == 1 && vm.Temperature == 32 && f.Host.Requests == 0);
      saved = f.ReadProfiles()[f.B.Key];
      Check(saved != WallpaperPresentation.Default);
    }
    using var reopened = new Fixture(runtime, root); Pump(reopened.Initialize());
    reopened.Model.SelectedWallpaper = reopened.A; Check(reopened.Model.DraftPresentation == WallpaperPresentation.Default);
    reopened.Model.SelectedWallpaper = reopened.B; Check(reopened.Model.DraftPresentation == saved);
  }

  private static void CheckSourceChanges(RuntimeProvisioner runtime, string root)
  {
    foreach (var remove in new[] { false, true })
    {
      using var f = new Fixture(runtime, Path.Combine(root, remove ? "removed" : "replaced"));
      Pump(f.Initialize()); var vm = f.Model;
      var a = f.A; var b = f.B;
      vm.SelectedWallpaper = a; vm.Temperature = 17; Pump(vm.ApplyAsync());
      var saved = File.ReadAllBytes(f.ProfilesPath);
      vm.MarkWallpaper(a, true); vm.MarkWallpaper(b, true);
      Pump(vm.BatchAutoColorAsync()); vm.RequestColorSave();
      Check(vm.IsColorSavePending && vm.HasBatchColorUndo);

      var interrupted = false;
      void CancelAndReviewAgain(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
      {
        if (interrupted || args.PropertyName != nameof(vm.ColorSavePrompt)) return;
        interrupted = true;
        vm.CancelColorSave();
        vm.RequestColorSave();
      }
      vm.PropertyChanged += CancelAndReviewAgain;
      try { Pump(vm.ConfirmColorSaveAsync()); }
      finally { vm.PropertyChanged -= CancelAndReviewAgain; }
      Check(interrupted && vm.IsColorSavePending && File.ReadAllBytes(f.ProfilesPath).SequenceEqual(saved));

      if (remove) File.Delete(a.Item.Path);
      else
      {
        using var replacement = new System.Drawing.Bitmap(35, 30);
        replacement.Save(a.Item.Path, System.Drawing.Imaging.ImageFormat.Png);
        File.SetLastWriteTimeUtc(a.Item.Path, a.ThumbnailSource.LastWriteTimeUtc.AddMinutes(1));
      }
      Pump(vm.ConfirmColorSaveAsync());
      Check(vm.IsErrorMessage && vm.Message.Contains("本批调色未保存") && !vm.IsColorSavePending &&
        vm.HasBatchColorUndo && File.ReadAllBytes(f.ProfilesPath).SequenceEqual(saved));
      vm.MarkWallpaper(a, false); vm.RequestColorSave(); Pump(vm.ConfirmColorSaveAsync());
      var profiles = f.ReadProfiles();
      Check(profiles[a.Key].Temperature == 17 && profiles.ContainsKey(b.Key) && vm.HasBatchColorUndo);
      vm.UndoBatchColors();
      Check(vm.Temperature == 17 && f.Host.Requests == 1 && !vm.HasBatchColors);
    }
  }

  private static void CheckApplyAndExit(RuntimeProvisioner runtime, string applyRoot, string exitRoot)
  {
    WallpaperPresentation submitted, preview;
    using (var f = new Fixture(runtime, applyRoot))
    {
      Pump(f.Initialize()); var vm = f.Model;
      vm.SelectedWallpaper = f.A; vm.Temperature = 37; vm.ZoomPercent = 152; submitted = vm.DraftPresentation;
      vm.MarkWallpaper(f.A, true); vm.MarkWallpaper(f.B, true);
      f.Host.Hold(); var applying = vm.ApplyAsync();
      try
      {
        Pump(f.Host.Entered.WaitAsync(TimeSpan.FromSeconds(8)));
        Pump(vm.BatchAutoColorAsync()); preview = vm.DraftPresentation;
        Check(vm.IsApplying && preview != submitted && preview.ZoomPercent == submitted.ZoomPercent);
        vm.RequestColorSave(); Check(vm.IsColorSavePending);
        Pump(vm.ConfirmColorSaveAsync());
        Check(vm.HasBatchColorUndo && !vm.IsColorSavePending && !File.Exists(f.ProfilesPath));
      }
      finally { f.Host.Release(); Pump(applying); }
      Check(f.Host.Requests == 1 && f.Host.Presentation == submitted && vm.DraftPresentation == preview);
      Check(f.ReadProfiles().Count == 1 && f.ReadProfiles()[f.A.Key] == submitted);
    }
    using (var reopened = new Fixture(runtime, applyRoot))
    {
      Pump(reopened.Initialize()); reopened.Model.SelectedWallpaper = reopened.A;
      Check(reopened.Model.DraftPresentation == preview && reopened.ReadProfiles()[reopened.A.Key] == submitted);
    }

    using (var f = new Fixture(runtime, exitRoot))
    {
      Pump(f.Initialize()); var vm = f.Model;
      vm.SelectedWallpaper = f.A; vm.Temperature = 12;
      vm.MarkWallpaper(f.A, true); vm.MarkWallpaper(f.B, true);
      var exited = false;
      vm.PropertyChanged += (_, args) =>
      {
        if (args.PropertyName != nameof(vm.BatchColorProgress) || vm.BatchColorProgress != 1 || exited) return;
        exited = true;
        vm.Dispose();
      };
      Pump(vm.BatchAutoColorAsync());
      Check(exited && !vm.IsBatchColoring && !vm.HasBatchColors && !File.Exists(f.ProfilesPath));
    }
    using var last = new Fixture(runtime, exitRoot); Pump(last.Initialize());
    last.Model.SelectedWallpaper = last.A; Check(last.Model.Temperature == 12);
    last.Model.SelectedWallpaper = last.B; Check(last.Model.DraftPresentation == WallpaperPresentation.Default);
  }

  private static void CheckLibraryEdits(RuntimeProvisioner runtime, string root)
  {
    WallpaperPresentation finalSaved, finalDraft;
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model;
      var a = f.A; var b = f.B; var c = f.C;
      vm.SelectedWallpaper = a; vm.RevealPercent = 32; vm.ZoomPercent = 138; vm.Temperature = 24; vm.PlaybackSpeed = 1.4; vm.Exposure = -.4;
      Pump(vm.ApplyAsync()); var applied = f.ReadProfiles()[a.Key];
      vm.ZoomPercent = 174; vm.Tint = -11; vm.RevealPercent = 46; vm.Exposure = .3; var before = vm.DraftPresentation;
      Pump(vm.CreateGroupAsync("Single", a)); vm.SearchText = "A"; Pump(vm.ReloadLibraryAsync());
      vm.MarkWallpaper(vm.Wallpapers.Single(), true); var group = vm.SelectedGroup;
      Pump(vm.RequestLibraryColorsAsync());
      Check(vm.IsColorSavePending && !vm.CanReserveUpdate && vm.BatchColorTotal == 3 && vm.BatchSelectionCount == 1);
      Check(vm.SelectedGroup == group && vm.SearchText == "A" && vm.SelectedWallpaper == a &&
        vm.Wallpapers.Count == 1 && vm.DraftPresentation == before && f.ReadProfiles().Count == 1);
      vm.ClearBatchSelection();
      Check(vm.IsColorSavePending && !vm.HasBatchSelection);
      vm.CancelColorSave(); Check(vm.DraftPresentation == before && !vm.HasLibraryEditUndo);
      Pump(vm.RequestLibraryColorsAsync()); Pump(vm.ConfirmColorSaveAsync());
      var colors = f.ReadProfiles(); var preview = vm.DraftPresentation;
      Check(preview.Exposure == .3 && colors[a.Key].Exposure == -.4);
      Check(colors.Count == 3 && colors[a.Key] == WallpaperColorPresets.WithColors(applied, preview));
      Check(preview != before && WallpaperColorPresets.WithColors(preview, before) == before &&
        colors[b.Key] != WallpaperPresentation.Default && colors[c.Key] == colors[b.Key]);
      vm.UndoSettings(); Check(vm.DraftPresentation == before); vm.RedoSettings(); Check(vm.DraftPresentation == preview);
      foreach (var text in new[] { "-1", "101", "12.5", "" })
      {
        vm.LibraryRevealText = text; Pump(vm.RequestLibraryRevealAsync());
        Check(vm.IsErrorMessage && !vm.IsColorSavePending && vm.DraftPresentation == preview);
      }
      vm.LibraryRevealText = "100"; Pump(vm.RequestLibraryRevealAsync());
      Check(vm.IsColorSavePending && vm.ColorSavePrompt.Contains("点击穿透")); vm.CancelColorSave();
      vm.LibraryRevealText = "0"; Pump(vm.RequestLibraryRevealAsync());
      vm.Tint = 13; Pump(vm.ConfirmColorSaveAsync());
      Check(vm.IsErrorMessage && vm.Tint == 13 && f.ReadProfiles()[b.Key] == colors[b.Key]); vm.UndoSettings();
      Pump(vm.RequestLibraryRevealAsync());
      using (File.Open(f.ProfilesPath, FileMode.Open, FileAccess.Read, FileShare.None)) Pump(vm.ConfirmColorSaveAsync());
      Check(vm.IsErrorMessage && vm.DraftPresentation == preview && f.ReadProfiles()[a.Key] == colors[a.Key]);
      Pump(vm.RequestLibraryRevealAsync()); Pump(vm.ConfirmColorSaveAsync());
      var zero = f.ReadProfiles();
      Check(vm.HasLibraryEditUndo && vm.DraftPresentation == (preview with { RevealPercent = 0 }) &&
        colors.All(pair => zero[pair.Key] == (pair.Value with { RevealPercent = 0 })));
      vm.RequestUndoLibraryEdit(); vm.CancelColorSave(); Check(vm.HasLibraryEditUndo && vm.RevealPercent == 0);
      vm.RequestUndoLibraryEdit(); Pump(vm.ConfirmColorSaveAsync());
      var undone = f.ReadProfiles();
      Check(!vm.HasLibraryEditUndo && colors.All(pair => undone[pair.Key] == pair.Value) && vm.DraftPresentation == preview);
      vm.SaveParametersOnApply = false; vm.ZoomPercent = 208;
      vm.LibraryRevealText = "68"; Pump(vm.RequestLibraryRevealAsync()); Pump(vm.ConfirmColorSaveAsync());
      finalSaved = colors[a.Key] with { RevealPercent = 68 }; finalDraft = preview with { RevealPercent = 68 };
      Check(f.ReadProfiles()[a.Key] == finalSaved && vm.DraftPresentation == (finalDraft with { ZoomPercent = 208 }));
      Check(f.Host.Requests == 1 && f.Host.Presentation == applied);
    }
    using var reopened = new Fixture(runtime, root); Pump(reopened.Initialize());
    reopened.Model.SelectedWallpaper = reopened.A;
    Check(reopened.Model.DraftPresentation == finalDraft && reopened.ReadProfiles()[reopened.A.Key] == finalSaved);
  }

  private static void CheckLibraryPlayback(RuntimeProvisioner runtime, string root)
  {
    using var f = new Fixture(runtime, root); Pump(f.Initialize()); var vm = f.Model;
    var a = f.A; var b = f.B; var c = f.C;
    Pump(vm.RemoveLibraryItemAsync(c));
    var clock = new FixtureClock(); vm.PlaylistClock = clock;
    vm.SortOrder = LibrarySortOrder.Name; Pump(vm.ReloadLibraryAsync());
    vm.SetPlaylistPanelOpen(true); Pump(vm.PlaylistListingReady);
    vm.PlaylistMode = PlaylistMode.Loop; Check(vm.CommitPlaylistInterval("30 秒"));
    Pump(vm.ApplyPlaylistAsync()); Check(vm.PlaylistRunning && f.Host.Requests == 1);
    var active = f.Host.Presentation;
    vm.IsBatchMode = true; vm.FavoritesOnly = true; Pump(vm.ReloadLibraryAsync());
    Check(vm.Wallpapers.Count == 0 && !vm.HasBatchSelection);
    vm.LibraryRevealText = "73"; Pump(vm.RequestLibraryRevealAsync());
    Check(vm.BatchColorTotal == 2 && vm.IsColorSavePending);
    File.SetLastWriteTimeUtc(b.Item.Path, b.ThumbnailSource.LastWriteTimeUtc.AddMinutes(1));
    Pump(vm.ConfirmColorSaveAsync());
    Check(vm.IsErrorMessage && !vm.HasLibraryEditUndo && !File.Exists(f.ProfilesPath));
    Pump(vm.RequestLibraryRevealAsync()); Pump(vm.ConfirmColorSaveAsync());
    Check(f.ReadProfiles().Count == 2 && !f.ReadProfiles().ContainsKey(c.Key) &&
      vm.PlaylistRunning && f.Host.Requests == 1 && f.Host.Presentation == active);
    clock.Advance(30); Pump(vm.TickPlaylistAsync());
    Check(vm.PlaylistRunning && f.Host.Requests == 2 && f.Host.Presentation.RevealPercent == 73);
    vm.SelectedWallpaper = a; vm.RevealPercent = 25;
    vm.RequestUndoLibraryEdit(); Check(vm.IsColorSavePending && vm.ColorSavePrompt.Contains("保留 1 张"));
    Pump(vm.ConfirmColorSaveAsync());
    var restored = f.ReadProfiles();
    Check(restored.Count == 1 && restored[a.Key].RevealPercent == 73 && vm.RevealPercent == 25 &&
      vm.PlaylistRunning && f.Host.Requests == 2 && f.Host.Presentation.RevealPercent == 73);
  }

  private static void CheckLibraryPlaybackLaps(RuntimeProvisioner runtime, string root)
  {
    using var f = new Fixture(runtime, root); Pump(f.Initialize()); var vm = f.Model;
    var clock = new FixtureClock(); vm.PlaylistClock = clock;
    vm.SaveParametersOnApply = false;
    vm.SortOrder = LibrarySortOrder.Name; Pump(vm.ReloadLibraryAsync());
    vm.PreviewPlaybackGroupId = WallpaperLibraryState.AllGroupId; Pump(vm.PlaylistListingReady);
    var a = f.A; var b = f.B; var c = f.C;
    vm.PlaylistEntries.Single(row => row.Key == c.Key).Included = false;
    vm.PlaylistMode = PlaylistMode.Loop; Check(vm.CommitPlaylistInterval("30 秒"));
    vm.SelectedWallpaper = a; vm.RevealPercent = 32; vm.ZoomPercent = 138; vm.Temperature = 24;
    var start = vm.DraftPresentation;
    Pump(vm.ApplyPreviewAsync());
    Check(vm.PlaylistRunning && f.Host.Requests == 1 && f.Host.MediaPath == a.Item.Path && f.Host.Presentation == start);
    vm.RevealPercent = 46; vm.ZoomPercent = 174; vm.Temperature = -12;
    var draft = vm.DraftPresentation;
    var requests = 1;

    void Lap(WallpaperPresentation expected)
    {
      Check(f.Host.Requests == requests && vm.ActivePlaylistRemaining == TimeSpan.FromSeconds(30));
      clock.Advance(30); Pump(vm.TickPlaylistAsync());
      Check(f.Host.Requests == requests + 1 && f.Host.MediaPath == b.Item.Path);
      clock.Advance(30); Pump(vm.TickPlaylistAsync());
      requests += 2;
      Check(vm.PlaylistRunning && f.Host.Requests == requests && f.Host.MediaPath == a.Item.Path &&
        f.Host.Presentation == expected);
    }

    vm.LibraryRevealText = "73"; Pump(vm.RequestLibraryRevealAsync()); Pump(vm.ConfirmColorSaveAsync());
    var revealed = start with { RevealPercent = 73 };
    Check(vm.HasLibraryEditUndo && f.Host.Presentation == start && vm.DraftPresentation == (draft with { RevealPercent = 73 }));
    Lap(revealed);
    vm.RequestUndoLibraryEdit();
    using (File.Open(f.ProfilesPath, FileMode.Open, FileAccess.Read, FileShare.None)) Pump(vm.ConfirmColorSaveAsync());
    Check(vm.IsErrorMessage && vm.HasLibraryEditUndo);
    Lap(revealed);
    vm.RequestUndoLibraryEdit(); Pump(vm.ConfirmColorSaveAsync());
    Check(!vm.HasLibraryEditUndo && f.Host.Presentation == revealed && vm.DraftPresentation == draft);
    Lap(start);

    Pump(vm.RequestLibraryColorsAsync()); Pump(vm.ConfirmColorSaveAsync());
    var colored = WallpaperColorPresets.WithColors(start, f.ReadProfiles()[a.Key]);
    Check(colored != start && f.Host.Presentation == start);
    Lap(colored);
    vm.RequestUndoLibraryEdit(); Pump(vm.ConfirmColorSaveAsync());
    Check(!vm.HasLibraryEditUndo && f.Host.Presentation == colored && vm.DraftPresentation == draft);
    Lap(start);

    vm.LibraryRevealText = "73"; Pump(vm.RequestLibraryRevealAsync()); Pump(vm.ConfirmColorSaveAsync());
    vm.RevealPercent = 25;
    vm.RequestUndoLibraryEdit(); Pump(vm.ConfirmColorSaveAsync());
    Check(vm.RevealPercent == 25 && f.ReadProfiles()[a.Key].RevealPercent == 73);
    Lap(revealed);
  }

  private static void CheckLibraryPages(RuntimeProvisioner runtime, string root)
  {
    using var f = new Fixture(runtime, root);
    var media = Path.Combine(root, "media");
    for (var i = 3; i <= ManagerViewModel.LibraryPageSize; i++)
      File.Copy(Path.Combine(media, "A.png"), Path.Combine(media, $"extra-{i}.png"));
    Pump(f.Initialize()); var vm = f.Model;
    vm.MoveLibraryPage(2); vm.SelectCurrentPageForBatch();
    Check(vm.CurrentLibraryPage == 2 && vm.BatchSelectionCount == 1);
    void Cancel(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
      if (args.PropertyName == nameof(vm.BatchColorProgress) && vm.BatchColorProgress == 1) vm.CancelBatchColor();
    }
    vm.PropertyChanged += Cancel;
    try { Pump(vm.RequestLibraryColorsAsync()); }
    finally { vm.PropertyChanged -= Cancel; }
    Check(vm.BatchColorProgress == 1 && !vm.IsColorSavePending && !vm.HasLibraryEditUndo && !File.Exists(f.ProfilesPath));
    vm.LibraryRevealText = "100"; Pump(vm.RequestLibraryRevealAsync()); Pump(vm.ConfirmColorSaveAsync());
    var saved = f.ReadProfiles();
    Check(saved.Count == ManagerViewModel.LibraryPageSize + 1 && saved.Values.All(item => item.RevealPercent == 100));
    vm.RequestUndoLibraryEdit(); Pump(vm.ConfirmColorSaveAsync());
    Check(vm.CurrentLibraryPage == 2 && vm.BatchSelectionCount == 1 && f.ReadProfiles().Count == 0 && f.Host.Requests == 0);
  }

  private static void CheckControls(RuntimeProvisioner runtime, string root)
  {
    using var f = new Fixture(runtime, root); Pump(f.Initialize()); var vm = f.Model;
    using var window = new ManagerWindow(vm, enableTray: false, previewCacheRoot: Path.Combine(root, "preview"));
    var view = window.RootView; window.Content = null; view.DataContext = vm;
    using var visual = new OffscreenSource(view);
    vm.SelectedWallpaper = f.A; vm.MarkWallpaper(f.A, true); vm.MarkWallpaper(f.B, true); Drain();
    Click(window.BatchColorButton);
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    while (vm.IsBatchColoring && elapsed.Elapsed < TimeSpan.FromSeconds(8)) { Drain(); Thread.Sleep(10); }
    Check(!vm.IsBatchColoring && vm.HasBatchColors);
    Layout(1040, window.BatchColorButton, window.SaveBatchColorsButton, window.UndoBatchColorsButton);
    Click(window.SaveBatchColorsButton); Drain();
    Check(vm.IsColorSavePending && window.LibraryBatchToolbar.Visibility == Wpf.Visibility.Hidden);
    vm.IsLightTheme = true;
    Layout(1440, window.ConfirmColorSaveButton, window.CancelColorSaveButton);
    Click(window.CancelColorSaveButton); Drain(); Click(window.UndoBatchColorsButton); Drain();
    Check(!vm.HasBatchColors && !vm.IsColorSavePending && !File.Exists(f.ProfilesPath));
    vm.ClearBatchSelection(); Drain();
    Layout(1040, window.LibraryColorsButton, window.LibraryRevealButton);
    window.LibraryRevealInput.SetCurrentValue(System.Windows.Controls.TextBox.TextProperty, "71"); Drain();
    Click(window.LibraryRevealButton); AwaitUi();
    Check(vm.IsColorSavePending && vm.ColorSavePrompt.Contains("71%"));
    Click(window.ConfirmColorSaveButton); AwaitUi();
    Check(vm.HasLibraryEditUndo && vm.RevealPercent == 71 && f.Host.Requests == 0);
    Layout(1440, window.UndoLibraryEditButton);
    Click(window.UndoLibraryEditButton); Drain(); Check(vm.IsColorSavePending);
    Click(window.CancelColorSaveButton); Drain(); Click(window.LibraryColorsButton); AwaitUi();
    Check(vm.IsColorSavePending && vm.BatchColorTotal == 3); Click(window.CancelColorSaveButton);
    vm.MarkWallpaper(f.A, true); Pump(vm.BatchAutoColorAsync()); Check(vm.HasBatchColorUndo);
    vm.LibraryRevealText = "52"; Pump(vm.RequestLibraryRevealAsync()); Pump(vm.ConfirmColorSaveAsync());
    vm.UndoBatchColors();
    Check(vm.DraftPresentation == (WallpaperPresentation.Default with { RevealPercent = 52 }) &&
      f.ReadProfiles()[f.A.Key] == vm.DraftPresentation);

    void AwaitUi()
    {
      elapsed.Restart();
      while ((vm.IsBatchColoring || !vm.CanManageCache) && elapsed.Elapsed < TimeSpan.FromSeconds(8))
      { Drain(); Thread.Sleep(10); }
      Drain();
    }

    void Layout(int width, params System.Windows.Controls.Button[] buttons)
    {
      var size = new Wpf.Size(width, 840);
      for (var pass = 0; pass < 3; pass++) { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); }
      foreach (var button in buttons)
      {
        var bounds = button.TransformToAncestor(view).TransformBounds(new Wpf.Rect(button.RenderSize));
        Check(button.IsEnabled && bounds.Width >= 35 && bounds.Height >= 24 &&
          bounds.Right <= size.Width + 1 && bounds.Bottom <= size.Height + 1);
      }
      RenderPlaylist(view, size, "codex-batch-color");
    }
  }

  private static void Check(bool value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? expression = null)
  { if (!value) throw new InvalidOperationException("Batch color: " + expression); }
}
