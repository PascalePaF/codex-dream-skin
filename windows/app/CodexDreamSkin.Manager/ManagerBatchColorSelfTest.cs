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
      Check(afterA.Exposure > 0 && WallpaperColorPresets.WithColors(afterA, before) == before);
      Check(f.Host.Requests == 1 && f.Host.Presentation == applied && f.ReadProfiles()[f.A.Key] == applied);
      vm.UndoSettings(); Check(vm.DraftPresentation == before); vm.RedoSettings(); Check(vm.DraftPresentation == afterA);
      vm.SelectedWallpaper = f.B; afterB = vm.DraftPresentation;
      Check(afterB.Exposure < 0 && afterB.PauseOnBattery && afterB.Temperature == 0);
      vm.Exposure = 1.4; vm.UndoBatchColors(); Check(vm.Exposure == 1.4 && !vm.HasBatchColors);
      vm.SelectedWallpaper = f.A; Check(vm.DraftPresentation == before);
      Pump(vm.BatchAutoColorAsync()); Check(vm.DraftPresentation == afterA);
      vm.RequestColorSave(); Check(vm.IsColorSavePending && !vm.CanReserveUpdate);
      vm.CancelColorSave(); Check(!vm.IsColorSavePending && f.ReadProfiles().Count == 1);
      vm.RequestColorSave();
      using (File.Open(f.ProfilesPath, FileMode.Open, FileAccess.Read, FileShare.None)) Pump(vm.ConfirmColorSaveAsync());
      Check(vm.HasBatchColorUndo && f.ReadProfiles()[f.A.Key] == applied && f.ReadProfiles().Count == 1);
      vm.RequestColorSave(); Pump(vm.ConfirmColorSaveAsync());
      var saved = f.ReadProfiles();
      Check(saved.Count == 2 && saved[f.A.Key] == WallpaperColorPresets.WithColors(applied, afterA));
      Check(saved[f.B.Key] == WallpaperColorPresets.WithColors(WallpaperPresentation.Default, afterB));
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
