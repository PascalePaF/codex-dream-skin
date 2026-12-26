using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// No Window.Show, HWND creation, OS input, client connection, or real settings.
// A private STA dispatcher drives the actual view model and offscreen WPF tree.
internal static class ManagerA5UiSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "The WPF fixture requires STA.");
    var previousContext = SynchronizationContext.Current;
    var dispatcher = Dispatcher.CurrentDispatcher;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
    var root = Path.Combine(Path.GetTempPath(), "codex-a5-ui-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var report = new List<string>();
    try
    {
      Exercise(runtime, root, report);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a5-ui-self-test.log"), report);
    }
    catch (Exception error)
    {
      report.Add("FAIL " + error);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a5-ui-self-test.log"), report);
      throw;
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previousContext);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(root).StartsWith("codex-a5-ui-fixture-", StringComparison.Ordinal) &&
        (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0, "Unexpected fixture cleanup path.");
      Directory.Delete(root, recursive: true);
    }
  }

  private static void Exercise(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var library = Path.Combine(root, "library");
    Directory.CreateDirectory(library);
    var paths = CreatePictures(library);
    var store = new SettingsStore(Path.Combine(root, "manager-settings.json"));
    store.Save(new AppSettings
    {
      LibraryPath = library, StartWithWindows = true, SidebarFraction = 0.22, LibraryFraction = 0.65,
      LocalWallpaperPaths = paths.ToList(),
      ExtensionData = new() { ["fixtureUnrelated"] = JsonSerializer.SerializeToElement("preserve") },
    });
    var calls = new List<string>();
    var reads = new Dictionary<string, TaskCompletionSource<ProcessResult>>(StringComparer.Ordinal);
    var host = new HeldWallpaperHost();
    var uiThread = Environment.CurrentManagedThreadId;
    async Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      Require(Environment.CurrentManagedThreadId == uiThread, "A service request left the UI thread.");
      Require(script == runtime.ManagerCommandScript, "The UI requested a client lifecycle script.");
      var action = Argument(args, "-Action");
      calls.Add(action);
      if (action == "ReadTheme" && reads.TryGetValue(Argument(args, "-ThemeId"), out var pending))
      {
        var result = await pending.Task.WaitAsync(token);
        Require(Environment.CurrentManagedThreadId == uiThread, "A theme continuation left the UI thread.");
        return result;
      }
      object response = action switch
      {
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fake-package", "ChatGPT.exe") } },
        "SetWallpaper" => new { themeId = "fixture", name = "Fixture wallpaper", mediaType = "image", mediaPath = Argument(args, "-Path") },
        "ReadTheme" => new { themeId = "saved", name = "Saved fixture", mediaType = "image", mediaPath = paths[2] },
        "Pause" => new { paused = true },
        _ => throw new InvalidOperationException("Unexpected fake command: " + action),
      };
      return new ProcessResult(0, JsonSerializer.Serialize(response), string.Empty);
    }

    var nativeRoot = Path.Combine(root, "fake-native-cache");
    using var service = new DreamSkinService(runtime, Execute, host, nativeRoot);
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false);
    model.PropertyChanged += (_, _) => Require(Environment.CurrentManagedThreadId == uiThread,
      "View-model notifications left the UI dispatcher.");
    Pump(model.InitializeAsync(), "initialize private library");
    Pump(model.ThumbnailsReady, "private image thumbnails");
    Require(model.Wallpapers.Count == paths.Length && model.Wallpapers.All(card =>
      card.Thumbnail is Media.ImageSource { IsFrozen: true }), "Private images did not produce frozen WPF thumbnails.");
    var cards = paths.Select(path => model.Wallpapers.Single(card => card.Item.Path == path)).ToArray();
    var window = new ManagerWindow(model, minimized: false, enableTray: false, previewCacheRoot: Path.Combine(root, "preview-cache"));
    var view = window.RootView;
    // Render content independently of the hidden Window's inherited visibility.
    // Root resources and the same view model remain attached to the real controls.
    window.Content = null;
    view.DataContext = model;
    Wpf.Documents.TextElement.SetFontFamily(view, window.FontFamily);
    Wpf.Documents.TextElement.SetFontSize(view, window.FontSize);
    Wpf.Documents.TextElement.SetForeground(view, window.Foreground);
    view.UseLayoutRounding = window.UseLayoutRounding;
    view.SnapsToDevicePixels = window.SnapsToDevicePixels;
    if (view is Controls.Panel rootPanel) rootPanel.Background = window.Background;
    try
    {
      Layout(view, new Wpf.Size(1280, 800));
      Transactions(model, window, view, cards, host, calls, reads, nativeRoot, report);
      LibraryAndSettings(model, store, cards, host, calls, report);
      ViewInteractions(model, window, view, store, host, calls, report);
      RenderLayouts(model, window, view, store, host, calls, report);
      Require(!window.IsVisible && calls.All(action => action is "NativeClientInfo" or "SetWallpaper" or "Pause" or "ReadTheme"),
        "The fixture showed a window or requested a client lifecycle operation.");
      Require(new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero,
        "The hidden WPF fixture unexpectedly created a native manager window.");
    }
    finally
    {
      model.Dispose();
      DisposeWindow(window);
      DisposeWindow(window);
      DrainDispatcher();
      Require(!window.IsVisible, "Repeated fixture cleanup showed the window.");
    }
  }

  private static void Transactions(ManagerViewModel model, ManagerWindow window, Wpf.FrameworkElement view,
    WallpaperCard[] cards, HeldWallpaperHost host, List<string> calls,
    Dictionary<string, TaskCompletionSource<ProcessResult>> reads, string nativeRoot, List<string> report)
  {
    var initialTouches = host.Touches;
    model.SelectedWallpaper = cards[0]; model.RevealPercent = 23; model.FitMode = WallpaperFitMode.Fit;
    model.RefreshStatus();
    Require(model.RevealPercent == 23 && model.FitMode == WallpaperFitMode.Fit && calls.Count == 0 &&
      host.Touches == initialTouches && !Directory.Exists(nativeRoot), "Selection, draft editing or polling applied/persisted wallpaper.");
    var fitModes = Enum.GetValues<WallpaperFitMode>();
    Require(fitModes.Length == 7 && ManagerViewModel.FitChoices.Select(choice => choice.Value).SequenceEqual(fitModes),
      "The seven image-fit choices are incomplete or misordered.");
    foreach (var mode in fitModes) { model.FitMode = mode; Require(model.FitMode == mode, "A fit draft was not accepted."); }
    model.FitMode = WallpaperFitMode.Fit;
    Require(host.Touches == initialTouches && calls.Count == 0, "Changing fit applied wallpaper.");
    report.Add("PASS selection, all seven fit modes, reveal drafts and status polling do not apply");

    host.HoldNext();
    var applying = model.ApplyAsync();
    Pump(host.Entered, "first apply entry");
    Require(host.RequestedMedia == cards[0].Item.Path && host.RequestedPresentation == new WallpaperPresentation(23, WallpaperFitMode.Fit),
      "Apply did not capture the clicked selection.");
    RequirePendingEditors(view, model);
    var touches = host.Touches; var commandCount = calls.Count;
    model.SelectedWallpaper = cards[1]; model.RevealPercent = 41; model.FitMode = WallpaperFitMode.Fill;
    model.RefreshStatus();
    Pump(model.ApplyAsync(), "duplicate apply guard");
    Require(host.Attempts == 1 && host.Touches == touches && calls.Count == commandCount, "A pending apply accepted another request.");
    host.Release(); Pump(applying, "first apply completion");
    Require(host.Media == cards[0].Item.Path && host.RevealPercent == 23 && host.FitMode == WallpaperFitMode.Fit,
      "An in-flight apply adopted a newer unsent draft.");
    Require(model.SelectedWallpaper == cards[1] && model.RevealPercent == 41 && model.FitMode == WallpaperFitMode.Fill && model.CanApply,
      "Apply completion overwrote or disabled the newer draft.");
    using (var preferences = JsonDocument.Parse(File.ReadAllText(Path.Combine(nativeRoot, "preferences.json"))))
      Require(preferences.RootElement.GetProperty("revealPercent").GetInt32() == 23 &&
        preferences.RootElement.GetProperty("fit").GetString() == "Fit", "Saved presentation adopted an unsent draft.");
    report.Add("PASS pending Apply snapshot, editor availability and duplicate suppression");

    var commits = host.Commits;
    host.HoldNext(); applying = model.ApplyAsync(); Pump(host.Entered, "apply before pause");
    Pump(model.TogglePauseAsync(), "pause"); Pump(applying, "paused apply cancellation");
    Require(host.Cancellations == 1 && host.Commits == commits && host.IsPaused && host.Media == cards[0].Item.Path &&
      model.SelectedWallpaper == cards[1] && model.RevealPercent == 41, "Pause failed to cancel or discarded wallpaper/draft.");
    Pump(model.TogglePauseAsync(), "resume");
    Require(host.IsActive && !host.IsPaused, "Resume did not restore existing wallpaper.");
    host.HoldNext(); applying = model.ApplyAsync(); Pump(host.Entered, "apply before remove");
    Pump(model.RemoveAsync(), "remove"); Pump(applying, "removed apply cancellation");
    Require(host.Cancellations == 2 && host.Commits == commits && !host.IsActive && host.Media is null &&
      model.SelectedWallpaper == cards[1] && model.RevealPercent == 41, "Remove resurrected wallpaper or discarded the draft.");
    Pump(model.ApplyAsync(), "reapply before restore"); commits = host.Commits;
    model.SelectedWallpaper = cards[0]; model.RevealPercent = 31;
    host.HoldNext(); applying = model.ApplyAsync(); Pump(host.Entered, "apply before restore");
    var restoring = model.RestoreAsync();
    Require(model.SelectedWallpaper is null && model.RevealPercent == 25 && model.FitMode == WallpaperFitMode.Fill,
      "Restore did not immediately clear the previous draft.");
    model.SelectedWallpaper = cards[3]; model.RevealPercent = 9; model.FitMode = WallpaperFitMode.Fit;
    Pump(restoring, "restore"); Pump(applying, "restored apply cancellation"); model.RefreshStatus();
    Require(host.Cancellations == 3 && host.Commits == commits && !host.IsActive && host.Media is null &&
      model.SelectedWallpaper == cards[3] && model.RevealPercent == 9 && model.FitMode == WallpaperFitMode.Fit,
      "Restore completion or polling overwrote the newly edited draft.");
    report.Add("PASS Pause/Remove/Restore cancel in-flight application and preserve newer drafts");

    touches = host.Touches; commandCount = calls.Count;
    Pump(model.SelectSavedThemeAsync(new SavedTheme("saved", "Saved fixture", WallpaperKind.Image)), "saved preview");
    Require(model.SelectedWallpaper?.Item.Path == cards[2].Item.Path && host.Touches == touches &&
      calls.Skip(commandCount).SequenceEqual(new[] { "ReadTheme" }) && model.DraftPresentation == WallpaperPresentation.Default,
      "An unconfigured saved theme applied immediately or inherited another wallpaper's presentation.");
    foreach (var olderFirst in new[] { true, false })
    {
      var oldId = "older-" + olderFirst; var newId = "newer-" + olderFirst;
      var oldGate = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
      var newGate = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
      reads.Add(oldId, oldGate); reads.Add(newId, newGate);
      var previous = model.SelectedWallpaper;
      var oldTask = model.SelectSavedThemeAsync(new SavedTheme(oldId, "Older", WallpaperKind.Image));
      var newTask = model.SelectSavedThemeAsync(new SavedTheme(newId, "Newer", WallpaperKind.Image));
      Require(!oldTask.IsCompleted && !newTask.IsCompleted, "Saved-theme reads were not genuinely concurrent.");
      if (olderFirst)
      {
        oldGate.SetResult(ThemeResult(oldId, cards[4])); Pump(oldTask, "older saved read first");
        Require(model.SelectedWallpaper == previous, "The older choice stole the pending newer choice.");
        newGate.SetResult(ThemeResult(newId, cards[5])); Pump(newTask, "newer saved read last");
      }
      else
      {
        newGate.SetResult(ThemeResult(newId, cards[5])); Pump(newTask, "newer saved read first");
        oldGate.SetResult(ThemeResult(oldId, cards[4])); Pump(oldTask, "older saved read last");
      }
      Require(model.SelectedWallpaper?.Item.Path == cards[5].Item.Path && host.Touches == touches,
        "The newest saved-theme choice lost the race or applied immediately.");
      reads.Remove(oldId); reads.Remove(newId);
    }
    report.Add("PASS saved previews and both concurrent-read completion orders");
    SavedReadsDuringRefreshAndNavigation(model, view, cards, host, calls, reads, report);
    // The refresh intentionally replaced every card. Later interaction checks
    // must select those current UI objects, not detached pre-refresh cards.
    for (var index = 0; index < cards.Length; index++)
      cards[index] = model.Wallpapers.Single(card => card.Item.Path == cards[index].Item.Path);

    model.SelectedWallpaper = cards[2]; Pump(model.ApplyAsync(), "baseline before failure");
    commits = host.Commits; var reveal = host.RevealPercent; var fit = host.FitMode;
    model.SelectedWallpaper = cards[3]; model.RevealPercent = 15;
    host.HoldNext(); applying = model.ApplyAsync(); Pump(host.Entered, "delayed failing apply");
    model.SelectedWallpaper = cards[4]; model.RevealPercent = 37; model.FitMode = WallpaperFitMode.Fill;
    host.FailNext = true; host.Release(); Pump(applying, "failed apply after new draft");
    Require(model.IsErrorMessage && model.Message.Contains("上次应用失败", StringComparison.Ordinal) &&
      model.Message.Contains("Fixture media failed", StringComparison.Ordinal), "A newer draft hid the preceding failure.");
    Require(model.SelectedWallpaper == cards[4] && model.RevealPercent == 37 && model.FitMode == WallpaperFitMode.Fill && model.CanApply &&
      host.Commits == commits && host.Media == cards[2].Item.Path && host.RevealPercent == reveal && host.FitMode == fit,
      "Failed media replaced current wallpaper or changed the next draft.");
    report.Add("PASS delayed Apply failure remains visible without replacing current wallpaper or draft");
  }

  private static void LibraryAndSettings(ManagerViewModel model, SettingsStore store, WallpaperCard[] cards,
    HeldWallpaperHost host, List<string> calls, List<string> report)
  {
    var touches = host.Touches; var count = calls.Count;
    var original = File.ReadAllBytes(cards[0].Item.Path);
    GroupReloadCannotOverwriteError(model, report);
    Pump(model.CreateGroupAsync("Fixture group", cards[0]), "create group");
    var group = model.Groups.Single(item => item.Name == "Fixture group");
    Require(group.IsCustom && store.Load().LibraryGroups.Single(item => item.Id == group.Id).WallpaperKeys.Contains(cards[0].Item.Path,
      StringComparer.OrdinalIgnoreCase), "Creating a group lost its initial reference.");
    Pump(model.RenameGroupAsync(group, "Renamed fixture"), "rename group");
    group = model.Groups.Single(item => item.Id == group.Id);
    Require(group.Name == "Renamed fixture", "Group rename was not persisted.");
    foreach (var builtIn in model.Groups.Where(item => !item.IsCustom).ToArray())
    {
      var renamed = "Fixture " + builtIn.Name;
      Pump(model.RenameGroupAsync(builtIn, renamed), "rename built-in group");
      Require(!model.IsErrorMessage && model.Groups.Any(item => item.Id == builtIn.Id && item.Name == renamed && !item.IsCustom),
        "Built-in group rename changed its identity or was not persisted.");
      Pump(model.RenameGroupAsync(model.Groups.Single(item => item.Id == builtIn.Id), builtIn.Name), "restore built-in name");
      Require(!model.IsErrorMessage && model.Groups.Any(item => item.Id == builtIn.Id && item.Name == builtIn.Name),
        "The original built-in group name could not be restored.");
      Pump(model.DeleteGroupAsync(builtIn), "reject built-in deletion");
      Require(model.IsErrorMessage && model.Groups.Any(item => item.Id == builtIn.Id), "Built-in group deletion was accepted.");
    }
    Pump(model.RemoveFromGroupAsync(cards[0], group), "remove membership");
    Require(!store.Load().LibraryGroups.Single(item => item.Id == group.Id).WallpaperKeys.Contains(cards[0].Item.Path,
      StringComparer.OrdinalIgnoreCase), "Group removal retained the reference.");
    Pump(model.AddToGroupAsync(cards[0], group), "restore membership");
    Pump(model.DeleteGroupAsync(group), "delete custom group");
    Require(model.Groups.All(item => item.Id != group.Id) && File.ReadAllBytes(cards[0].Item.Path).SequenceEqual(original),
      "Group deletion removed wallpaper media or retained the group.");
    Require(host.Touches == touches && calls.Count == count, "Group editing changed live wallpaper.");

    model.SelectedWallpaper = cards[0]; Pump(model.ApplyAsync(), "apply before reference removal");
    touches = host.Touches; count = calls.Count;
    Pump(model.RemoveLibraryItemAsync(cards[0]), "remove library reference");
    Require(model.SelectedWallpaper is null && File.ReadAllBytes(cards[0].Item.Path).SequenceEqual(original) &&
      store.Load().ExcludedWallpaperKeys.Contains(cards[0].Item.Path, StringComparer.OrdinalIgnoreCase) &&
      host.IsActive && host.Media == cards[0].Item.Path && host.Touches == touches && calls.Count == count,
      "Reference removal changed the file or active wallpaper.");
    model.SelectedWallpaper = cards[1];
    report.Add("PASS custom/built-in group rules and reference removal preserve media and live wallpaper");

    var selected = model.SelectedWallpaper; var draft = new WallpaperPresentation(model.RevealPercent, model.FitMode);
    model.IsSettingsPage = true; model.IsSettingsPage = false;
    Require(model.SelectedWallpaper == selected && model.RevealPercent == draft.RevealPercent && model.FitMode == draft.Fit,
      "Page navigation discarded the pending draft.");
    model.SaveLayout(0.24, 0.62);
    var saved = store.Load();
    Require(Math.Abs(saved.SidebarFraction - 0.24) < 0.0001 && Math.Abs(saved.LibraryFraction - 0.62) < 0.0001 &&
      saved.LibraryPath == model.LibraryPath && saved.StartWithWindows && saved.ExtensionData?["fixtureUnrelated"].GetString() == "preserve",
      "Saving divider proportions failed or modified unrelated settings.");
    model.ResetLayout();
    Require(Math.Abs(model.SidebarFraction - 0.18) < 0.0001 && Math.Abs(model.LibraryFraction - 54d / 82d) < 0.0001,
      "Reset did not restore default pane proportions.");
    var previousWidth = model.CardWidth;
    var before = File.ReadAllBytes(store.SettingsPath);
    using (new FileStream(store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read)) model.CardWidth = 300;
    Require(model.CardWidth == previousWidth && model.IsErrorMessage && File.ReadAllBytes(store.SettingsPath).SequenceEqual(before),
      "A failed settings save changed the visible value or persisted a partial update.");
    model.CardWidth = 300; model.CloseToTray = false;
    saved = store.Load();
    Require(saved.WallpaperCardWidth == 300 && !saved.MinimizeToTrayOnClose && saved.StartWithWindows,
      "Card size or close behavior did not persist, or changed startup settings.");
    model.CardWidth = 226; model.CloseToTray = true; model.ClearMessage();
    Require(host.Touches == touches && calls.Count == count, "Settings or page navigation applied wallpaper.");
    report.Add("PASS page draft preservation, pane proportions, settings rollback and persistence");
  }

  private static void SavedReadsDuringRefreshAndNavigation(ManagerViewModel model, Wpf.FrameworkElement view,
    WallpaperCard[] cards, HeldWallpaperHost host, List<string> calls,
    Dictionary<string, TaskCompletionSource<ProcessResult>> reads, List<string> report)
  {
    var touches = host.Touches; var count = calls.Count;
    model.IsSettingsPage = false;
    var original = model.Wallpapers.Single(card => card.Item.Path == cards[1].Item.Path);
    model.SelectedWallpaper = original;
    Layout(view, new Wpf.Size(1280, 800));
    var list = Named<Controls.ListBox>(view, "WallpaperItems");
    Require(ReferenceEquals(list.SelectedItem, original), "The real wallpaper binding tree did not select the refresh fixture.");
    var refreshGate = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    reads.Add("saved-during-refresh", refreshGate);
    var reading = model.SelectSavedThemeAsync(new SavedTheme("saved-during-refresh", "Refresh result", WallpaperKind.Image));
    Require(!reading.IsCompleted, "The saved-theme refresh regression did not suspend its read.");
    Pump(model.ReloadLibraryAsync(), "library refresh during saved-theme read");
    Pump(model.ThumbnailsReady, "refreshed thumbnails during saved-theme read");
    Layout(view, new Wpf.Size(1280, 800));
    var retained = model.Wallpapers.Single(card => card.Item.Path == original.Item.Path);
    Require(ReferenceEquals(original, retained) && ReferenceEquals(list.SelectedItem, retained) &&
      ReferenceEquals(model.SelectedWallpaper, retained), "A no-op refresh replaced the existing selected card or broke its real control binding.");
    refreshGate.SetResult(ThemeResult("saved-during-refresh", cards[6]));
    Pump(reading, "saved-theme read after incremental refresh");
    reads.Remove("saved-during-refresh");
    Require(model.SelectedWallpaper?.Item.Path == cards[6].Item.Path && model.DraftPresentation == WallpaperPresentation.Default,
      "Incremental refresh invalidated the pending saved-theme request or leaked another wallpaper's settings.");
    report.Add("PASS incremental wallpaper-tree refresh retains the selected card and pending saved-theme request");

    model.IsSettingsPage = true;
    var navigationGate = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    reads.Add("saved-during-navigation", navigationGate);
    reading = model.SelectSavedThemeAsync(new SavedTheme("saved-during-navigation", "Navigation result", WallpaperKind.Image));
    Require(!reading.IsCompleted && !model.IsSettingsPage, "Saved-theme selection did not start its library navigation before awaiting the read.");
    Click(Named<Controls.Button>(view, "SettingsButton")); Layout(view, new Wpf.Size(1280, 800));
    Require(model.IsSettingsPage, "The user navigation fixture did not open settings during the pending read.");
    navigationGate.SetResult(ThemeResult("saved-during-navigation", cards[7]));
    Pump(reading, "saved-theme completion after navigation");
    reads.Remove("saved-during-navigation");
    Require(model.IsSettingsPage && model.SelectedWallpaper?.Item.Path == cards[7].Item.Path &&
      model.DraftPresentation == WallpaperPresentation.Default, "A delayed saved-theme result forced navigation away from settings or leaked presentation.");
    Require(host.Touches == touches && calls.Skip(count).SequenceEqual(new[] { "ReadTheme", "ReadTheme" }),
      "Saved-theme refresh/navigation caused a live wallpaper operation.");
    Click(Named<Controls.Button>(view, "BackToLibraryButton")); Layout(view, new Wpf.Size(1280, 800));
    report.Add("PASS saved-theme completion preserves settings navigation made while its read was pending");
  }

  private static void GroupReloadCannotOverwriteError(ManagerViewModel model, List<string> report)
  {
    // Hold only this real operation's captured UI continuation. Disk enumeration
    // still runs normally, and the model gets no testing hook or substituted scan.
    // Releasing the continuation after the second request fixes the race ordering.
    var previous = SynchronizationContext.Current ?? throw new InvalidOperationException("Missing UI fixture context.");
    using var pendingReload = new DeferredUiContext(previous);
    Task first;
    try
    {
      SynchronizationContext.SetSynchronizationContext(pendingReload);
      first = model.CreateGroupAsync("Concurrent group fixture");
    }
    finally { SynchronizationContext.SetSynchronizationContext(previous); }
    Require(!first.IsCompleted, "The group regression did not suspend the first operation's library reload.");
    Pump(model.CreateGroupAsync("Concurrent group fixture"), "duplicate group while first reload is pending");
    var latestError = model.Message;
    Require(model.IsErrorMessage && !string.IsNullOrWhiteSpace(latestError) && !first.IsCompleted,
      "The duplicate group did not fail before the first reload completed.");
    pendingReload.Release();
    Pump(first, "older group reload completion after duplicate error");
    Require(model.IsErrorMessage && model.Message == latestError,
      "An older group reload completion replaced the newer duplicate-name error.");
    var created = model.Groups.Single(group => group.Name == "Concurrent group fixture");
    Pump(model.DeleteGroupAsync(created), "remove concurrent group fixture");
    Pump(model.ThumbnailsReady, "images after concurrent group fixture");
    report.Add("PASS older group reload completion cannot overwrite a newer duplicate-name error");
  }

  private static void RequireDisplayedChoice(Controls.ComboBox box, string expected)
  {
    box.ApplyTemplate(); box.UpdateLayout(); DrainDispatcher();
    var presenter = box.Template.FindName("SelectionPresenter", box) as Controls.ContentPresenter
      ?? throw new InvalidOperationException("The ComboBox has no actual selection presenter.");
    presenter.ApplyTemplate(); presenter.UpdateLayout(); DrainDispatcher();
    var rendered = Descendants(presenter).OfType<Controls.TextBlock>().Select(text => text.Text).ToArray();
    Require(rendered.Contains(expected, StringComparer.Ordinal) && !rendered.Any(text =>
      text.Contains("FitChoice", StringComparison.Ordinal) || text.Contains("UiChoice", StringComparison.Ordinal)),
      $"ComboBox does not render label '{expected}': {string.Join(" | ", rendered)}");
  }

  private static void RequirePendingEditors(Wpf.FrameworkElement view, ManagerViewModel model)
  {
    DrainDispatcher();
    Require(model.IsApplying && !model.CanApply && model.CanPause, "Pending apply availability is incorrect.");
    Require(!Named<Controls.Button>(view, "ApplyButton").IsEnabled, "Apply remained enabled while pending.");
    foreach (var name in new[] { "PauseButton", "RemoveButton", "RestoreButton", "RevealEditor", "RevealSlider", "FitSelector",
      "GroupsList", "WallpaperItems", "ImportButton", "WallpaperEngineButton" })
      Require(Named<Wpf.UIElement>(view, name).IsEnabled, name + " was disabled during Apply.");
  }

  private static void ViewInteractions(ManagerViewModel model, ManagerWindow window, Wpf.FrameworkElement view,
    SettingsStore store, HeldWallpaperHost host, List<string> calls, List<string> report)
  {
    var touches = host.Touches; var count = calls.Count;
    model.IsSettingsPage = false; model.LibraryExpanded = true;
    Pump(model.ThumbnailsReady, "images before view interactions");
    Layout(view, new Wpf.Size(1280, 800));
    var editor = Named<InlineEditText>(view, "RevealEditor");
    var slider = Named<Controls.Slider>(view, "RevealSlider");
    Require(!editor.IsEditing && editor.Suffix == "%" && !editor.IsDoubleClickRequired,
      "Reveal percentage is not a single-click inline editor.");
    var originalReveal = model.RevealPercent;
    var originalBounds = Bounds(view, editor);
    editor.BeginEdit(); editor.Editor.Text = "12";
    Require(editor.IsEditing && model.RevealPercent == originalReveal, "Typing percentage prematurely committed the draft.");
    Layout(view, new Wpf.Size(1280, 800));
    Require(CloseRect(originalBounds, Bounds(view, editor)), "The percentage editor moved its surrounding layout.");
    editor.CancelEdit(); DrainDispatcher();
    Require(!editor.IsEditing && model.RevealPercent == originalReveal && editor.Text == originalReveal.ToString(),
      "Cancel changed the percentage or left its editor open.");
    editor.BeginEdit(); editor.Editor.Text = "20";
    Require(editor.CommitEdit(), "A valid percentage was rejected."); DrainDispatcher();
    Require(!editor.IsEditing && model.RevealPercent == 20 && slider.Value == 20,
      "Inline commit did not synchronize the percentage and slider.");
    editor.BeginEdit(); editor.Editor.Text = "26";
    editor.Editor.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
      System.Windows.Input.Keyboard.PrimaryDevice, Environment.TickCount, editor.Editor, slider)
      { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
    DrainDispatcher();
    Require(!editor.IsEditing && model.RevealPercent == 26, "Leaving the inline editor did not commit its value.");
    foreach (var invalid in new[] { "101", "-1", "abc" })
    {
      editor.BeginEdit(); editor.Editor.Text = invalid;
      Require(!editor.CommitEdit(), "Invalid inline input returned success: " + invalid);
      DrainDispatcher();
      Require(model.RevealPercent == 26 && model.IsErrorMessage && editor.IsEditing && editor.Editor.Text == invalid,
        "Invalid inline input changed the draft or discarded the typed value.");
      var error = model.Message; var invalidTouches = host.Touches; var invalidCalls = calls.Count;
      Click(Named<Controls.Button>(view, "ApplyButton")); DrainDispatcher();
      Require(host.Touches == invalidTouches && calls.Count == invalidCalls && !model.IsApplying &&
        model.IsErrorMessage && model.Message == error && editor.IsEditing && editor.Editor.Text == invalid,
        "Apply committed the old percentage or hid invalid inline input.");
      editor.CancelEdit(); DrainDispatcher();
      Require(!editor.IsEditing && editor.Text == "26" && model.RevealPercent == 26, "Cancel did not restore the valid percentage display.");
    }
    model.ClearMessage();
    slider.SetCurrentValue(System.Windows.Controls.Primitives.RangeBase.ValueProperty, 31d); DrainDispatcher();
    Require(model.RevealPercent == 31 && editor.Text == "31", "Slider editing did not synchronize the percentage draft.");
    Require(!slider.IsKeyboardFocusWithin, "The offscreen slider unexpectedly gained keyboard focus.");
    slider.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, 120)
      { RoutedEvent = System.Windows.Input.Mouse.MouseWheelEvent });
    Require(model.RevealPercent == 31, "Unfocused wheel scrolling changed the percentage.");
    var fit = Named<Controls.ComboBox>(view, "FitSelector");
    foreach (var mode in Enum.GetValues<WallpaperFitMode>())
    {
      fit.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, mode); DrainDispatcher();
      Require(model.FitMode == mode, "The fit selector did not update the matching draft mode.");
      RequireDisplayedChoice(fit, ManagerViewModel.FitChoices.Single(choice => choice.Value == mode).Label);
    }
    Require(host.Touches == touches && calls.Count == count, "Inline, slider or fit editing applied wallpaper.");
    report.Add("PASS inline percentage commit/cancel/leave/range, focus-aware wheel and seven bound fit choices");

    Pump(model.CreateGroupAsync("Inline group"), "create inline rename fixture");
    var group = model.Groups.Single(item => item.Name == "Inline group");
    Layout(view, new Wpf.Size(1280, 800));
    var groups = Named<Controls.ListBox>(view, "GroupsList");
    InlineEditText GroupEditor(string id) => Descendants(groups).OfType<InlineEditText>()
      .Single(control => control.DataContext is LibraryGroup candidate && candidate.Id == id);
    foreach (var system in model.Groups.Where(item => !item.IsCustom))
    {
      var systemEditor = GroupEditor(system.Id);
      systemEditor.BeginEdit();
      Require(systemEditor.IsEditable && systemEditor.IsEditing, "A built-in group did not allow inline rename.");
      systemEditor.Editor.Text = "Discarded system name";
      systemEditor.CancelEdit();
      Require(!systemEditor.IsEditing && model.Groups.Any(item => item.Id == system.Id && item.Name == system.Name),
        "Cancelling a built-in group rename changed its name or identity.");
    }
    var groupEditor = GroupEditor(group.Id);
    Require(groupEditor.IsEditable && groupEditor.IsDoubleClickRequired, "Custom group rename is not a double-click editor.");
    groupEditor.BeginEdit(); groupEditor.Editor.Text = "Discarded name"; groupEditor.CancelEdit();
    Require(store.Load().LibraryGroups.Single(item => item.Id == group.Id).Name == "Inline group", "Cancel persisted a group rename.");
    groupEditor.BeginEdit(); groupEditor.Editor.Text = "Inline renamed"; groupEditor.CommitEdit();
    PumpUntil(() => model.Groups.Any(item => item.Id == group.Id && item.Name == "Inline renamed"), "inline group rename");
    Require(store.Load().LibraryGroups.Single(item => item.Id == group.Id).Name == "Inline renamed", "Inline rename did not persist.");
    Pump(model.ReloadLibraryAsync(), "settle inline rename reload");
    Pump(model.DeleteGroupAsync(model.Groups.Single(item => item.Id == group.Id)), "remove inline group fixture");
    Pump(model.ThumbnailsReady, "images after inline group fixture");
    Require(host.Touches == touches && calls.Count == count, "Inline group editing changed live wallpaper.");
    report.Add("PASS custom/built-in inline rename/cancel and built-in delete protection");

    var selected = model.SelectedWallpaper; var reveal = model.RevealPercent; var modeBefore = model.FitMode;
    Click(Named<Controls.Button>(view, "SettingsButton")); Layout(view, new Wpf.Size(1280, 800));
    Require(model.IsSettingsPage && Named<Wpf.FrameworkElement>(view, "SettingsPage").Visibility == Wpf.Visibility.Visible,
      "The settings button did not switch pages.");
    Named<Controls.ComboBox>(view, "CardSizeSelector").SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, 300);
    Named<Controls.ComboBox>(view, "CloseBehaviorSelector").SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, false);
    DrainDispatcher();
    Require(model.CardWidth == 300 && store.Load().WallpaperCardWidth == 300 && !model.CloseToTray && !store.Load().MinimizeToTrayOnClose,
      "Bound settings selectors did not persist their values.");
    RequireDisplayedChoice(Named<Controls.ComboBox>(view, "CardSizeSelector"), "大");
    RequireDisplayedChoice(Named<Controls.ComboBox>(view, "CloseBehaviorSelector"), "退出管理器");
    Named<Controls.ComboBox>(view, "CardSizeSelector").SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, 226);
    Named<Controls.ComboBox>(view, "CloseBehaviorSelector").SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, true);
    DrainDispatcher();
    RequireDisplayedChoice(Named<Controls.ComboBox>(view, "CardSizeSelector"), "中");
    RequireDisplayedChoice(Named<Controls.ComboBox>(view, "CloseBehaviorSelector"), "隐藏到托盘");
    Click(Named<Controls.Button>(view, "BackToLibraryButton")); Layout(view, new Wpf.Size(1280, 800));
    Require(!model.IsSettingsPage && model.SelectedWallpaper == selected && model.RevealPercent == reveal && model.FitMode == modeBefore &&
      host.Touches == touches && calls.Count == count && store.Load().StartWithWindows,
      "Settings navigation changed the wallpaper draft, startup setting or live state.");
    var toggle = Named<Controls.Primitives.ToggleButton>(view, "LibraryTitleToggle");
    toggle.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, false); DrainDispatcher();
    Require(!model.LibraryExpanded && groups.Visibility == Wpf.Visibility.Collapsed, "Library collapse did not hide groups.");
    toggle.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, true); DrainDispatcher();
    Require(model.LibraryExpanded && groups.Visibility == Wpf.Visibility.Visible, "Library expansion did not restore groups.");
    model.ClearMessage();
    report.Add("PASS settings navigation, bound options and collapsible library preserve the draft and live state");
  }

  private static void RenderLayouts(ManagerViewModel model, ManagerWindow window, Wpf.FrameworkElement view,
    SettingsStore store, HeldWallpaperHost host, List<string> calls, List<string> report)
  {
    var touches = host.Touches; var count = calls.Count;
    var grid = (Controls.Grid)view;
    var columns = new[] { grid.ColumnDefinitions[0], grid.ColumnDefinitions[2], grid.ColumnDefinitions[4] };
    Named<InlineEditText>(view, "RevealEditor").CancelEdit();
    model.IsSettingsPage = false; model.LibraryExpanded = true; model.ClearMessage();
    Pump(model.ThumbnailsReady, "layout image completion");
    Pump(window.PreviewReady, "load shared preview");
    var wideColumns = 0;
    foreach (var size in new[] { new Wpf.Size(1060, 800), new Wpf.Size(2200, 1000), new Wpf.Size(1200, 800) })
    {
      window.RestorePaneLayout(); Layout(view, size);
      foreach (var column in columns)
        Require(column.ActualWidth >= column.MinWidth - 1 && column.ActualWidth > 0, "A pane violated its minimum width.");
      foreach (var name in new[] { "SidebarSplitter", "PreviewSplitter" })
      {
        var splitter = Named<Controls.GridSplitter>(view, name);
        Require(splitter.IsEnabled && splitter.IsHitTestVisible && splitter.ActualWidth > 0 &&
          splitter.ResizeDirection == Controls.GridResizeDirection.Columns, "A pane divider cannot be dragged.");
      }
      var items = Named<Controls.ListBox>(view, "WallpaperItems");
      var panel = Descendants(items).OfType<ResponsiveWallpaperPanel>().Single();
      var rectangles = panel.Children.OfType<Wpf.FrameworkElement>().Select(child =>
        child.TransformToAncestor(panel).TransformBounds(new Wpf.Rect(child.RenderSize))).ToArray();
      Require(rectangles.Length == model.Wallpapers.Count && rectangles.Length > 0 && rectangles.All(rect =>
        rect.Width > 0 && rect.Left >= -1 && rect.Right <= panel.ActualWidth + 1), "Wallpaper cards overflow the actual center pane.");
      Require(Descendants(items).OfType<Controls.Image>().Where(image => image.DataContext is WallpaperCard)
        .All(image => image.Stretch == Media.Stretch.Uniform && image.Source is not null), "A card crops or loses its complete thumbnail.");
      var rowColumns = rectangles.Count(rect => Math.Abs(rect.Top - rectangles[0].Top) < 1);
      if (size.Width == 2200) { wideColumns = rowColumns; Require(rowColumns > 1, "A wide library failed to add columns."); }
      else if (wideColumns > 0) Require(rowColumns < wideColumns, "Narrowing the pane did not reduce card columns.");
    }

    Layout(view, new Wpf.Size(1280, 800));
    columns[0].Width = new Wpf.GridLength(230); columns[1].Width = new Wpf.GridLength(580);
    columns[2].Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star);
    Layout(view, new Wpf.Size(1280, 800));
    Named<Controls.GridSplitter>(view, "SidebarSplitter").RaiseEvent(new Controls.Primitives.DragCompletedEventArgs(20, 0, false)
      { RoutedEvent = Controls.Primitives.Thumb.DragCompletedEvent });
    var total = columns.Sum(column => column.ActualWidth);
    var remaining = columns[1].ActualWidth + columns[2].ActualWidth;
    var saved = store.Load();
    Require(Math.Abs(saved.SidebarFraction - columns[0].ActualWidth / total) < 0.0001 &&
      Math.Abs(saved.LibraryFraction - columns[1].ActualWidth / remaining) < 0.0001 && saved.StartWithWindows &&
      saved.LibraryPath == model.LibraryPath && saved.ExtensionData?["fixtureUnrelated"].GetString() == "preserve",
      "The divider event failed to save proportions or changed unrelated settings.");
    model.ResetLayout(); window.RestorePaneLayout();
    report.Add("PASS WPF pane minimums/draggable dividers, responsive complete thumbnails and saved proportions");

    foreach (var size in new[] { new Wpf.Size(1280, 800), new Wpf.Size(1060, 680) })
    {
      model.IsSettingsPage = false;
      Pump(window.PreviewReady, "load shared preview after navigation");
      window.RestorePaneLayout(); Layout(view, size);
      RequireDisplayedChoice(Named<Controls.ComboBox>(view, "FitSelector"),
        ManagerViewModel.FitChoices.Single(choice => choice.Value == model.FitMode).Label);
      CheckFixedRegions(view, size);
      SaveRendering(view, size, "library", report);
      model.IsSettingsPage = true; Layout(view, size);
      RequireDisplayedChoice(Named<Controls.ComboBox>(view, "CardSizeSelector"), "中");
      RequireDisplayedChoice(Named<Controls.ComboBox>(view, "CloseBehaviorSelector"), "隐藏到托盘");
      var settings = Named<Wpf.FrameworkElement>(view, "SettingsPage");
      var expectedLeft = columns[0].ActualWidth + grid.ColumnDefinitions[1].ActualWidth;
      Require(Math.Abs(Bounds(view, settings).Left - expectedLeft) <= 1 &&
        Math.Abs(Bounds(view, settings).Right - size.Width) <= 1, "Settings do not merge the middle and right panes.");
      var settingsScroll = Named<Controls.ScrollViewer>(view, "SettingsScroll");
      settingsScroll.ScrollToTop(); Layout(view, size);
      SaveRendering(view, size, "settings-top", report);
      var viewport = Descendants(settingsScroll).OfType<Controls.ScrollContentPresenter>().First();
      var cardSelector = Named<Controls.ComboBox>(view, "CardSizeSelector");
      var closeSelector = Named<Controls.ComboBox>(view, "CloseBehaviorSelector");
      var viewportBounds = Bounds(view, viewport);
      var firstTop = Math.Min(Bounds(view, cardSelector).Top, Bounds(view, closeSelector).Top);
      var lastBottom = Math.Max(Bounds(view, cardSelector).Bottom, Bounds(view, closeSelector).Bottom);
      Require(lastBottom - firstTop <= viewportBounds.Height, "Existing settings cannot fit together in their scroll viewport.");
      settingsScroll.ScrollToVerticalOffset(Math.Max(0, settingsScroll.VerticalOffset + firstTop - viewportBounds.Top - 16));
      Layout(view, size); viewportBounds = Bounds(view, viewport);
      foreach (var selector in new[] { cardSelector, closeSelector })
      {
        var bounds = Bounds(view, selector);
        Require(selector.IsEnabled && selector.IsHitTestVisible && bounds.Width > 50 && bounds.Height >= 30 &&
          bounds.Left >= viewportBounds.Left - 1 && bounds.Right <= viewportBounds.Right + 1 &&
          bounds.Top >= viewportBounds.Top - 1 && bounds.Bottom <= viewportBounds.Bottom + 1,
          "An existing settings selector is unreachable after scrolling: " + selector.Name);
      }
      SaveRendering(view, size, "settings", report);
      settingsScroll.ScrollToTop(); Layout(view, size);
      Require(settingsScroll.VerticalOffset < 1, "Settings cannot return to the top after inspecting the original controls.");
    }
    model.IsSettingsPage = false;
    Require(host.Touches == touches && calls.Count == count && !window.IsVisible,
      "Layout/rendering made a live request or showed the window.");
  }

  private static void CheckFixedRegions(Wpf.FrameworkElement view, Wpf.Size size)
  {
    var toolbar = Named<Wpf.FrameworkElement>(view, "LibraryToolbar");
    var status = Named<Wpf.FrameworkElement>(view, "SidebarStatus");
    var items = Named<Controls.ListBox>(view, "WallpaperItems");
    var imports = Bounds(view, Named<Wpf.FrameworkElement>(view, "ImportButton"));
    var engine = Bounds(view, Named<Wpf.FrameworkElement>(view, "WallpaperEngineButton"));
    Require(imports.Right <= engine.Left && Math.Abs(imports.Top - engine.Top) < 1 && imports.Height > 0,
      "Local and Wallpaper Engine imports are not side by side in the fixed toolbar.");
    var title = Bounds(view, Named<Wpf.FrameworkElement>(view, "LibraryTitleToggle"));
    var add = Bounds(view, Named<Wpf.FrameworkElement>(view, "AddGroupButton"));
    Require(title.Right <= add.Left + 1 && Math.Abs(title.Top - add.Top) < 1, "The group plus button is not right of the library title.");
    Require(Bounds(view, status).Bottom <= size.Height && Bounds(view, status).Bottom >= size.Height - 35,
      "Connection status is not fixed at the sidebar bottom.");
    var toolbarBefore = Bounds(view, toolbar); var statusBefore = Bounds(view, status);
    var scroll = Descendants(items).OfType<Controls.ScrollViewer>().First();
    scroll.ScrollToVerticalOffset(150); Layout(view, size);
    Require(CloseRect(toolbarBefore, Bounds(view, toolbar)) && CloseRect(statusBefore, Bounds(view, status)),
      "Scrolling wallpaper moved the import toolbar or sidebar status.");
    scroll.ScrollToTop(); Layout(view, size);
    var apply = Bounds(view, Named<Wpf.FrameworkElement>(view, "ApplyButton"));
    var pause = Bounds(view, Named<Wpf.FrameworkElement>(view, "PauseButton"));
    var remove = Bounds(view, Named<Wpf.FrameworkElement>(view, "RemoveButton"));
    var restore = Bounds(view, Named<Wpf.FrameworkElement>(view, "RestoreButton"));
    Require(apply.Bottom <= pause.Top && remove.Right <= restore.Left, "Wallpaper action buttons overlap.");
    var fit = Named<Wpf.FrameworkElement>(view, "FitSelector");
    Require(Ancestors(fit).OfType<Controls.ScrollViewer>().Any(), "Preview settings cannot scroll in a short window.");
    var labels = Descendants(view).OfType<Controls.TextBlock>().Where(item => item.Visibility == Wpf.Visibility.Visible &&
      Ancestors(item).OfType<Wpf.UIElement>().All(parent => parent.Visibility == Wpf.Visibility.Visible)).Select(item => item.Text);
    Require(!labels.Any(text => text.Contains("点击应用后生效", StringComparison.Ordinal) ||
      text.Contains("支持 PNG", StringComparison.Ordinal) || text.Contains("文字和按钮也会", StringComparison.Ordinal)),
      "Permanent operation or supported-format instructions remain in the new layout.");
  }

  private static void SaveRendering(Wpf.FrameworkElement view, Wpf.Size size, string page, List<string> report)
  {
    var bitmap = new Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, Media.PixelFormats.Pbgra32);
    bitmap.Render(view); bitmap.Freeze();
    var path = Path.Combine(Path.GetTempPath(), $"codex-a5-ui-{page}-{(int)size.Width}x{(int)size.Height}.png");
    using (var stream = File.Create(path))
    {
      var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap)); encoder.Save(stream);
    }
    report.Add("Rendered candidate: " + path);
    var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4]; bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
    int Count(Wpf.Rect region, Func<byte, byte, byte, bool> predicate)
    {
      region.Intersect(new Wpf.Rect(new Wpf.Point(), size));
      if (region.IsEmpty) return 0;
      var count = 0;
      for (var y = (int)Math.Ceiling(region.Top); y < (int)region.Bottom; y += 2)
        for (var x = (int)Math.Ceiling(region.Left); x < (int)region.Right; x += 2)
        {
          var offset = (y * bitmap.PixelWidth + x) * 4;
          if (pixels[offset + 3] > 240 && predicate(pixels[offset + 2], pixels[offset + 1], pixels[offset])) count++;
        }
      return count;
    }
    bool Light(byte r, byte g, byte b) => r > 150 && g > 150 && b > 150;
    var statusText = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "SidebarStatus")), Light);
    Require(statusText > 5, "Rendered sidebar status is blank.");
    if (page == "library")
    {
      var libraryColors = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "WallpaperItems")), FixtureColor);
      var previewColors = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "SmallPreviewFrame")), FixtureColor);
      var toolbarText = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "LibraryToolbar")), Light);
      var apply = Named<Controls.Button>(view, "ApplyButton");
      var ink = ((Media.SolidColorBrush)view.FindResource("OnAccentBrush")).Color;
      var label = Bounds(view, apply);
      label.Inflate(-label.Width / 4, -label.Height / 4);
      var applyText = Count(label, (r, g, b) => Math.Abs(r - ink.R) + Math.Abs(g - ink.G) + Math.Abs(b - ink.B) < 45);
      Require(libraryColors > 40 && previewColors > 40 && toolbarText > 10 && applyText > 3,
        $"Incomplete library render: cards={libraryColors}, preview={previewColors}, toolbar={toolbarText}, Apply={applyText}.");
      report.Add($"PASS rendered library {size}: cards={libraryColors}; preview={previewColors}; toolbar={toolbarText}; Apply={applyText}; status={statusText}");
    }
    else if (page == "settings-top")
    {
      var settingsText = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "SettingsPage")), Light);
      var monitorText = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "AutoGenerateEnabledCheckBox")), Light);
      var durationText = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "GenerationDurationSelector")), Light);
      Require(settingsText > 40 && monitorText > 3 && durationText > 3,
        $"Incomplete settings-top render: text={settingsText}, monitor={monitorText}, duration={durationText}.");
      report.Add($"PASS rendered settings top {size}: text={settingsText}; monitor={monitorText}; duration={durationText}; status={statusText}");
    }
    else
    {
      var settingsText = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "SettingsPage")), Light);
      var cardText = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "CardSizeSelector")), Light);
      var closeText = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "CloseBehaviorSelector")), Light);
      Require(settingsText > 40 && cardText > 3 && closeText > 3,
        $"Incomplete settings render: text={settingsText}, size={cardText}, close={closeText}.");
      report.Add($"PASS rendered settings {size}: text={settingsText}; size={cardText}; close={closeText}; status={statusText}");
    }
  }

  private static bool FixtureColor(byte r, byte g, byte b) =>
    Math.Abs(r - 31) + Math.Abs(g - 74) + Math.Abs(b - 102) < 9 ||
    Math.Abs(r - 107) + Math.Abs(g - 52) + Math.Abs(b - 80) < 9 ||
    Math.Abs(r - 54) + Math.Abs(g - 100) + Math.Abs(b - 77) < 9 ||
    Math.Abs(r - 92) + Math.Abs(g - 69) + Math.Abs(b - 124) < 9 ||
    Math.Abs(r - 222) + Math.Abs(g - 194) + Math.Abs(b - 145) < 9;
  private static Wpf.Rect Bounds(Wpf.FrameworkElement root, Wpf.FrameworkElement item) =>
    item.TransformToAncestor(root).TransformBounds(new Wpf.Rect(item.RenderSize));
  private static bool CloseRect(Wpf.Rect first, Wpf.Rect second) => Math.Abs(first.X - second.X) < 1 &&
    Math.Abs(first.Y - second.Y) < 1 && Math.Abs(first.Width - second.Width) < 1 && Math.Abs(first.Height - second.Height) < 1;
  private static IEnumerable<Wpf.DependencyObject> Ancestors(Wpf.DependencyObject item)
  {
    for (var parent = Media.VisualTreeHelper.GetParent(item); parent is not null; parent = Media.VisualTreeHelper.GetParent(parent))
      yield return parent;
  }
  private static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));

  private static string[] CreatePictures(string root)
  {
    var paths = new List<string>();
    var colors = new[] { Drawing.Color.FromArgb(31, 74, 102), Drawing.Color.FromArgb(107, 52, 80),
      Drawing.Color.FromArgb(54, 100, 77), Drawing.Color.FromArgb(92, 69, 124) };
    for (var index = 0; index < 12; index++)
    {
      var path = Path.Combine(root, $"几何壁纸-{index + 1:00}.png");
      using (var image = new Drawing.Bitmap(index % 3 == 0 ? 360 : 640, index % 3 == 0 ? 640 : 360))
      using (var graphics = Drawing.Graphics.FromImage(image))
      using (var light = new Drawing.SolidBrush(Drawing.Color.FromArgb(222, 194, 145)))
      using (var dark = new Drawing.SolidBrush(Drawing.Color.FromArgb(32, 40, 52)))
      {
        graphics.Clear(colors[index % colors.Length]);
        graphics.FillEllipse(light, image.Width / 5, image.Height / 6, image.Width / 2, image.Width / 2);
        graphics.FillRectangle(dark, 0, image.Height * 3 / 4, image.Width, image.Height / 4);
        image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
      }
      paths.Add(path);
    }
    return paths.ToArray();
  }

  private static ProcessResult ThemeResult(string id, WallpaperCard card) => new(0,
    JsonSerializer.Serialize(new { themeId = id, name = card.Name, mediaType = "image", mediaPath = card.Item.Path }), string.Empty);
  private static string Argument(IReadOnlyList<string> args, string name)
  {
    var index = args.ToList().IndexOf(name);
    return index >= 0 && index + 1 < args.Count ? args[index + 1] : throw new InvalidOperationException("Missing fixture argument: " + name);
  }
  private static T Named<T>(Wpf.FrameworkElement root, string name) where T : class =>
    root.FindName(name) as T ?? Descendants(root).OfType<Wpf.FrameworkElement>().FirstOrDefault(item => item.Name == name) as T
      ?? throw new InvalidOperationException("Missing WPF fixture element: " + name);
  private static IEnumerable<Wpf.DependencyObject> Descendants(Wpf.DependencyObject root)
  {
    yield return root;
    for (var index = 0; index < Media.VisualTreeHelper.GetChildrenCount(root); index++)
      foreach (var item in Descendants(Media.VisualTreeHelper.GetChild(root, index))) yield return item;
  }
  private static void Layout(Wpf.FrameworkElement view, Wpf.Size size)
  {
    view.Measure(size); view.Arrange(new Wpf.Rect(new Wpf.Point(), size)); view.UpdateLayout();
    DrainDispatcher(); view.UpdateLayout();
  }
  private static void Pump(Task task, string operation)
  {
    if (!task.IsCompleted)
    {
      var dispatcher = Dispatcher.CurrentDispatcher;
      var frame = new DispatcherFrame();
      var timeout = new DispatcherTimer(DispatcherPriority.Send, dispatcher) { Interval = TimeSpan.FromSeconds(12) };
      timeout.Tick += (_, _) => frame.Continue = false;
      _ = task.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false)),
        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
      timeout.Start();
      try { Dispatcher.PushFrame(frame); }
      finally { timeout.Stop(); }
      if (!task.IsCompleted) throw new TimeoutException("WPF fixture timed out: " + operation);
    }
    task.GetAwaiter().GetResult();
    DrainDispatcher();
  }
  private static void DrainDispatcher()
  {
    var frame = new DispatcherFrame();
    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
    Dispatcher.PushFrame(frame);
  }
  private static void PumpUntil(Func<bool> completed, string operation)
  {
    if (completed()) { DrainDispatcher(); return; }
    var elapsed = Stopwatch.StartNew();
    var frame = new DispatcherFrame();
    var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
      { Interval = TimeSpan.FromMilliseconds(10) };
    Exception? failure = null;
    timer.Tick += (_, _) =>
    {
      try { if (completed() || elapsed.Elapsed > TimeSpan.FromSeconds(12)) frame.Continue = false; }
      catch (Exception error) { failure = error; frame.Continue = false; }
    };
    timer.Start();
    try { Dispatcher.PushFrame(frame); }
    finally { timer.Stop(); }
    if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    if (!completed()) throw new TimeoutException("WPF fixture timed out: " + operation);
    DrainDispatcher();
  }
  private static object? Invoke(object target, string name, params object?[] args)
  {
    try { return (target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
      ?? throw new MissingMethodException(target.GetType().Name, name)).Invoke(target, args); }
    catch (TargetInvocationException error) when (error.InnerException is not null)
    { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
  }
  private static void DisposeWindow(ManagerWindow window) { window.RequestExit(); window.Dispose(); }
  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException("A5 WPF fixture: " + message);
  }

  private sealed class HeldWallpaperHost : IWallpaperHost
  {
    private TaskCompletionSource? _gate;
    private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Entered => _entered.Task;
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    public int RevealPercent { get; private set; } = 25;
    public WallpaperFitMode FitMode { get; private set; }
    public long ActiveGeneration { get; private set; }
    public string? Media { get; private set; }
    public string? RequestedMedia { get; private set; }
    public WallpaperPresentation? RequestedPresentation { get; private set; }
    public int Touches { get; private set; }
    public int Attempts { get; private set; }
    public int Commits { get; private set; }
    public int Cancellations { get; private set; }
    public bool FailNext { get; set; }
    public void HoldNext()
    {
      Require(_gate is null, "A fake apply is already waiting.");
      _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
      _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public void Release() => (_gate ?? throw new InvalidOperationException("No fake apply is pending.")).TrySetResult();
    public async Task ApplyAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> officialExecutables,
      CancellationToken cancellationToken, WallpaperPresentation? presentation = null)
    {
      Touches++; Attempts++; RequestedMedia = mediaPath; RequestedPresentation = presentation;
      var gate = _gate; _entered.TrySetResult();
      try
      {
        if (gate is not null) await gate.Task.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (FailNext) { FailNext = false; throw new IOException("Fixture media failed after editing the next draft."); }
        var options = presentation ?? new WallpaperPresentation(RevealPercent, FitMode); options.Validate();
        Media = mediaPath; RevealPercent = options.RevealPercent; FitMode = options.Fit;
        IsActive = true; IsPaused = false; ActiveGeneration++; Commits++;
      }
      catch (OperationCanceledException) { Cancellations++; throw; }
      finally { if (ReferenceEquals(gate, _gate)) _gate = null; }
    }
    public void SetReveal(int value) { Touches++; RevealPercent = value; }
    public void Pause() { Touches++; IsActive = false; IsPaused = Media is not null; }
    public void Resume() { Touches++; IsActive = Media is not null; IsPaused = false; }
    public void Remove() { Touches++; Media = null; IsActive = false; IsPaused = false; }
    public void Dispose() { Media = null; IsActive = false; IsPaused = false; }
  }

  private sealed class DeferredUiContext(SynchronizationContext destination) : SynchronizationContext, IDisposable
  {
    private readonly object _lock = new();
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _pending = new();
    private bool _released;
    public override void Post(SendOrPostCallback callback, object? state)
    {
      lock (_lock)
      {
        if (!_released) { _pending.Enqueue((callback, state)); return; }
      }
      destination.Post(callback, state);
    }
    public override void Send(SendOrPostCallback callback, object? state) => destination.Send(callback, state);
    public void Release()
    {
      (SendOrPostCallback Callback, object? State)[] pending;
      lock (_lock)
      {
        if (_released) return;
        _released = true; pending = _pending.ToArray(); _pending.Clear();
      }
      foreach (var item in pending) destination.Post(item.Callback, item.State);
    }
    public void Dispose() => Release();
  }
}
