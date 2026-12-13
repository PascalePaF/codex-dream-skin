using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerWallpaperLooksSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-wallpaper-looks-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var previous = SynchronizationContext.Current;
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
      window.SetAdvancedOpen(true);
      WallpaperCard Card(string name) => model.Wallpapers.Single(card => card.Item.Name == name);
      void Layout(int width, string prefix)
      {
        var size = new Wpf.Size(width, 720);
        for (var i = 0; i < 3; i++) { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); }
        RenderPlaylist(view, size, prefix);
      }
      model.SelectedWallpaper = Card("A");
      model.Brightness = 32; model.RevealPercent = 66; model.Contrast = 9; model.Temperature = -13;
      model.ZoomPercent = 125; model.OffsetXPercent = 11; model.FitMode = WallpaperFitMode.Fit;
      model.DisplayMode = WallpaperDisplayMode.DarkReadingPriority;
      var firstLook = model.DraftPresentation;
      Layout(1440, "codex-looks");
      Check(window.CompareOriginalButton.IsEnabled && !window.AdvancedPanel.PasteLookButton.IsEnabled &&
        !model.HasPreviousLook, "Unexpected initial commands.");
      window.SetComparingOriginal(true);
      Check(window.IsComparingOriginal && window.PreviewLook == WallpaperPresentation.Default with
        { RevealPercent = 66, ZoomPercent = 125, OffsetXPercent = 11, Fit = WallpaperFitMode.Fit } &&
        model.DraftPresentation == firstLook, "Original preview lost the crop or changed the draft.");
      window.SetExpandedPreview(true);
      Check(!window.IsComparingOriginal && window.PreviewLook == firstLook, "Changing preview left comparison enabled.");
      window.SetComparingOriginal(true);
      Check(window.PreviewLook.Brightness == 0 && window.PreviewLook.RevealPercent == 66, "Expanded comparison ignored.");
      window.SetComparingOriginal(false);
      Click(window.AdvancedPanel.CopyLookButton); Drain();
      model.SelectedWallpaper = Card("B");
      model.IsMuted = false; model.PauseWhenFullscreen = true; model.PauseOnBattery = true; model.PlaybackSpeed = 1.5;
      var old = model.DraftPresentation;
      Check(window.AdvancedPanel.PasteLookButton.IsEnabled, "The copied settings were lost after selection.");
      Click(window.AdvancedPanel.PasteLookButton); Drain();
      var pasted = model.DraftPresentation;
      Check(pasted == firstLook with { IsMuted = false, PlaybackSpeed = 1.5, PauseOnBattery = true, PauseWhenFullscreen = true } &&
        ManagerViewModel.WithLook(old with { MediaMode = WallpaperMediaMode.Motion }, firstLook with { MediaMode = WallpaperMediaMode.Still })
          .MediaMode == WallpaperMediaMode.Motion && model.CanUndo, "Pasting changed the media policy or lost settings.");
      model.UndoSettings(); Check(model.DraftPresentation == old && model.CanRedo, "Paste did not undo in one step.");
      model.RedoSettings(); Check(model.DraftPresentation == pasted && host.Played.Count == 0, "Comparison or paste committed a wallpaper.");
      model.SelectedWallpaper = Card("A");
      Check(model.DraftPresentation == firstLook, "Paste changed its source.");
      Pump(model.ApplyAsync());
      Check(host.Played.Count == 1 && !model.CanReturnToLook, "First apply created a phantom history entry.");
      model.SelectedWallpaper = Card("B"); model.Brightness = -7;
      var secondLook = model.DraftPresentation;
      Pump(model.ApplyAsync()); Drain();
      Check(host.Played.Count == 2 && model.CanReturnToLook && window.ExpandedReturnLookButton.IsEnabled, "Previous success missing.");
      foreach (var width in new[] { 820, 1040, 1440 })
      {
        Layout(width, "codex-looks-expanded");
        Check(window.ExpandedCompareOriginalButton.ActualWidth >= 54 && window.ExpandedReturnLookButton.ActualWidth >= 54,
          "Expanded comparison or recovery command clipped.");
      }
      window.SetExpandedPreview(false);
      foreach (var width in new[] { 820, 1040, 1440 })
      {
        Layout(width, "codex-looks-compact");
        Check(window.CompareOriginalButton.ActualWidth >= 33 && window.ReturnLookButton.ActualWidth >= 85, "Compact command clipped.");
      }
      model.SelectedGroup = model.Groups.Single(group => group.Id == second.Id);
      Pump(model.ReloadLibraryAsync()); model.SelectedWallpaper = Card("C"); model.Brightness = 17;
      var draft = model.DraftPresentation;
      host.Fail = true; Pump(model.ApplyAsync()); Pump(model.ReturnToPreviousLookAsync());
      Check(host.Played.Count == 2 && host.Presentation == secondLook && model.CanReturnToLook, "Failed apply or restore changed history.");
      host.Fail = false;
      Pump(model.ReturnToPreviousLookAsync());
      Check(host.Played.SequenceEqual(new[] { paths[0], paths[1], paths[0] }) && host.Presentation == firstLook &&
        model.DraftPresentation == draft && model.SelectedWallpaper?.Item.Name == "C",
        "Could not return across groups without overwriting a draft. " + model.Message);
      Pump(model.ReturnToPreviousLookAsync());
      Check(host.Played[^1] == paths[1] && host.Presentation == secondLook, "Did not recover exact media preferences.");
      Pump(model.ApplyAsync()); model.Brightness = 24; Pump(model.ApplyAsync()); Pump(model.ReturnToPreviousLookAsync());
      Check(host.Played[^1] == paths[2] && host.Presentation == draft && model.Brightness == 24, "Same-image history was lost.");
      var count = host.Played.Count;
      File.SetLastWriteTimeUtc(paths[2], DateTime.UtcNow.AddHours(-1));
      Pump(model.ReturnToPreviousLookAsync());
      Check(host.Played.Count == count && host.Presentation == draft && model.Message.Contains("变化"), "Replaced media was replayed.");
      File.WriteAllText(Path.Combine(Path.GetTempPath(), "codex-wallpaper-looks.log"),
        "PASS comparison, parameter copy/paste, playback isolation, one undo, narrow layouts, two-way return, previous group, failure and replaced source");
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }
  private static void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); }
}
