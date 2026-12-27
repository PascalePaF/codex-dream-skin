using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal static class ManagerA14ParametersSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a14-parameters-" + Guid.NewGuid().ToString("N"));
    var report = new List<string>();
    var context = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(null);
      var original = WallpaperPresentation.Default with { ZoomPercent = 175, RevealPercent = 49, PlaybackSpeed = .8, PauseOnBattery = true, MediaMode = WallpaperMediaMode.Still };
      WallpaperPresentation Auto(byte channel) => WallpaperColorPresets.Build(original, WallpaperColorPreset.Auto,
        BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { channel, channel, channel, 255 }, 4));
      var dark = Auto(38);
      var bright = Auto(215);
      Check(dark.Exposure == 0 && bright.Exposure == 0 && dark.Brightness > 0 && bright.Brightness == 0 && bright.Highlights < 0 && dark.Vibrance == 0);
      Check(dark.ZoomPercent == 175 && dark.RevealPercent == 49 && bright.PlaybackSpeed == .8 && bright.PauseOnBattery);
      Check(dark.MediaMode == WallpaperMediaMode.Still && bright.MediaMode == WallpaperMediaMode.Still);
      var transparent = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 38,38,38,255, 255,255,255,0 }, 8);
      Check(WallpaperColorPresets.Build(original, WallpaperColorPreset.Auto, transparent) == dark);
      report.Add("PASS automatic colors use each image's visible brightness and chroma; preserve geometry, reveal and playback");
      CheckSettings(runtime, root).GetAwaiter().GetResult();
      report.Add("PASS one-click recommendation is one undo step; soft/vivid and repeated edits stay in preview until Apply");
      report.Add("PASS successful manual Apply stores only its own immutable snapshot; disabled setting and in-flight opt-out keep the old saved value across restart");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(context);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a14-parameters-self-test.log"), report);
      if (Directory.Exists(root) && Path.GetDirectoryName(Path.GetFullPath(root)) ==
          Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar))
      {
        SettingsStore.EnsureNoReparsePoints(root);
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
        Directory.Delete(root, recursive: true);
      }
    }
  }

  private static async Task CheckSettings(RuntimeProvisioner runtime, string path)
  {
    WallpaperPresentation saved;
    using (var f = new ManagerA11StateSelfTest.Fixture(runtime, path))
    {
      await f.Initialize();
      var vm = f.Model;
      vm.SelectedWallpaper = f.A;
      vm.RevealPercent = 63;
      var before = vm.DraftPresentation;
      await vm.RecommendColorsAsync(WallpaperColorPreset.Auto);
      var auto = vm.DraftPresentation;
      Check(auto != before && auto.RevealPercent == before.RevealPercent && f.Host.Requests == 0 && !File.Exists(f.ProfilesPath));
      vm.UndoSettings(); Check(vm.DraftPresentation == before);
      vm.RedoSettings(); Check(vm.DraftPresentation == auto);
      Check(vm.SaveParametersOnApply);
      await vm.ApplyAsync(); saved = f.ReadProfiles()[f.A.Item.Path];
      Check(saved == auto);
      vm.SaveParametersOnApply = false;
      var originalFile = File.ReadAllBytes(f.ProfilesPath);
      await vm.RecommendColorsAsync(WallpaperColorPreset.Soft);
      await vm.ApplyAsync();
      Check(f.Host.Presentation == vm.DraftPresentation && f.Host.Presentation != saved);
      vm.SelectedWallpaper = f.B;
      await vm.RecommendColorsAsync(WallpaperColorPreset.Vivid);
      vm.SaveParametersOnApply = true;
      f.Host.Hold(); var applying = vm.ApplyAsync(); await f.Host.Entered.WaitAsync(TimeSpan.FromSeconds(10));
      vm.SaveParametersOnApply = false; f.Host.Release(); await applying;
      Check(File.ReadAllBytes(f.ProfilesPath).SequenceEqual(originalFile));
      vm.SelectedWallpaper = f.A; Check(vm.DraftPresentation != saved && vm.CanUndo);
    }
    using var reopened = new ManagerA11StateSelfTest.Fixture(runtime, path);
    await reopened.Initialize();
    reopened.Model.SelectedWallpaper = reopened.A;
    Check(!reopened.Model.SaveParametersOnApply && reopened.Model.DraftPresentation == saved);
    reopened.Model.SelectedWallpaper = reopened.B;
    Check(reopened.Model.DraftPresentation == WallpaperPresentation.Default);
  }

  private static void Check(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
  { if (!condition) throw new InvalidOperationException("A14 color and profile fixture: " + expression); }
}
