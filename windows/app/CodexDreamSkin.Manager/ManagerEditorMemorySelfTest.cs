using System.Windows.Threading;
using Wpf = System.Windows;
using Fixture = CodexDreamSkin.Manager.ManagerA11StateSelfTest.Fixture;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerEditorMemorySelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var parent = Path.GetFullPath(Path.GetTempPath());
    var root = Directory.CreateDirectory(Path.Combine(parent, "codex-editor-" + Guid.NewGuid().ToString("N"))).FullName;
    var report = new List<string>();
    var previous = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      CheckMemory(runtime, Path.Combine(root, "saved"));
      report.Add("PASS separate saved, draft and default values, delayed Apply, undo, immediate close, reopen, opt-out and new opt-in");
      CheckCommands(runtime, Path.Combine(root, "presets"));
      report.Add("PASS named profiles, overwrite, delete, default propagation, single-step undo and unchanged host");
      CheckFailures(runtime, Path.Combine(root, "errors"));
      report.Add("PASS automatic save, lock and retry, failed commands, stale writer, malformed file and upgrade flush");
      CheckControls(runtime, Path.Combine(root, "ui"));
      report.Add("PASS both panels in a real offscreen window, light/dark, selection change, pending names, inline confirmation and restore");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      File.WriteAllLines(Path.Combine(parent, "codex-editor-memory-self-test.log"), report);
      Check(Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(parent) && Path.GetFileName(root).StartsWith("codex-editor-", StringComparison.Ordinal));
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void CheckMemory(RuntimeProvisioner runtime, string root)
  {
    WallpaperPresentation committed, newer;
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model;
      vm.SelectedWallpaper = f.A; vm.RevealPercent = 56; vm.Temperature = -37; vm.ZoomPercent = 119;
      Pump(vm.ApplyAsync()); var baseline = vm.DraftPresentation;
      WaitFor(() => vm.ParameterSaveStatus == "已应用 · 已保存");
      vm.Temperature = 28; committed = vm.DraftPresentation;
      f.Host.Hold(); var applying = vm.ApplyAsync(); Pump(f.Host.Entered.WaitAsync(TimeSpan.FromSeconds(8)));
      vm.UndoSettings(); Check(vm.DraftPresentation == baseline);
      vm.SelectedWallpaper = f.B; vm.PlaybackSpeed = 1.5; vm.Blacks = -27; vm.CropRightPercent = 11.5;
      f.Host.Release(); Pump(applying);
      Check(f.Host.Presentation == committed && f.ReadProfiles()[f.A.Key] == committed && f.ReadProfiles().Count == 1);
      vm.SelectedWallpaper = f.A;
      Check(vm.DraftPresentation == baseline);
      vm.SelectedWallpaper = f.B;
      for (var i = 0; i < 100; i++) vm.RevealPercent = i;
      newer = vm.DraftPresentation;
    }
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model;
      vm.SelectedWallpaper = f.A;
      Check(vm.Temperature == -37 && vm.CanRestoreParameters && !vm.CanUndo && vm.ParameterSaveStatus.Contains("草稿"));
      vm.RestoreParameters();
      Check(vm.DraftPresentation == committed && !vm.CanRestoreParameters && vm.CanUndo);
      vm.SelectedWallpaper = f.B;
      Check(!vm.CanUndo && vm.DraftPresentation == newer && f.Host.Requests == 0);
      vm.SaveParametersOnApply = false; vm.Exposure = 1.6;
      Check(vm.ParameterSaveStatus.Contains("已关"));
    }
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model;
      vm.SelectedWallpaper = f.A; Check(vm.DraftPresentation == committed);
      vm.SelectedWallpaper = f.B; Check(vm.DraftPresentation == newer);
      vm.Temperature = 8; vm.SaveParametersOnApply = true;
      Pump(vm.ApplyAsync()); Check(f.ReadProfiles()[f.B.Key].Temperature == 8);
      vm.Exposure = 1; var draft = vm.DraftPresentation;
      Pump(vm.LocateCurrentWallpaperAsync()); Check(vm.DraftPresentation != draft);
    }
    using var last = new Fixture(runtime, root); Pump(last.Initialize());
    last.Model.SelectedWallpaper = last.B;
    Check(last.Model.Temperature == 8 && last.Model.Exposure == 1 && last.Model.CanRestoreParameters);
  }

  private static void CheckCommands(RuntimeProvisioner runtime, string root)
  {
    WallpaperPresentation custom, warm;
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model;
      vm.SelectedWallpaper = f.A; vm.Temperature = -12; Pump(vm.ApplyAsync());
      vm.SelectedWallpaper = f.C; vm.SelectedWallpaper = f.B;
      vm.Temperature = 52; vm.RevealPercent = 34; vm.PauseOnBattery = true; vm.CropTopPercent = 12.5; warm = vm.DraftPresentation;
      Check(vm.SaveParameterPreset(" Warm ", false) && !vm.SaveParameterPreset("warm", false));
      Check(!vm.SaveParameterPreset(new string('长', 33), false) && !vm.SaveParameterPreset("  ", false));
      vm.Temperature = -20; vm.ZoomPercent = 126; vm.CropLeftPercent = .5; custom = vm.DraftPresentation;
      Check(vm.SaveParameterPreset("冷色", false) && vm.ParameterPresetNames.Count == 2);
      vm.SetDefaultParameters(); vm.SelectedWallpaper = f.C;
      Check(vm.DraftPresentation == custom && vm.HasCustomDefault && !vm.CanUndo);
      vm.SelectedWallpaper = f.A; Check(vm.Temperature == -12 && !vm.CanRestoreParameters);
      vm.UseParameterPreset("WARM"); Check(vm.DraftPresentation == warm);
      vm.UndoSettings(); Check(vm.Temperature == -12);
      vm.UseDefaultParameters(); Check(vm.DraftPresentation == custom); vm.RestoreParameters();
      Check(f.Host.Requests == 1 && f.ReadProfiles().Count == 1 && f.Host.Presentation.Temperature == -12);
    }
    var legacyBytes = File.ReadAllBytes(Path.Combine(root, "native", EditorMemory.FileName));
    var legacy = EditorMemory.Load(legacyBytes);
    Check(legacy.CustomDefault == custom.WithoutManualCrop() && legacy.Presets["Warm"] == warm.WithoutManualCrop() &&
      !System.Text.Encoding.UTF8.GetString(legacyBytes).Contains("\"cropTopPercent\":", StringComparison.Ordinal));
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model; vm.SelectedWallpaper = f.C;
      Check(vm.DraftPresentation == custom && vm.ParameterPresetNames.Count == 2);
      vm.ResetDefaultParameters(); Check(!vm.HasCustomDefault && vm.DraftPresentation == WallpaperPresentation.Default);
      vm.UseParameterPreset("Warm"); Check(vm.DraftPresentation == warm);
      Check(vm.SaveParameterPreset("冷色", true)); vm.DeleteParameterPreset("Warm");
      vm.RestoreParameters(); Check(!vm.CanRestoreParameters && f.Host.Requests == 0);
    }
    using var last = new Fixture(runtime, root); Pump(last.Initialize());
    var model = last.Model; model.SelectedWallpaper = last.A;
    Check(model.ParameterPresetNames.SequenceEqual(new[] { "冷色" }) && !model.HasCustomDefault && model.Temperature == -12);
    model.UseParameterPreset("冷色"); Check(model.DraftPresentation == warm);
  }

  private static void CheckFailures(RuntimeProvisioner runtime, string root)
  {
    var file = Path.Combine(root, "native", EditorMemory.FileName);
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model; vm.SelectedWallpaper = f.A;
      Check(!File.Exists(file)); vm.Brightness = -23;
      WaitFor(() => vm.ParameterSaveStatus.Contains("草稿"));
      Check(EditorMemory.Load(File.ReadAllBytes(file)).Drafts[f.A.Key].Brightness == -23);
      using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
      {
        vm.Brightness = -10; WaitFor(() => vm.ParameterSaveFailed);
        Check(!vm.SaveParameterPreset("未写入", false) && vm.ParameterPresetNames.Count == 0 && !vm.ReserveUpdate());
      }
      vm.Temperature = -19; Check(vm.ReserveUpdate()); vm.ReleaseUpdateReservation();
      var state = EditorMemory.Load(File.ReadAllBytes(file));
      Check(!vm.ParameterSaveFailed && state.Drafts[f.A.Key] == vm.DraftPresentation && state.Presets.Count == 0);
      File.AppendAllText(file, " ");
      var external = File.ReadAllBytes(file);
      vm.SetDefaultParameters();
      Check(vm.ParameterSaveFailed && !vm.HasCustomDefault && File.ReadAllBytes(file).SequenceEqual(external));
    }
    File.WriteAllText(file, "{broken");
    using (var f = new Fixture(runtime, root))
    {
      Pump(f.Initialize()); var vm = f.Model; vm.SelectedWallpaper = f.C; vm.Temperature = -33;
      Check(vm.ParameterSaveFailed && !vm.SaveParameterPreset("不会覆盖", false));
      Pump(vm.ApplyAsync()); Check(f.ReadProfiles()[f.C.Key].Temperature == -33);
    }
    Check(File.ReadAllText(file) == "{broken");
  }

  private static void CheckControls(RuntimeProvisioner runtime, string root)
  {
    using var f = new Fixture(runtime, root); Pump(f.Initialize()); var vm = f.Model;
    using var window = new ManagerWindow(vm, enableTray: false, previewCacheRoot: Path.Combine(root, "preview"));
    var view = window.RootView; window.Content = null; view.DataContext = vm;
    using var visual = new OffscreenSource(view);
    var preview = window.PreviewPresets; var advanced = window.AdvancedPanel.AdvancedPresets;
    vm.SelectedWallpaper = f.A; vm.RevealPercent = 41; Drain();
    preview.PresetsToggle.IsChecked = true; preview.PresetNameInput.Text = "日间阅读"; Drain();
    Check(preview.HasPendingTextEdit && window.PendingEditorPrompt is not null);
    Click(preview.SavePresetButton); Drain();
    Check(!preview.HasPendingTextEdit && preview.PresetChoice.SelectedItem as string == "日间阅读");
    vm.RevealPercent = 65; Click(preview.OverwritePresetButton); Drain();
    Check(preview.HasPendingTextEdit); Click(preview.CancelPresetButton); Click(preview.UsePresetButton); Drain();
    Check(vm.RevealPercent == 41);
    Layout(preview, 1260, 920);
    Click(preview.DeletePresetButton); vm.SelectedWallpaper = f.B; Drain();
    Check(!preview.HasPendingTextEdit && vm.ParameterPresetNames.Count == 1);
    preview.PresetsToggle.IsChecked = false; vm.IsLightTheme = true;
    window.SetAdvancedOpen(true); advanced.PresetsToggle.IsChecked = true; Drain();
    Click(advanced.UsePresetButton); Drain(); Check(vm.RevealPercent == 41);
    Layout(advanced, 1660, 920);
    Click(advanced.SetDefaultButton); Click(advanced.ConfirmPresetButton); Drain();
    Check(vm.HasCustomDefault); vm.Temperature = 36; Drain(); Click(advanced.RestoreParametersButton);
    Check(vm.Temperature == 0 && f.Host.Requests == 0 && !File.Exists(f.ProfilesPath));

    void Layout(PresentationPresetsPanel panel, int width, int height)
    {
      WaitFor(() => panel.ParameterStatus.Text == "草稿已存 · 待应用");
      var size = new Wpf.Size(width, height);
      for (var pass = 0; pass < 3; pass++) { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); }
      foreach (var button in new[] { panel.RestoreParametersButton, panel.SetDefaultButton, panel.SavePresetButton, panel.UsePresetButton })
      {
        var bounds = button.TransformToAncestor(view).TransformBounds(new Wpf.Rect(button.RenderSize));
        Check(bounds.Width >= 30 && bounds.Height >= 24 && bounds.Right <= size.Width + 1 && bounds.Bottom <= size.Height + 1);
      }
      RenderPlaylist(view, size, "codex-editor-memory");
    }
  }

  private static void WaitFor(Func<bool> ready)
  {
    var time = System.Diagnostics.Stopwatch.StartNew();
    while (!ready() && time.Elapsed < TimeSpan.FromSeconds(8)) { Drain(); Thread.Sleep(10); }
    Check(ready());
  }
  private static void Check(bool value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? expression = null)
  { if (!value) throw new InvalidOperationException("Editor memory: " + expression); }
}
