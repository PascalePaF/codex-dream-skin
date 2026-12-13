using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Imaging = System.Windows.Media.Imaging;
using Media = System.Windows.Media;
using Fixture = CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerWallpaperScheduleSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-schedule-" + Guid.NewGuid().ToString("N"));
    var previous = SynchronizationContext.Current;
    var report = new List<string>();
    Directory.CreateDirectory(root);
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      ValidateStorage(root);
      report.Add("PASS old profile remains disabled, unknown fields retained, invalid identities/parameters/overlaps rejected atomically");
      RunSchedule(runtime, root, report);
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-schedule-self-test.log"), report);
      if (!Path.GetFileName(root).StartsWith("codex-schedule-", StringComparison.Ordinal) ||
          Path.GetDirectoryName(Path.GetFullPath(root)) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
        throw new IOException("Unexpected schedule fixture directory.");
      SettingsStore.EnsureNoReparsePoints(root);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void ValidateStorage(string root)
  {
    var path = Path.Combine(root, "legacy.json");
    File.WriteAllText(path, JsonSerializer.Serialize(new { LibraryPath = root, Future = 17 }));
    var store = new SettingsStore(path);
    var legacy = store.Load();
    Require(legacy.WallpaperSchedule is null, "An old installation acquired a schedule.");
    var entry = new WallpaperScheduleEntry
    {
      Id = Guid.NewGuid().ToString("N"), Minute = 0, Days = 1, Enabled = true, Title = "A",
      MediaId = ManagerPlaybackHandoff.Key("A"), Snapshot = JsonSerializer.SerializeToElement(WallpaperPresentation.Default),
      ExtensionData = new() { ["FutureEntry"] = JsonSerializer.SerializeToElement("preserved") }
    };
    legacy.WallpaperSchedule = new() { Entries = [entry], ExtensionData = new() { ["FutureList"] = JsonSerializer.SerializeToElement(42) } };
    store.Save(legacy);
    legacy.WallpaperSchedule.ExtensionData = null; entry.ExtensionData = null; legacy.ExtensionData = null;
    store.Save(legacy);
    var saved = store.Load();
    Require(saved.ExtensionData!["Future"].GetInt32() == 17 && saved.WallpaperSchedule!.ExtensionData!["FutureList"].GetInt32() == 42 &&
      saved.WallpaperSchedule.Entries[0].ExtensionData!["FutureEntry"].GetString() == "preserved", "Unknown settings were overwritten.");
    var original = File.ReadAllBytes(path);
    void Reject(Action<WallpaperSchedule> edit)
    {
      var invalid = store.Load(); edit(invalid.WallpaperSchedule!);
      try { store.Save(invalid); throw new InvalidOperationException("Accepted invalid schedule."); }
      catch (Exception error) when (error is InvalidDataException or ArgumentException) { }
      Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(original), "A failed edit altered the saved version.");
    }
    Reject(plan => plan.Entries[0].MediaId = Path.Combine(root, "unknown.png"));
    Reject(plan => plan.Entries[0].Snapshot = JsonSerializer.SerializeToElement(WallpaperPresentation.Default with { RevealPercent = 120 }));
    Reject(plan => plan.Entries[0].Days = 0);
    Reject(plan => plan.Entries[0].Minute = 1440);
    Reject(plan => plan.Entries.Add(new() { Id = Guid.NewGuid().ToString("N"), Title = "B", GroupId = "all", Days = 1, Minute = 0, Enabled = true }));
    var calendar = new WallpaperScheduleCalendar();
    var monday = new DateTime(2026, 12, 14);
    calendar.Observe(monday, legacy.WallpaperSchedule, out var due);
    Require(due is null && calendar.Next(monday, legacy.WallpaperSchedule) == monday.AddDays(7), "Startup repeated an old slot.");
    calendar.Observe(monday.AddDays(7), legacy.WallpaperSchedule, out due);
    Require(due?.Minute == 0 && !calendar.Observe(monday.AddDays(7).AddSeconds(30), legacy.WallpaperSchedule, out _),
      "Monday midnight or duplicate-tick handling failed.");
    calendar.Observe(monday.AddDays(7).AddMinutes(1), legacy.WallpaperSchedule, out _);
    calendar.Observe(monday.AddDays(7), legacy.WallpaperSchedule, out due);
    Require(due is null, "A wall-clock rollback repeated a consumed minute.");
  }

  private static void RunSchedule(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var library = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
    var paths = new[] { "A · 晨光", "B · 夏日", "C · 星夜" }.Select(name => Path.Combine(library, name + ".png")).ToArray();
    for (var i = 0; i < paths.Length; i++) Fixture.WriteImage(paths[i], i);
    var store = new SettingsStore(Path.Combine(root, "fixture.json"));
    var settings = new AppSettings { LibraryPath = library };
    var group = WallpaperLibraryState.CreateGroup(settings, "日间与夜间");
    group.WallpaperKeys.AddRange(paths.Skip(1));
    store.Save(settings);
    var host = new Fixture.FixtureHost();
    var connected = true; var scans = 0;
    var monday = new DateTime(2026, 12, 14);
    var now = monday.AddMinutes(475);
    var clock = new Fixture.FixtureClock();
    var catalog = new WallpaperCatalog();
    TaskCompletionSource? held = null;
    async Task<IReadOnlyList<WallpaperItem>> Scan(string directory, string? query, CancellationToken token)
    {
      scans++;
      if (held is not null) await held.Task.WaitAsync(token);
      return await catalog.LoadAsync(directory, query, token);
    }
    Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      object result = args[args.ToList().IndexOf("-Action") + 1] switch
      {
        "NativeClientInfo" => new { codexRunning = connected, executables = new[] { Path.Combine(root, "fixture.exe") } },
        "SetWallpaper" => new { themeId = "fixture", name = "fixture", mediaType = "image", mediaPath = args[args.ToList().IndexOf("-Path") + 1] },
        "Pause" => new { paused = true },
        _ => throw new InvalidOperationException("Unexpected client command.")
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(result), ""));
    }
    using var service = new DreamSkinService(runtime, Execute, host, Path.Combine(root, "native"), () => connected);
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false, loadLibrary: Scan)
      { ScheduleLocalTime = () => now, PlaylistClock = clock };
    Fixture.Pump(model.InitializeAsync());
    WallpaperCard Card(int index) => model.Wallpapers.Single(card => card.Item.Path == paths[index]);
    void Tick(int day, int hour, int minute = 0)
    {
      now = monday.AddDays(day).AddHours(hour).AddMinutes(minute);
      Fixture.Pump(model.TickWallpaperScheduleAsync());
    }
    bool Add(string time, int days, string? groupId = null)
    {
      var task = model.SaveScheduleEntryAsync(null, time, days, groupId); Fixture.Pump(task); return task.Result;
    }
    Require(!model.ScheduleEnabled && !Add("08:00", 31), "An empty preview was accepted.");
    model.SelectedWallpaper = Card(0); model.Brightness = 23; model.RevealPercent = 44; model.ZoomPercent = 127;
    var snapshot = model.DraftPresentation;
    Require(!Add("25:00", 31) && !Add("08:60", 31) && !Add("08:00", 0) && Add("8：00", 31) &&
      !Add("08:00", 1) && Add("08:00", 96), "Time, weekday or collision checks failed.");
    var weekend = model.ScheduleRows.Single(row => row.Days == 96);
    Require(model.SetScheduleEntryEnabled(weekend.Id, false) && model.RemoveScheduleEntry(weekend.Id) &&
      Add("12:00", 127, group.Id) && Add("19:00", 127, group.Id), "Adding, disabling or deleting a slot failed.");
    var before = scans;
    Tick(0, 8);
    Require(host.Played.Count == 0 && !model.ScheduleEnabled && scans == before, "Adding an entry enabled scheduling or scanned while disabled.");
    now = monday.AddMinutes(479);
    CheckLayout(model);
    Require(model.SetScheduleEnabled(true), "Could not enable schedule.");
    model.SelectedWallpaper = Card(2); model.Brightness = -15;
    var draft = model.DraftPresentation;
    Tick(0, 8);
    Require(host.Played.SequenceEqual([paths[0]]) && host.Presentation == snapshot && model.DraftPresentation == draft &&
      model.SelectedWallpaper == Card(2), "Schedule lost the snapshot or overwrote an unrelated preview. " + model.ScheduleMessage + model.Message);
    before = scans;
    Tick(0, 8); Tick(0, 8, 1); Tick(0, 8);
    Require(scans == before && host.Played.Count == 1, "A repeated minute scanned or applied twice.");
    Tick(0, 12); Tick(0, 19);
    Require(host.Played.SequenceEqual(paths) && host.Presentation == WallpaperPresentation.Default,
      "A group did not rotate in order, or applied the draft instead of saved parameters.");
    var persisted = new SettingsStore(store.SettingsPath).Load().WallpaperSchedule!;
    Require(persisted.Enabled && persisted.Entries.Single(item => item.GroupId is null).Presentation() == snapshot &&
      persisted.Entries.Where(item => item.GroupId == group.Id).All(item => item.LastMember == ManagerPlaybackHandoff.Key(paths[2])),
      "Restart would lose a preview or repeat the previous group member.");
    var restarted = new WallpaperScheduleCalendar();
    restarted.Observe(now.AddMinutes(-1), persisted, out _); restarted.Observe(now, persisted, out var repeated);
    Require(repeated is null, "A persisted slot replayed after restart.");
    report.Add("PASS disabled by default, explicit activation, isolated snapshot, collisions, stable wall clock and group rotation");

    now = monday.AddDays(1).AddHours(8);
    model.NotifyManualWallpaperAction(); Fixture.Pump(model.ApplyAsync());
    before = host.Played.Count; Tick(1, 8);
    Require(host.Played.Count == before, "A manual choice was overwritten within its minute.");
    Fixture.Pump(model.TogglePauseAsync()); Tick(1, 12); Fixture.Pump(model.TogglePauseAsync()); Tick(1, 12);
    model.DisplaySession.Update(locked: true); Tick(1, 19); model.DisplaySession.Update(locked: false); Tick(1, 19, 1);
    connected = false; model.RefreshStatus(); Tick(2, 8); connected = true; model.RefreshStatus(); Tick(2, 8, 1);
    Require(host.Played.Count == before, "Paused, locked or absent client triggered a switch or replay.");
    Require(model.ReserveUpdate(), "Failed to reserve an idle update.");
    Tick(2, 12); model.ReleaseUpdateReservation(); Tick(2, 12);
    Require(host.Played.Count == before, "A reserved upgrade triggered an apply.");
    held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    now = monday.AddDays(2).AddHours(19);
    var pending = model.TickWallpaperScheduleAsync();
    Require(!pending.IsCompleted && !model.CanReserveUpdate, "Schedule scan did not protect update exclusivity.");
    model.NotifyManualWallpaperAction(); held.TrySetResult(); held = null;
    Fixture.Pump(model.ApplyAsync()); Fixture.Pump(pending);
    Require(host.Played.Count == before + 1 && host.Played[^1] == paths[2], "A delayed schedule superseded a manual click.");
    report.Add("PASS pause, lock, client absence, no catch-up, update exclusion and a manual click during enumeration");

    model.SetPlaylistPanelOpen(true); Fixture.Pump(model.PlaylistListingReady);
    model.PlaylistMode = PlaylistMode.Loop; model.SelectPlaylistMembers(true); model.CommitPlaylistInterval("30");
    Fixture.Pump(model.ApplyPlaylistAsync());
    if (model.IsPlaylistChoicePending) Fixture.Pump(model.ApplyPlaylistAsync(PlaylistParameterChoice.Saved));
    Require(model.PlaylistRunning, "Expected an active manual playlist.");
    before = host.Played.Count;
    clock.Advance(13); host.Fail = true; Tick(3, 8); host.Fail = false;
    Require(model.PlaylistRunning && model.ScheduleError && !model.WallpaperHasError && model.WallpaperRunning && host.Played.Count == before,
      "A failed scheduled switch discarded existing playback or marked it as broken.");
    clock.Advance(16); Fixture.Pump(model.TickPlaylistAsync()); Require(host.Played.Count == before, "Failed apply shortened the old interval.");
    clock.Advance(1); Fixture.Pump(model.TickPlaylistAsync()); Require(host.Played.Count == before + 1, "Failed apply restarted the old interval.");
    Tick(3, 12); Require(!model.PlaylistRunning && host.Played.Count == before + 2, "A successful scheduled switch did not replace playback.");
    host.Hold(); now = monday.AddDays(3).AddHours(19);
    pending = model.TickWallpaperScheduleAsync(); Fixture.Pump(host.Entered);
    Require(!model.CanReserveUpdate, "A scheduled apply overlapped an update.");
    model.NotifyManualWallpaperAction(); Fixture.Pump(model.RemoveAsync()); host.Release(); Fixture.Pump(pending); Tick(3, 19);
    Require(!host.IsActive && host.MaxConcurrent == 1 && host.Played.Count == before + 2, "A removed wallpaper reappeared.");
    Fixture.Pump(model.RemoveLibraryItemAsync(Card(0))); Tick(4, 8);
    Require(!host.IsActive && model.ScheduleError && File.Exists(paths[0]), "An excluded source was used or deleted.");
    Fixture.Pump(model.DeleteGroupAsync(model.Groups.Single(item => item.Id == group.Id)));
    Tick(4, 12);
    Require(!host.IsActive && model.ScheduleError && model.ScheduleRows.Any(row => row.SourceLabel == "分组已移除"),
      "A missing group silently fell back to all wallpapers.");
    foreach (var row in model.ScheduleRows.ToArray()) Require(model.RemoveScheduleEntry(row.Id), "Deleting an unused slot failed.");
    Require(!model.ScheduleEnabled && !model.ScheduleRows.Any(), "An empty plan stayed enabled.");
    report.Add("PASS failed schedule retains the old playlist interval, success replaces it, remove interrupts a pending apply, excluded media never runs");
  }

  private static void CheckLayout(ManagerViewModel model)
  {
    var panel = new WallpaperSchedulePanel { DataContext = model };
    var root = new Controls.Border { Child = panel, UseLayoutRounding = true };
    root.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
    var theme = new ManagerTheme(false); theme.Register(root.Resources);
    root.SetResourceReference(Controls.Border.BackgroundProperty, "SurfaceBrush");
    Wpf.Documents.TextElement.SetFontFamily(root, new Media.FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"));
    using var presentation = new Fixture.OffscreenSource(root);
    foreach (var width in new[] { 280, 680 })
    {
      theme.Apply(width == 680);
      root.Measure(new Wpf.Size(width, double.PositiveInfinity)); Fixture.Drain();
      root.Measure(new Wpf.Size(width, double.PositiveInfinity));
      var height = Math.Ceiling(root.DesiredSize.Height);
      root.Arrange(new Wpf.Rect(0, 0, width, height)); root.UpdateLayout(); Fixture.Drain(); root.UpdateLayout();
      Require(panel.ScheduleList.Items.Count == 3 && !panel.HasPendingTextEdit && panel.Days.ActualWidth > 180 &&
        panel.SaveScheduleButton.ActualHeight >= 26 && panel.ScheduleSwitch.ActualWidth >= 40, "Schedule controls were clipped or not bound.");
      var bitmap = new Imaging.RenderTargetBitmap(width, (int)height, 96, 96, Media.PixelFormats.Pbgra32);
      bitmap.Render(root); var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
      using var output = File.Create(Path.Combine(Path.GetTempPath(), $"codex-schedule-{width}.png")); encoder.Save(output);
    }
    panel.TimeEditor.Text = "09:12"; Require(panel.HasPendingTextEdit, "An edit did not block automatic updates.");
    Fixture.Click(panel.ResetScheduleButton); Require(!panel.HasPendingTextEdit, "Reset did not release automatic updates.");
    void Toggle(bool enabled)
    {
      panel.ScheduleSwitch.SetCurrentValue(Controls.Primitives.ToggleButton.IsCheckedProperty, enabled);
      panel.ScheduleSwitch.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
      Fixture.Drain(); root.UpdateLayout();
      Require(model.ScheduleEnabled == enabled && panel.ScheduleSwitch.IsChecked == enabled, "The master switch did not persist.");
    }
    Toggle(true); Toggle(false);
    var row = (Controls.ContentPresenter)panel.ScheduleList.ItemContainerGenerator.ContainerFromIndex(0);
    var edit = (Controls.Button)panel.ScheduleList.ItemTemplate.FindName("EditScheduleButton", row);
    Fixture.Click(edit);
    Require(panel.HasPendingTextEdit && panel.TimeEditor.Text == "08:00", "Editing did not load the saved time.");
    panel.TimeEditor.Text = "08:05"; Fixture.Click(panel.SaveScheduleButton); Fixture.Drain();
    Require(!panel.HasPendingTextEdit && model.ScheduleRows.First().Time == "08:05", "The schedule editor failed to save.");
    var restore = model.SaveScheduleEntryAsync(model.ScheduleRows.First().Id, "08:00", 31, null);
    Fixture.Pump(restore); Require(restore.Result && !model.ScheduleEnabled, "Editing automatically enabled a disabled schedule.");
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("Wallpaper schedule: " + message); }
}
