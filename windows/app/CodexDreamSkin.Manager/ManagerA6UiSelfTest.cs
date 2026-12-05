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

// Only private media, settings, fake commands and fake wallpaper hosts are used.
// WPF content is rendered without showing a Window or creating a desktop HWND.
internal static class ManagerA6UiSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "The fixture requires STA.");
    var context = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var root = Path.Combine(Path.GetTempPath(), "codex-a6-ui-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var report = new List<string>();
    try
    {
      using var fixture = new Fixture(runtime, root);
      ExerciseProgress(fixture, report);
      ExerciseThemes(fixture, report);
      ExerciseGroups(fixture, report);
      ExerciseGroupInteractions(fixture, report);
      ExerciseMenusAndDialogs(fixture, report);
      ExerciseSourceDeletion(fixture, report);
      ExerciseStatusColors(fixture, report);
      RenderLayouts(fixture, report);
      Require(!fixture.Window.IsVisible && new System.Windows.Interop.WindowInteropHelper(fixture.Window).Handle == IntPtr.Zero,
        "The fixture created or showed a desktop window.");
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a6-ui-self-test.log"), report);
    }
    catch (Exception error)
    {
      report.Add("FAIL " + error);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a6-ui-self-test.log"), report);
      throw;
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(context);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(root).StartsWith("codex-a6-ui-fixture-", StringComparison.Ordinal) &&
        (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0, "Unexpected fixture cleanup path.");
      Directory.Delete(root, recursive: true);
    }
  }

  private static void ExerciseProgress(Fixture fixture, List<string> report)
  {
    var model = fixture.Model; var host = fixture.Host; var view = fixture.View;
    model.SelectedWallpaper = model.Wallpapers[0];
    var milestones = new List<double>();
    model.PropertyChanged += (_, args) =>
    {
      if (args.PropertyName == nameof(ManagerViewModel.ApplyProgress))
      {
        milestones.Add(model.ApplyProgress);
        Require(model.ApplyProgress != 100 || host.Commits > 0, "100% was reported before media committed.");
      }
    };
    var identify = fixture.HoldCommand("NativeClientInfo");
    var prepare = fixture.HoldCommand("SetWallpaper");
    var retire = fixture.HoldCommand("Pause");
    host.HoldNext();
    var applying = model.ApplyAsync();
    Pump(identify.Entered, "identify stage");
    CheckPending(12); identify.Release();
    Pump(prepare.Entered, "prepare stage");
    CheckPending(25); prepare.Release();
    Pump(retire.Entered, "prepare image stage");
    CheckPending(48); retire.Release();
    Pump(host.Entered, "load stage");
    CheckPending(65);
    var committedPath = host.RequestedMedia;
    model.SelectedWallpaper = model.Wallpapers[1]; model.RevealPercent = 37;
    Require(!applying.IsCompleted && model.ApplyState == WallpaperApplyState.Applying && model.ApplyProgress < 100,
      "Editing the next draft prematurely completed the active apply.");
    host.Release(); Pump(applying, "successful apply");
    Layout(view, new Wpf.Size(1280, 800));
    Require(model.ApplyState == WallpaperApplyState.Succeeded && model.ApplyProgress == 100 &&
      host.Media == committedPath && model.SelectedWallpaper == model.Wallpapers[1] && model.RevealPercent == 37,
      "Successful apply lost its committed snapshot, next draft or terminal progress.");
    Require(milestones.SequenceEqual(milestones.OrderBy(value => value)) &&
      new double[] { 5, 12, 25, 48, 65, 94, 100 }.All(milestones.Contains),
      "The progress milestones are incomplete or moved backwards.");
    CheckProgressAppearance(fixture, succeeded: true);

    host.HoldNext(); host.FailNext = true;
    applying = model.ApplyAsync(); Pump(host.Entered, "failing load stage");
    CheckPending(65); host.Release(); Pump(applying, "failed apply");
    Require(model.ApplyState == WallpaperApplyState.Failed && model.ApplyProgress < 100 && model.IsErrorMessage,
      "Failed media was shown as successfully applied.");
    CheckProgressAppearance(fixture, succeeded: false);

    foreach (var cancel in new Func<Task>[] { model.TogglePauseAsync, model.RemoveAsync, model.RestoreAsync })
    {
      model.SelectedWallpaper = model.Wallpapers[0];
      host.HoldNext(); applying = model.ApplyAsync(); Pump(host.Entered, "cancellable load stage");
      CheckPending(65);
      var cancelling = cancel(); Pump(cancelling, "cancel operation"); Pump(applying, "cancelled apply");
      Require(model.ApplyState == WallpaperApplyState.Cancelled && model.ApplyProgress < 100 && !model.IsApplying,
        "A cancelled operation retained a success state or completed to 100%.");
      CheckProgressAppearance(fixture, succeeded: false);
    }
    model.SelectedWallpaper = model.Wallpapers[0]; Pump(model.ApplyAsync(), "apply before late failure");
    host.LastError = "Fixture late playback failure."; model.RefreshStatus();
    Require(model.ApplyState == WallpaperApplyState.Failed && model.IsErrorMessage,
      "A late playback failure retained the successful terminal state.");
    CheckProgressAppearance(fixture, succeeded: false);
    host.LastError = null;
    Pump(model.ApplyAsync(), "restore successful fixture");
    report.Add("PASS real service milestones, snapshot, success-only green/100/checkmark, failure and three cancellation paths");

    void CheckPending(double expected)
    {
      Layout(view, new Wpf.Size(1280, 800));
      Require(model.IsApplying && model.ApplyState == WallpaperApplyState.Applying && model.ApplyProgress == expected &&
        !string.IsNullOrWhiteSpace(model.ApplyStatusText) && !Named<Controls.Button>(view, "ApplyButton").IsEnabled,
        "A pending stage has the wrong progress, message or Apply availability.");
      Require(Named<Controls.TextBlock>(view, "ApplySuccessMark").Visibility != Wpf.Visibility.Visible,
        "The previous success checkmark remained visible during a new apply.");
      Require(SameColor(Named<Controls.ProgressBar>(view, "ApplicationProgress").Foreground, Resource(view, "ProgressBrush")),
        "Pending progress is not blue.");
      Require(host.Commits == 0 || model.ApplyProgress < 100, "Pending progress reached 100%.");
    }
  }

  private static void CheckProgressAppearance(Fixture fixture, bool succeeded)
  {
    Layout(fixture.View, new Wpf.Size(1280, 800));
    var mark = Named<Controls.TextBlock>(fixture.View, "ApplySuccessMark");
    var progress = Named<Controls.ProgressBar>(fixture.View, "ApplicationProgress");
    Require((mark.Visibility == Wpf.Visibility.Visible) == succeeded, "The success mark does not match the terminal result.");
    Require(SameColor(progress.Foreground, Resource(fixture.View, "SuccessBrush")) == succeeded,
      "The progress color incorrectly claims success.");
  }

  private static void ExerciseThemes(Fixture fixture, List<string> report)
  {
    var model = fixture.Model; var view = fixture.View; var count = fixture.Calls.Count; var touches = fixture.Host.Touches;
    var selected = model.SelectedWallpaper; var reveal = model.RevealPercent; var fit = model.FitMode;
    foreach (var light in new[] { true, false, true, false })
    {
      if (model.IsLightTheme != light) Click(Named<Controls.Button>(view, "ManagerThemeButton"));
      Layout(view, new Wpf.Size(1280, 800));
      Require(model.IsLightTheme == light && new SettingsStore(fixture.Store.SettingsPath).Load().IsLightTheme == light,
        "The manager theme button did not persist its selected theme.");
      var canvas = Color(Resource(view, "CanvasBrush"));
      Require((Luminance(canvas) > 0.6) == light && SameColor(((Controls.Panel)view).Background, Resource(view, "CanvasBrush")),
        "The existing manager view did not actually switch its canvas palette.");
      CheckActionColors(view);
      Require(model.SelectedWallpaper == selected && model.RevealPercent == reveal && model.FitMode == fit,
        "Changing manager appearance modified the wallpaper draft.");
    }
    var before = File.ReadAllBytes(fixture.Store.SettingsPath);
    using (new FileStream(fixture.Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read)) model.IsLightTheme = true;
    Require(!model.IsLightTheme && model.IsErrorMessage && File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(before),
      "A failed manager-theme save did not roll back the visible setting.");
    Layout(view, new Wpf.Size(1280, 800));
    Require(Luminance(Color(Resource(view, "CanvasBrush"))) < 0.6, "A failed theme save changed the live palette.");
    Require(fixture.Calls.Count == count && fixture.Host.Touches == touches,
      "Changing manager appearance called the wallpaper service or official client.");
    var settings = fixture.Store.Load();
    Require(settings.ExtensionData?["fixtureUnrelated"].GetString() == "preserve" && settings.StartWithWindows,
      "Saving manager appearance lost unrelated settings.");
    model.ClearMessage();
    report.Add("PASS manager-only theme toggles, live palette, persistence, draft preservation and failed-save rollback");
  }

  private static void ExerciseGroups(Fixture fixture, List<string> report)
  {
    var model = fixture.Model; var count = fixture.Calls.Count; var touches = fixture.Host.Touches;
    Pump(model.CreateGroupAsync("A6 第一组"), "create first group");
    Pump(model.CreateGroupAsync("A6 第二组"), "create second group");
    var all = model.Groups.Single(group => group.Id == WallpaperLibraryState.AllGroupId);
    var ungrouped = model.Groups.Single(group => group.Id == WallpaperLibraryState.UngroupedGroupId);
    var first = model.Groups.Single(group => group.Name == "A6 第一组");
    var second = model.Groups.Single(group => group.Name == "A6 第二组");
    Pump(model.ReorderGroupAsync(all, second, after: true), "move built-in group after custom group");
    Require(model.Groups.IndexOf(model.Groups.Single(group => group.Id == all.Id)) == model.Groups.IndexOf(second) + 1,
      "The built-in group cannot move after a custom group.");
    Pump(model.ReorderGroupAsync(ungrouped, second, after: true), "move ungrouped after custom group");
    Require(model.Groups.IndexOf(model.Groups.Single(group => group.Id == ungrouped.Id)) == model.Groups.IndexOf(second) + 1,
      "The ungrouped view cannot move after a custom group.");
    Pump(model.ReorderGroupAsync(ungrouped, first, after: false), "move ungrouped before custom group");
    Require(model.Groups.IndexOf(model.Groups.Single(group => group.Id == ungrouped.Id)) + 1 == model.Groups.IndexOf(first),
      "The ungrouped view cannot move before a custom group.");
    var order = model.Groups.Select(group => group.Id).ToArray();
    using var reloadService = new DreamSkinService(fixture.Runtime,
      (_, _, _) => throw new InvalidOperationException("Reloading settings must not call the client."),
      new FakeHost(), Path.Combine(fixture.Root, "reload-native-cache"));
    using (var reloaded = new ManagerViewModel(reloadService, new SettingsStore(fixture.Store.SettingsPath), enableStartupIntegration: false))
      Require(reloaded.Groups.Select(group => group.Id).SequenceEqual(order), "Group order did not survive reloading settings.");
    foreach (var builtIn in model.Groups.Where(group => !group.IsCustom).ToArray())
    {
      Pump(model.RenameGroupAsync(builtIn, "A6 " + builtIn.Name), "rename built-in group");
      var renamed = model.Groups.Single(group => group.Id == builtIn.Id);
      Require(renamed.Name == "A6 " + builtIn.Name && !renamed.IsCustom,
        "Renaming a built-in group changed its semantic identity.");
      Pump(model.DeleteGroupAsync(renamed), "reject built-in group deletion");
      Require(model.IsErrorMessage && model.Groups.Any(group => group.Id == builtIn.Id),
        "The renamed built-in group could be deleted.");
      Pump(model.RenameGroupAsync(renamed, builtIn.Name), "restore built-in group name");
    }
    Require(fixture.Calls.Count == count && fixture.Host.Touches == touches,
      "Group ordering or naming changed live wallpaper.");
    model.SelectedGroup = model.Groups.Single(group => group.Id == WallpaperLibraryState.AllGroupId);
    Pump(model.ReloadLibraryAsync(), "all images after group tests"); Pump(model.ThumbnailsReady, "group fixture thumbnails");
    model.SelectedWallpaper = model.Wallpapers[0];
    report.Add("PASS all-group ordering/reload, built-in rename with stable ID and unconditional built-in deletion protection");
  }

  private static void RenderLayouts(Fixture fixture, List<string> report)
  {
    foreach (var light in new[] { false, true })
    {
      fixture.Model.IsLightTheme = light;
      foreach (var size in new[] { new Wpf.Size(1280, 800), new Wpf.Size(1060, 680) })
        foreach (var settings in new[] { false, true })
        {
          fixture.Model.IsSettingsPage = settings;
          Pump(fixture.Window.PreviewReady, "load shared preview");
          Layout(fixture.View, size);
          CheckActionColors(fixture.View);
          var status = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "SidebarStatus"));
          var settingsButton = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "SettingsButton"));
          var themeButton = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "ManagerThemeButton"));
          Require(settingsButton.Bottom <= themeButton.Top + 1 && themeButton.Bottom <= status.Top + 1 && status.Bottom <= size.Height,
            "Theme/settings/status controls overlap or are no longer fixed in the sidebar.");
          if (!settings)
          {
            var progress = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "ApplyProgressArea"));
            var cards = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "WallpaperItems"));
            var toolbar = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "LibraryToolbar"));
            Require(progress.Bottom <= size.Height && progress.Top >= cards.Bottom && toolbar.Bottom <= cards.Top,
              "The progress footer overlaps the wallpaper list or fixed toolbar.");
            var mark = Bounds(fixture.View, Named<Wpf.FrameworkElement>(fixture.View, "ApplySuccessMark"));
            Require(mark.Right <= progress.Right && mark.Right > progress.Left + progress.Width / 2,
              "The successful apply mark is not in the progress area's upper-right region.");
          }
          SaveRendering(fixture.View, size, light ? "light" : "dark", settings ? "settings" : "library", report);
        }
    }
    fixture.Model.IsSettingsPage = false;
  }

  private static void ExerciseStatusColors(Fixture fixture, List<string> report)
  {
    var model = fixture.Model; var view = fixture.View;
    foreach (var light in new[] { false, true })
    {
      model.IsLightTheme = light;
      foreach (var running in new[] { true, false })
      {
        // This is the private fixture's observable state; no actual process is changed.
        typeof(ManagerViewModel).GetProperty(nameof(ManagerViewModel.ClientRunning))!.SetValue(model, running);
        Layout(view, new Wpf.Size(1280, 800));
        var card = Named<Controls.Border>(view, "ClientStatusCard");
        Require(SameColor(card.Background, Resource(view, running ? "StatusSuccessBrush" : "StatusInactiveBrush")),
          "The client running/offline status card has the wrong background.");
        Require(Contrast(Color(Descendants(card).OfType<Controls.TextBlock>().Single().Foreground), Color(card.Background)) > 3,
          "The client status card text is unreadable.");
      }
      fixture.Host.Pause(); model.RefreshStatus(); Layout(view, new Wpf.Size(1280, 800));
      Require(SameColor(Named<Controls.Border>(view, "WallpaperStatusCard").Background, Resource(view, "StatusPausedBrush")),
        "The paused wallpaper card still claims a normal running state.");
      fixture.Host.Resume(); model.RefreshStatus(); Layout(view, new Wpf.Size(1280, 800));
      var wallpaperCard = Named<Controls.Border>(view, "WallpaperStatusCard");
      Require(SameColor(wallpaperCard.Background, Resource(view, "StatusSuccessBrush")) &&
        Contrast(Color(Descendants(wallpaperCard).OfType<Controls.TextBlock>().Single().Foreground), Color(wallpaperCard.Background)) > 3,
        "The running wallpaper card is not green with readable text.");
    }
    report.Add("PASS both theme palettes distinguish client running/offline and wallpaper running/paused with readable status text");
  }

  private static void ExerciseGroupInteractions(Fixture fixture, List<string> report)
  {
    var model = fixture.Model; var view = fixture.View;
    var list = Named<Controls.ListBox>(view, "GroupsList");
    var touches = fixture.Host.Touches; var count = fixture.Calls.Count;
    Require(list.AllowDrop, "The whole group list does not accept reorder drops.");
    foreach (var group in model.Groups.ToArray())
    {
      model.LibraryExpanded = true; Layout(view, new Wpf.Size(1280, 800));
      var row = list.ItemContainerGenerator.ContainerFromItem(group) as Controls.ListBoxItem ??
        throw new InvalidOperationException("Missing real group row.");
      var editor = Descendants(row).OfType<InlineEditText>().Single();
      var click = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,
        Environment.TickCount, System.Windows.Input.MouseButton.Left)
      { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent, Source = row };
      // The button-specific preview event is Direct, not Tunnel. Real WPF
      // input tunnels PreviewMouseDown and re-raises the left-button event at
      // each ancestor. Keep that route so GroupsList sees the row background.
      // This sends no OS input and never starts the native drag-and-drop loop.
      typeof(System.Windows.Input.MouseButtonEventArgs).GetProperty(nameof(click.ClickCount))!.SetValue(click, 2);
      row.RaiseEvent(click);
      Require(editor.IsEditing && editor.IsEditable && click.Handled,
        $"Double-clicking the whole group row did not start inline rename: group={group.Id}, editing={editor.IsEditing}, " +
        $"editable={editor.IsEditable}, handled={click.Handled}, count={click.ClickCount}, original={click.OriginalSource?.GetType().Name}.");
      editor.Editor.Text = "Discarded A6 name"; editor.CancelEdit();
      Require(model.Groups.Any(candidate => candidate.Id == group.Id && candidate.Name == group.Name),
        "Cancelling a whole-row rename changed the group.");
      var menu = fixture.Window.BuildGroupContextMenu(group);
      var rename = MenuItem(menu, "RenameGroupMenuItem");
      Require(rename.IsEnabled && (menu.Items.OfType<Controls.MenuItem>().Any(item => item.Name == "DeleteGroupMenuItem")) == group.IsCustom,
        "Group menus do not permit all renames while protecting built-in deletion.");
      rename.RaiseEvent(new Wpf.RoutedEventArgs(Controls.MenuItem.ClickEvent)); Drain();
      Require(editor.IsEditing, "The actual rename menu action did not open the group editor.");
      var newName = "A6 行编辑 " + group.Name;
      editor.Editor.Text = newName; Require(editor.CommitEdit(), "A valid inline group name was rejected.");
      PumpUntil(() => model.Groups.Any(candidate => candidate.Id == group.Id && candidate.Name == newName), "whole-row rename commit");
      var renamed = model.Groups.Single(candidate => candidate.Id == group.Id);
      Require(renamed.IsCustom == group.IsCustom, "Inline rename changed the semantic identity of a built-in group.");
      Pump(model.RenameGroupAsync(renamed, group.Name), "restore row name");
    }
    Require(fixture.Host.Touches == touches && fixture.Calls.Count == count,
      "Whole-row/menu group editing applied wallpaper or contacted the client.");
    model.SelectedGroup = model.Groups.Single(group => group.Id == WallpaperLibraryState.AllGroupId);
    Pump(model.ReloadLibraryAsync(), "finish group interaction reload"); Pump(model.ThumbnailsReady, "group interaction thumbnails");
    model.SelectedWallpaper = model.Wallpapers[0];
    report.Add("PASS whole-row double-click and real rename-menu actions for custom/built-in groups; built-in delete stays absent");
  }

  private static void ExerciseMenusAndDialogs(Fixture fixture, List<string> report)
  {
    var model = fixture.Model; var touches = fixture.Host.Touches; var count = fixture.Calls.Count;
    var card = model.Wallpapers[1]; var sourceBytes = File.ReadAllBytes(card.Item.Path);
    Controls.MenuItem? remove = null;
    foreach (var light in new[] { false, true })
    {
      model.IsLightTheme = light;
      var menu = fixture.Window.BuildWallpaperContextMenu(card);
      Require(menu.Items.OfType<Controls.MenuItem>().All(item => item.Name != "DeleteWallpaperFilesMenuItem"),
        "A local image offered the Workshop source-project delete command.");
      remove = MenuItem(menu, "RemoveLibraryMenuItem");
      var menuView = DetachMenu(menu);
      var size = MeasureContent(menuView, 320);
      Require(SameColor(remove.Foreground, Resource(menuView, "ErrorBrush")) &&
        SameColor(remove.Background, Resource(menuView, "RaisedBrush")),
        "Reference removal is not red text on the ordinary menu background.");
      Require(Contrast(Color(remove.Foreground), Color(remove.Background)) > 3,
        "The red removal menu text is unreadable in this manager theme.");
      foreach (var item in Descendants(menuView).OfType<Controls.MenuItem>())
        Require(SameColor(item.Background, Resource(menuView, "RaisedBrush")), "A menu item retained another theme's background.");
      var bitmap = Render(menuView, size, 96);
      var path = Path.Combine(Path.GetTempPath(), $"codex-a6-ui-{(light ? "light" : "dark")}-menu.png");
      Save(bitmap, path);
      Require(CountColor(bitmap, Bounds(menuView, remove), 96, Color(remove.Foreground)) > 3,
        "The rendered removal menu item has no visible red label.");
      report.Add("PASS actual menu palette pixels " + path);

      foreach (var dpi in new[] { 96d, 144d, 192d })
      {
        var prompt = ManagerDialogs.CreateGroupPrompt(fixture.Window);
        try
        {
          var input = (Controls.TextBox)prompt.FindName("GroupNameInput");
          var confirm = (Controls.Button)prompt.FindName("PromptConfirmButton");
          var cancel = (Controls.Button)prompt.FindName("PromptCancelButton");
          Require(confirm.IsDefault && cancel.IsCancel && input.MaxLength == WallpaperLibraryState.MaximumGroupNameLength,
            "The create-group dialog lost its default action, cancel or name bound.");
          input.Text = new string('名', WallpaperLibraryState.MaximumGroupNameLength);
          RenderDialog(prompt, confirm, cancel, light, dpi, "new-group", report);
        }
        finally { prompt.Close(); }

        var title = string.Concat(Enumerable.Repeat("长名称壁纸项目", 9));
        var directory = Path.Combine(fixture.Root, string.Concat(Enumerable.Repeat("long-directory-", 15)), "431960", "123456");
        var deletion = ManagerDialogs.CreateWallpaperDeletionDialog(fixture.Window, title, directory);
        try
        {
          var confirm = (Controls.Button)deletion.FindName("DeleteSourceConfirmButton");
          var cancel = (Controls.Button)deletion.FindName("DeletionCancelButton");
          Require(cancel.IsCancel && cancel.IsDefault && !confirm.IsDefault,
            "The destructive confirmation is not separate or defaults to deletion.");
          Require(((Controls.TextBlock)deletion.FindName("DeletionProjectName")).Text == title &&
            ((Controls.TextBox)deletion.FindName("DeletionDirectoryText")).Text == directory &&
            ((Controls.TextBox)deletion.FindName("DeletionDirectoryText")).IsReadOnly,
            "The source confirmation did not show the exact immutable project name and directory.");
          RenderDialog(deletion, confirm, cancel, light, dpi, "delete-source", report);
        }
        finally { deletion.Close(); }
      }
    }
    Require(fixture.Host.Touches == touches && fixture.Calls.Count == count && File.ReadAllBytes(card.Item.Path).SequenceEqual(sourceBytes),
      "Constructing or closing dialogs/menus executed an external action.");
    remove!.RaiseEvent(new Wpf.RoutedEventArgs(Controls.MenuItem.ClickEvent));
    PumpUntil(() => model.Wallpapers.All(candidate => candidate.Item.Path != card.Item.Path), "actual reference-removal menu action");
    Require(File.ReadAllBytes(card.Item.Path).SequenceEqual(sourceBytes) && fixture.Host.Touches == touches && fixture.Calls.Count == count,
      "The reference-removal menu deleted source media or changed live wallpaper.");
    model.SelectedWallpaper = model.Wallpapers[0];
    report.Add("PASS ordinary-background red removal action, separate cancellation-default source confirmation and both dialogs at 100/150/200% DPI");
  }

  private static void ExerciseSourceDeletion(Fixture fixture, List<string> report)
  {
    var root = Path.Combine(fixture.Root, "source-delete");
    var workshop = Path.Combine(root, "Steam", "steamapps", "workshop", "content", "431960");
    var project = Path.Combine(workshop, "123456"); Directory.CreateDirectory(project);
    var media = Path.Combine(project, "clip.mp4"); File.WriteAllBytes(media, new byte[] { 1, 2, 3, 4 });
    var extra = Path.Combine(project, "details.txt"); File.WriteAllText(extra, "Private fixture source.");
    var reference = new WallpaperEngineReference { WorkshopId = "123456", WorkshopRoot = workshop, RelativePath = "clip.mp4", Name = "A6 工坊项目" };
    var info = new FileInfo(media);
    var card = new WallpaperCard(new WallpaperItem(media, reference.Name, ".MP4", WallpaperKind.Video,
      info.Length, info.LastWriteTime, WallpaperSource.WallpaperEngine, reference));
    var store = new SettingsStore(Path.Combine(root, "settings.json"));
    store.Save(new AppSettings { LibraryPath = Path.Combine(root, "empty-library"), WallpaperEngineImports = new() { reference } });
    var moved = 0; var recycle = Path.Combine(root, "private-fake-recycle");
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var finish = new ManualResetEventSlim();
    var removal = new WallpaperFileRemoval(Path.Combine(root, "journal"), (plan, token) =>
    {
      token.ThrowIfCancellationRequested();
      Require(plan.ProjectDirectory == project && Path.GetFullPath(project).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
        "The fake recycle request escaped its private source project.");
      Directory.CreateDirectory(recycle);
      var destination = Path.Combine(recycle, plan.WorkshopId);
      Require(Path.GetFullPath(destination).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
        "The fake recycle destination escaped the private fixture.");
      Directory.Move(project, destination); Interlocked.Increment(ref moved); entered.TrySetResult();
      Require(finish.Wait(TimeSpan.FromSeconds(12), token), "The private recycle fixture was not released.");
      return destination;
    });
    using var service = new DreamSkinService(fixture.Runtime,
      (_, _, _) => throw new InvalidOperationException("Source deletion must not call the client."),
      new FakeHost(), Path.Combine(root, "native-cache"));
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false, fileRemoval: removal);
    var plan = model.GetWallpaperDeletionInfo(card);
    Require(plan.ProjectDirectory == project && plan.MediaPath == media && plan.Title == card.Name,
      "The confirmation plan was not bound to the exact selected Workshop project.");
    var menu = fixture.Window.BuildWallpaperContextMenu(card);
    Require(MenuItem(menu, "DeleteWallpaperFilesMenuItem").IsEnabled && MenuItem(menu, "RemoveLibraryMenuItem").IsEnabled,
      "The source-delete and reference-removal commands are not independent.");
    var confirmation = ManagerDialogs.CreateWallpaperDeletionDialog(fixture.Window, plan.Title, plan.ProjectDirectory);
    confirmation.Close();
    Require(moved == 0 && Directory.Exists(project) && File.Exists(extra) && store.Load().WallpaperEngineImports.Count == 1,
      "Dismissing the independent confirmation moved source files or removed their reference.");
    File.AppendAllText(extra, " Changed after confirmation.");
    Pump(model.DeleteWallpaperFilesAsync(plan), "reject changed confirmed source");
    Require(model.IsErrorMessage && moved == 0 && Directory.Exists(project) && store.Load().WallpaperEngineImports.Count == 1,
      "A changed source tree was deleted using a stale confirmation.");
    plan = model.GetWallpaperDeletionInfo(card);
    var deleting = model.DeleteWallpaperFilesAsync(plan);
    try
    {
      Pump(entered.Task, "private recycle worker entered");
      model.IsLightTheme = true;
      Pump(model.CreateGroupAsync("Keep concurrent metadata"), "edit metadata while recycling is pending");
    }
    finally { finish.Set(); }
    Pump(deleting, "private simulated source removal");
    var saved = store.Load();
    Require(moved == 1 && !Directory.Exists(project) && File.Exists(Path.Combine(recycle, "123456", "clip.mp4")) &&
      File.Exists(Path.Combine(recycle, "123456", "details.txt")) && saved.WallpaperEngineImports.Count == 0 &&
      saved.IsLightTheme && saved.LibraryGroups.Any(group => group.Name == "Keep concurrent metadata"),
      "Confirmed private recycling did not retain the source tree and unrelated metadata while removing the source reference.");
    Require(removal.ReadPendingCompletions().Count == 0, "A completed private recycle left an unacknowledged journal.");
    report.Add("PASS source confirmation dismiss/stale-plan protection and fake-only project recycling preserve media bytes and unrelated settings");
  }

  private static Controls.MenuItem MenuItem(Controls.ContextMenu menu, string name) =>
    menu.Items.OfType<Controls.MenuItem>().Single(item => item.Name == name);
  private static Wpf.FrameworkElement DetachMenu(Controls.ContextMenu menu)
  {
    var panel = new Controls.StackPanel();
    var surface = new Controls.Border { Child = panel, Padding = new Wpf.Thickness(4) };
    surface.Resources.MergedDictionaries.Add(menu.Resources);
    surface.SetResourceReference(Controls.Border.BackgroundProperty, "RaisedBrush");
    foreach (var item in menu.Items.Cast<object>().ToArray())
    {
      menu.Items.Remove(item);
      panel.Children.Add((Wpf.UIElement)item);
    }
    Require(!menu.IsOpen, "The menu fixture opened a desktop popup.");
    return surface;
  }
  private static Wpf.Size MeasureContent(Wpf.FrameworkElement view, double width)
  {
    view.Measure(new Wpf.Size(width, double.PositiveInfinity));
    var size = new Wpf.Size(width, Math.Ceiling(view.DesiredSize.Height));
    Layout(view, size); return size;
  }
  private static void RenderDialog(Wpf.Window dialog, Controls.Button confirm, Controls.Button cancel,
    bool light, double dpi, string name, List<string> report)
  {
    Require(!dialog.IsVisible && new System.Windows.Interop.WindowInteropHelper(dialog).Handle == IntPtr.Zero,
      "Building a confirmation dialog created a desktop window.");
    var content = (Wpf.FrameworkElement)dialog.Content; dialog.Content = null;
    var surface = new Controls.Border { Child = content };
    surface.Resources.MergedDictionaries.Add(dialog.Resources);
    surface.SetResourceReference(Controls.Border.BackgroundProperty, "SurfaceBrush");
    // Allow for native frame width when measuring the client content in DIPs.
    var size = MeasureContent(surface, dialog.Width - 16);
    var accept = Bounds(surface, confirm); var dismiss = Bounds(surface, cancel);
    Require(confirm.Visibility == Wpf.Visibility.Visible && cancel.Visibility == Wpf.Visibility.Visible &&
      accept.Width >= 80 && accept.Height >= 34 && accept.Right <= size.Width && accept.Bottom <= size.Height &&
      dismiss.Right <= accept.Left && Math.Abs(dismiss.Top - accept.Top) < 1,
      "Dialog action buttons are clipped, missing or overlapping.");
    Require(Descendants(content).OfType<Controls.TextBox>().All(input => Bounds(surface, input).Bottom <= accept.Top),
      "A dialog input or long path overlaps the fixed action row.");
    var bitmap = Render(surface, size, dpi);
    var path = Path.Combine(Path.GetTempPath(), $"codex-a6-ui-{(light ? "light" : "dark")}-{name}-{(int)dpi}dpi.png");
    Save(bitmap, path);
    Require(CountColor(bitmap, LabelRegion(accept), dpi, Color(confirm.Foreground)) > 3 &&
      CountColor(bitmap, LabelRegion(dismiss), dpi, Color(cancel.Foreground)) > 3,
      "Dialog pixels do not contain both action labels.");
    Require((Luminance(Color(surface.Background)) > .6) == light &&
      Contrast(Color(confirm.Foreground), Color(confirm.Background)) > 3,
      "The dialog did not inherit the manager's theme or its action label is unreadable.");
    report.Add("PASS fixed dialog actions and actual pixels " + path);
  }

  private static int CountColor(Imaging.BitmapSource bitmap, Wpf.Rect dipBounds, double dpi, Media.Color color)
  {
    var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4]; bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
    var scale = dpi / 96;
    var left = Math.Max(0, (int)Math.Ceiling(dipBounds.Left * scale));
    var top = Math.Max(0, (int)Math.Ceiling(dipBounds.Top * scale));
    var right = Math.Min(bitmap.PixelWidth, (int)Math.Floor(dipBounds.Right * scale));
    var bottom = Math.Min(bitmap.PixelHeight, (int)Math.Floor(dipBounds.Bottom * scale));
    var count = 0;
    for (var y = top; y < bottom; y++)
      for (var x = left; x < right; x++)
      {
        var offset = (y * bitmap.PixelWidth + x) * 4;
        if (pixels[offset + 3] > 240 && Near(pixels[offset + 2], pixels[offset + 1], pixels[offset], color)) count++;
      }
    return count;
  }

  private static Wpf.Rect LabelRegion(Wpf.Rect rect)
  {
    rect.Inflate(-Math.Min(10, rect.Width / 5), -Math.Min(6, rect.Height / 5));
    return rect;
  }

  private static void CheckActionColors(Wpf.FrameworkElement view)
  {
    var remove = Named<Controls.Button>(view, "RemoveButton");
    var restore = Named<Controls.Button>(view, "RestoreButton");
    var apply = Named<Controls.Button>(view, "ApplyButton");
    Require(SameColor(remove.Background, Resource(view, "DangerBrush")) &&
      SameColor(restore.Background, Resource(view, "SuccessBrush")) && SameColor(apply.Background, Resource(view, "AccentBrush")),
      "The red Remove, green Restore or primary Apply button colors changed.");
    Require(Contrast(Color(remove.Foreground), Color(remove.Background)) > 3 &&
      Contrast(Color(restore.Foreground), Color(restore.Background)) > 3,
      "Colored action buttons have unreadable labels.");
  }

  private static void SaveRendering(Wpf.FrameworkElement view, Wpf.Size size, string theme, string page, List<string> report)
  {
    var bitmap = Render(view, size, 96);
    var path = Path.Combine(Path.GetTempPath(), $"codex-a6-ui-{theme}-{page}-{(int)size.Width}x{(int)size.Height}.png");
    Save(bitmap, path);
    var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4]; bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
    var text = Color(Resource(view, "TextBrush"));
    var status = Color(Resource(view, "StatusSuccessBrush"));
    if (page == "library")
    {
      var statusLabel = Named<Controls.TextBlock>(view, "WallpaperStatusLabel");
      var labelColor = Color(statusLabel.Foreground);
      var labels = Count(Bounds(view, statusLabel), (r, g, b) => Near(r, g, b, labelColor));
      var cards = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "WallpaperItems")), FixtureColor);
      var preview = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "SmallPreviewFrame")), FixtureColor);
      var green = Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "WallpaperStatusCard")), (r, g, b) => Near(r, g, b, status));
      Require(cards > 40 && preview > 40 && green > 40 && labels > 3,
        $"Incomplete {theme} library rendering: cards={cards}, preview={preview}, greenStatus={green}, labels={labels}.");
      foreach (var name in new[] { "ApplyButton", "RemoveButton", "RestoreButton" })
      {
        var button = Named<Controls.Button>(view, name);
        Require(CountColor(bitmap, LabelRegion(Bounds(view, button)), 96, Color(button.Foreground)) > 3,
          $"The rendered {theme} {name} label did not use its readable button foreground.");
      }
    }
    else Require(Count(Bounds(view, Named<Wpf.FrameworkElement>(view, "SettingsPage")), (r, g, b) => Near(r, g, b, text)) > 40,
      "The settings page rendered without its real text.");
    report.Add("PASS actual pixels " + path);

    int Count(Wpf.Rect rect, Func<byte, byte, byte, bool> predicate)
    {
      rect.Intersect(new Wpf.Rect(new Wpf.Point(), size));
      if (rect.IsEmpty) return 0;
      var count = 0;
      for (var y = (int)Math.Ceiling(rect.Top); y < (int)rect.Bottom; y += 2)
        for (var x = (int)Math.Ceiling(rect.Left); x < (int)rect.Right; x += 2)
        {
          var offset = (y * bitmap.PixelWidth + x) * 4;
          if (pixels[offset + 3] > 240 && predicate(pixels[offset + 2], pixels[offset + 1], pixels[offset])) count++;
        }
      return count;
    }
  }

  private static Imaging.RenderTargetBitmap Render(Wpf.FrameworkElement view, Wpf.Size size, double dpi)
  {
    var bitmap = new Imaging.RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi / 96),
      (int)Math.Ceiling(size.Height * dpi / 96), dpi, dpi, Media.PixelFormats.Pbgra32);
    bitmap.Render(view); bitmap.Freeze(); return bitmap;
  }
  private static void Save(Imaging.BitmapSource bitmap, string path)
  {
    using var stream = File.Create(path);
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap)); encoder.Save(stream);
  }
  private static bool FixtureColor(byte r, byte g, byte b) => Near(r, g, b, Media.Color.FromRgb(31, 74, 102)) ||
    Near(r, g, b, Media.Color.FromRgb(107, 52, 80)) || Near(r, g, b, Media.Color.FromRgb(54, 100, 77)) ||
    Near(r, g, b, Media.Color.FromRgb(222, 194, 145));
  private static bool Near(byte r, byte g, byte b, Media.Color color) => Math.Abs(r - color.R) + Math.Abs(g - color.G) + Math.Abs(b - color.B) < 12;
  private static Media.Color Color(Media.Brush? brush) => brush is Media.SolidColorBrush solid ? solid.Color :
    throw new InvalidOperationException("Expected a solid fixture brush.");
  private static Media.Brush Resource(Wpf.FrameworkElement view, string key) => view.TryFindResource(key) as Media.Brush ??
    throw new InvalidOperationException("Missing brush: " + key);
  private static bool SameColor(Media.Brush? first, Media.Brush? second) => Color(first) == Color(second);
  private static double Luminance(Media.Color color)
  {
    static double Channel(byte value) { var fraction = value / 255d; return fraction <= .04045 ? fraction / 12.92 : Math.Pow((fraction + .055) / 1.055, 2.4); }
    return .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
  }
  private static double Contrast(Media.Color first, Media.Color second) =>
    (Math.Max(Luminance(first), Luminance(second)) + .05) / (Math.Min(Luminance(first), Luminance(second)) + .05);
  private static Wpf.Rect Bounds(Wpf.FrameworkElement view, Wpf.FrameworkElement item) =>
    item.TransformToAncestor(view).TransformBounds(new Wpf.Rect(item.RenderSize));
  private static void Click(Controls.Button button) => button.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
  private static T Named<T>(Wpf.FrameworkElement root, string name) where T : class => root.FindName(name) as T ??
    Descendants(root).OfType<Wpf.FrameworkElement>().FirstOrDefault(item => item.Name == name) as T ??
    throw new InvalidOperationException("Missing A6 fixture element: " + name);
  private static IEnumerable<Wpf.DependencyObject> Descendants(Wpf.DependencyObject root)
  {
    yield return root;
    for (var index = 0; index < Media.VisualTreeHelper.GetChildrenCount(root); index++)
      foreach (var item in Descendants(Media.VisualTreeHelper.GetChild(root, index))) yield return item;
  }
  private static void Layout(Wpf.FrameworkElement view, Wpf.Size size)
  { view.Measure(size); view.Arrange(new Wpf.Rect(new Wpf.Point(), size)); view.UpdateLayout(); Drain(); view.UpdateLayout(); }
  private static void Drain()
  {
    var frame = new DispatcherFrame();
    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
    Dispatcher.PushFrame(frame);
  }
  private static void Pump(Task task, string operation)
  {
    if (!task.IsCompleted)
    {
      var dispatcher = Dispatcher.CurrentDispatcher; var frame = new DispatcherFrame();
      var timer = new DispatcherTimer(DispatcherPriority.Send, dispatcher) { Interval = TimeSpan.FromSeconds(12) };
      timer.Tick += (_, _) => frame.Continue = false;
      _ = task.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false)),
        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
      timer.Start(); try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
      if (!task.IsCompleted) throw new TimeoutException("A6 fixture timed out: " + operation);
    }
    task.GetAwaiter().GetResult(); Drain();
  }
  private static void PumpUntil(Func<bool> completed, string operation)
  {
    if (completed()) { Drain(); return; }
    var elapsed = Stopwatch.StartNew(); var frame = new DispatcherFrame();
    var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
      { Interval = TimeSpan.FromMilliseconds(10) };
    Exception? failure = null;
    timer.Tick += (_, _) =>
    {
      try { if (completed() || elapsed.Elapsed > TimeSpan.FromSeconds(12)) frame.Continue = false; }
      catch (Exception error) { failure = error; frame.Continue = false; }
    };
    timer.Start(); try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
    if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    if (!completed()) throw new TimeoutException("A6 fixture timed out: " + operation);
    Drain();
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A6 WPF fixture: " + message); }

  private sealed class Gate
  {
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Entered => _entered.Task;
    public Task Wait(CancellationToken token) { _entered.TrySetResult(); return _release.Task.WaitAsync(token); }
    public void Release() => _release.TrySetResult();
  }

  private sealed class Fixture : IDisposable
  {
    public RuntimeProvisioner Runtime { get; }
    public string Root { get; }
    public SettingsStore Store { get; }
    public FakeHost Host { get; } = new();
    public DreamSkinService Service { get; }
    public ManagerViewModel Model { get; }
    public ManagerWindow Window { get; }
    public Wpf.FrameworkElement View { get; }
    public List<string> Calls { get; } = new();
    private readonly Dictionary<string, Gate> _commands = new(StringComparer.Ordinal);
    public Gate HoldCommand(string action) { var gate = new Gate(); _commands.Add(action, gate); return gate; }
    public Fixture(RuntimeProvisioner runtime, string root)
    {
      Runtime = runtime; Root = root;
      var library = Path.Combine(root, "media"); Directory.CreateDirectory(library);
      var paths = new List<string>();
      var palette = new[] { Drawing.Color.FromArgb(31, 74, 102), Drawing.Color.FromArgb(107, 52, 80), Drawing.Color.FromArgb(54, 100, 77) };
      for (var i = 0; i < 12; i++)
      {
        var path = Path.Combine(library, $"A6 几何壁纸 {i + 1:00}.png");
        using var picture = new Drawing.Bitmap(480, 270);
        using var graphics = Drawing.Graphics.FromImage(picture);
        using var brush = new Drawing.SolidBrush(Drawing.Color.FromArgb(222, 194, 145));
        graphics.Clear(palette[i % palette.Length]); graphics.FillEllipse(brush, 90, 50, 150, 150);
        picture.Save(path, Drawing.Imaging.ImageFormat.Png); paths.Add(path);
      }
      Store = new SettingsStore(Path.Combine(root, "manager-settings.json"));
      Store.Save(new AppSettings { LibraryPath = library, LocalWallpaperPaths = paths, StartWithWindows = true,
        ExtensionData = new() { ["fixtureUnrelated"] = JsonSerializer.SerializeToElement("preserve") } });
      var thread = Environment.CurrentManagedThreadId;
      async Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
      {
        token.ThrowIfCancellationRequested();
        Require(script == runtime.ManagerCommandScript && Environment.CurrentManagedThreadId == thread,
          "The fixture requested a client lifecycle script or left the UI thread.");
        var action = Argument(args, "-Action"); Calls.Add(action);
        if (_commands.Remove(action, out var gate)) await gate.Wait(token);
        object response = action switch
        {
          "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fake-package", "ChatGPT.exe") } },
          "SetWallpaper" => new { themeId = "a6-fixture", name = "Fixture", mediaType = "image", mediaPath = Argument(args, "-Path") },
          "Pause" => new { paused = true },
          _ => throw new InvalidOperationException("Unexpected A6 fake command: " + action),
        };
        return new ProcessResult(0, JsonSerializer.Serialize(response), "");
      }
      Service = new DreamSkinService(runtime, Execute, Host, Path.Combine(root, "native-cache"));
      Model = new ManagerViewModel(Service, Store, enableStartupIntegration: false);
      Model.PropertyChanged += (_, _) => Require(Environment.CurrentManagedThreadId == thread, "Model updates left the UI dispatcher.");
      Pump(Model.InitializeAsync(), "initialize A6 media"); Pump(Model.ThumbnailsReady, "A6 thumbnails");
      Require(Model.Wallpapers.Count == 12 && Model.Wallpapers.All(card => card.Thumbnail is { IsFrozen: true }),
        "A6 fixture images did not load.");
      Window = new ManagerWindow(Model, enableTray: false, previewCacheRoot: Path.Combine(root, "preview-cache"));
      View = Window.RootView; Window.Content = null;
      View.DataContext = Model;
      Wpf.Documents.TextElement.SetFontFamily(View, Window.FontFamily);
      Wpf.Documents.TextElement.SetFontSize(View, Window.FontSize);
      View.UseLayoutRounding = true; View.SnapsToDevicePixels = true;
      Layout(View, new Wpf.Size(1280, 800));
    }
    public void Dispose()
    { Model.Dispose(); Window.RequestExit(); Window.Dispose(); Service.Dispose(); Drain(); }
  }

  private static string Argument(IReadOnlyList<string> args, string name)
  {
    var index = args.ToList().IndexOf(name);
    return index >= 0 && index + 1 < args.Count ? args[index + 1] : throw new InvalidOperationException("Missing fixture argument: " + name);
  }

  private sealed class FakeHost : IWallpaperHost
  {
    private Gate? _gate;
    public Task Entered => _gate?.Entered ?? throw new InvalidOperationException("The host is not held.");
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    public int RevealPercent { get; private set; } = 25;
    public WallpaperFitMode FitMode { get; private set; }
    public long ActiveGeneration { get; private set; }
    public string? LastError { get; set; }
    public string? RequestedMedia { get; private set; }
    public string? Media { get; private set; }
    public int Commits { get; private set; }
    public int Touches { get; private set; }
    public bool FailNext { get; set; }
    public void HoldNext() { Require(_gate is null, "The fake host is already held."); _gate = new Gate(); }
    public void Release() => (_gate ?? throw new InvalidOperationException("No held host.")).Release();
    public async Task ApplyAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> executables,
      CancellationToken cancellationToken, WallpaperPresentation? presentation = null)
    {
      Touches++; RequestedMedia = mediaPath; var gate = _gate;
      try
      {
        if (gate is not null) await gate.Wait(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (FailNext) { FailNext = false; throw new IOException("Fixture media loading failed."); }
        var options = presentation ?? WallpaperPresentation.Default; options.Validate();
        Media = mediaPath; RevealPercent = options.RevealPercent; FitMode = options.Fit;
        IsActive = true; IsPaused = false; ActiveGeneration++; Commits++; LastError = null;
      }
      finally { if (ReferenceEquals(gate, _gate)) _gate = null; }
    }
    public void SetReveal(int value) { Touches++; RevealPercent = value; }
    public void Pause() { Touches++; IsActive = false; IsPaused = Media is not null; }
    public void Resume() { Touches++; IsActive = Media is not null; IsPaused = false; }
    public void Remove() { Touches++; IsActive = false; IsPaused = false; Media = null; LastError = null; }
    public void Dispose() { IsActive = false; IsPaused = false; Media = null; }
  }
}
