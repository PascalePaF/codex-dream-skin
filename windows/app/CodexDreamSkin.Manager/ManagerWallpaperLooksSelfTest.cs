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
      model.CropLeftPercent = 5.5; model.CropRightPercent = 9; model.CropTopPercent = 10; model.CropBottomPercent = .5;
      model.DisplayMode = WallpaperDisplayMode.DarkReadingPriority;
      var firstLook = model.DraftPresentation;
      Layout(1440, "codex-looks");
      Check(!window.LocateCurrentButton.IsEnabled && window.CompareOriginalButton.IsEnabled && !window.AdvancedPanel.PasteLookButton.IsEnabled &&
        !model.HasPreviousLook, "Unexpected initial commands.");
      window.SetComparingOriginal(true);
      Check(window.IsComparingOriginal && window.PreviewLook == WallpaperPresentation.Default with
        { RevealPercent = 66, ZoomPercent = 125, OffsetXPercent = 11, Fit = WallpaperFitMode.Fit,
          CropLeftPercent = 5.5, CropRightPercent = 9, CropTopPercent = 10, CropBottomPercent = .5 } &&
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
        var locate = window.LocateCurrentButton;
        var position = locate.TranslatePoint(new Wpf.Point(), window.SmallPreviewContent);
        var original = window.CompareOriginalButton.TranslatePoint(new Wpf.Point(), window.SmallPreviewContent);
        Check(locate.IsEnabled && locate.ActualWidth >= 60 && position.X >= 0 && position.Y == original.Y &&
          position.X + locate.ActualWidth < original.X && original.X + window.CompareOriginalButton.ActualWidth <= window.SmallPreviewContent.ActualWidth + 1,
          $"Locate button clipped or misplaced at width {width}.");
        var scroll = window.PreviewBodyScroll;
        var header = window.PreviewHeader;
        var advanced = window.AdvancedToggleButton.TranslatePoint(new Wpf.Point(), window.SmallPreviewContent);
        var frame = window.SmallPreviewFrame.TranslatePoint(new Wpf.Point(), window.SmallPreviewContent);
        scroll.ScrollToEnd(); Drain(); Layout(width, "codex-looks-scrolled");
        Check(scroll.VerticalOffset > 0 && window.SmallPreviewFrame.TranslatePoint(new Wpf.Point(), window.SmallPreviewContent).Y < frame.Y &&
              window.LocateCurrentButton.TranslatePoint(new Wpf.Point(), window.SmallPreviewContent) == position &&
              window.CompareOriginalButton.TranslatePoint(new Wpf.Point(), window.SmallPreviewContent) == original &&
              window.AdvancedToggleButton.TranslatePoint(new Wpf.Point(), window.SmallPreviewContent) == advanced &&
              header.ActualHeight <= scroll.TranslatePoint(new Wpf.Point(), window.SmallPreviewContent).Y,
          $"Sticky preview commands moved or overlapped the body at width {width}.");
        scroll.ScrollToVerticalOffset(0); Drain(); Layout(width, "codex-looks-restored");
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
      VerifyLocate(model, window, host, library, paths[2], Layout);
      var count = host.Played.Count;
      File.SetLastWriteTimeUtc(paths[2], DateTime.UtcNow.AddHours(-1));
      Pump(model.ReturnToPreviousLookAsync());
      Check(host.Played.Count == count && host.Presentation == draft && model.Message.Contains("变化"), "Replaced media was replayed.");
      model.SearchText = "A.png"; Pump(model.ReloadLibraryAsync());
      model.SelectedWallpaper = model.Wallpapers.Single();
      var staleLookup = model.LocateCurrentWallpaperAsync();
      model.SearchText = "B.png"; Pump(model.ReloadLibraryAsync()); Pump(staleLookup);
      Check(model.SearchText == "B.png" && model.Wallpapers.Single().Key == paths[1] && model.SelectedWallpaper?.Key == paths[0],
        "A stale lookup overrode subsequent user navigation.");
      File.Move(paths[2], paths[2] + ".missing");
      Pump(model.LocateCurrentWallpaperAsync());
      Check(model.SearchText == "B.png" && model.Wallpapers.Single().Key == paths[1] && model.SelectedWallpaper?.Key == paths[0] &&
        model.Message.Contains("来源不可用") && host.Played.Count == count, "Missing media changed the current view or matched a namesake.");
      host.Remove(); model.RefreshStatus(); Drain();
      Check(!window.LocateCurrentButton.IsEnabled, "Removed wallpaper can still be located.");
      File.WriteAllText(Path.Combine(Path.GetTempPath(), "codex-wallpaper-looks.log"),
        "PASS comparison, parameter copy/paste, playback isolation, one undo, narrow layouts, two-way return, previous group, failure and replaced source, locate current across filters and pages");
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }
  private static void VerifyLocate(ManagerViewModel model, ManagerWindow window, FixtureHost host,
    string library, string activePath, Action<int, string> layout)
  {
    var count = host.Played.Count;
    var group = model.SelectedGroup;
    Click(window.LocateCurrentButton); Drain();
    Check(model.SelectedGroup == group && model.DraftPresentation == host.Presentation && window.PreviewLook == host.Presentation,
      "Locating the selected image did not show the applied settings.");
    model.UndoSettings();
    Check(model.Brightness == 24, "Locate discarded the unapplied draft.");

    var folder = Directory.CreateDirectory(Path.Combine(library, "duplicates")).FullName;
    var namesake = Path.Combine(folder, Path.GetFileName(activePath));
    File.Copy(activePath, namesake);
    for (var i = 0; i < ManagerViewModel.LibraryPageSize + 40; i++)
      File.Copy(activePath, Path.Combine(folder, $"A{i:D3}.png"));
    model.SelectedGroup = model.Groups.Single(g => g.Id == WallpaperLibraryState.AllGroupId);
    model.SortOrder = LibrarySortOrder.Name;
    Pump(model.ReloadLibraryAsync());
    model.SelectedWallpaper = model.Wallpapers[0];
    var other = model.SelectedWallpaper!.Key;
    model.Brightness = 13;
    host.Pause(); model.RefreshStatus();
    window.SetAdvancedOpen(false);
    layout(1280, "codex-locate-before");
    Click(window.LocateCurrentButton);
    layout(1280, "codex-locate-after");
    var card = model.SelectedWallpaper!;
    var list = window.WallpaperItems;
    Check(model.CurrentLibraryPage == 2 && model.Wallpapers.Count(entry => entry.Name == card.Name) == 2 &&
      card.Key == activePath && ReferenceEquals(list.SelectedItem, card) && card.IsSelected && window.PreviewLook == host.Presentation,
      "Locate did not select the actual paused item across pages.");
    var tile = (Wpf.FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(card);
    var rect = tile.TransformToAncestor(list).TransformBounds(new Wpf.Rect(tile.RenderSize));
    Check(rect.Top >= -1 && rect.Bottom <= list.ActualHeight + 1 && rect.Height > 0, "Located card is outside the viewport: " + rect);
    Click(window.PreviousLibraryPageButton); Drain();
    Check(model.CurrentLibraryPage == 1 && ReferenceEquals(card, model.SelectedWallpaper), "Moving pages lost the active draft.");
    Click(window.LocateCurrentButton); Drain();
    Check(model.CurrentLibraryPage == 2 && ReferenceEquals(list.SelectedItem, card), "Locating an already-selected card failed to restore its page.");
    model.SelectedGroup = model.Groups.Single(g => g.Name == "雪原");
    model.SearchText = "A.png"; model.KindFilter = LibraryKindFilter.Image;
    Pump(model.ReloadLibraryAsync());
    model.SelectedWallpaper = model.Wallpapers.Single();
    Check(model.SelectedWallpaper.Key == other && model.Brightness == 13, "Another wallpaper's draft was altered.");
    model.OriginFilter = LibraryOriginFilter.WallpaperEngine; model.FavoritesOnly = true;
    Pump(model.ReloadLibraryAsync());
    Pump(model.LocateCurrentWallpaperAsync());
    Check(model.SelectedGroup?.Id == WallpaperLibraryState.AllGroupId && model.SearchText == "" &&
      model.KindFilter == LibraryKindFilter.Image && model.SortOrder == LibrarySortOrder.Name &&
      !model.FavoritesOnly && model.OriginFilter == LibraryOriginFilter.All && model.SelectedWallpaper?.Key == activePath &&
      host.IsPaused && host.Played.Count == count, "Locate did not relax only conflicting filters or it changed playback.");
    host.Resume(); model.RefreshStatus();
  }
  private static void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); }
}
