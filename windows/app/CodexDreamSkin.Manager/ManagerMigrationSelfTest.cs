using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wpf = System.Windows;
using static CodexDreamSkin.Manager.WallpaperLibraryState;

namespace CodexDreamSkin.Manager;

internal static class ManagerMigrationSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var context = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(null);
    var directory = Path.Combine(Path.GetTempPath(), "codex-migration-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var report = new List<string>();
    try
    {
      var preview = RoundTripAsync(runtime, directory, report).GetAwaiter().GetResult();
      CheckPlaylistIntervals(preview.File, report);
      RejectInvalid(preview.File, report);
      CheckRollback(directory, report);
      CheckPanel(preview, report);
      report.Add("PASS generated media, isolated settings, no real clients or activation");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(context);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-migration-self-test.log"), report);
      if (Path.GetDirectoryName(Path.GetFullPath(directory)) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
          Path.GetFileName(directory).StartsWith("codex-migration-", StringComparison.Ordinal))
      {
        SettingsStore.EnsureNoReparsePoints(directory);
        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
          SettingsStore.EnsureNoReparsePoints(path);
        Directory.Delete(directory, true);
      }
    }
  }

  private static async Task<ManagerMigrationPreview> RoundTripAsync(RuntimeProvisioner runtime, string directory, List<string> report)
  {
    var source = Path.Combine(directory, "first-PC");
    var target = Path.Combine(directory, "second-PC");
    WallpaperItem Image(string root, string name, Color color, bool workshop = false)
    {
      Directory.CreateDirectory(root);
      var path = Path.Combine(root, name + ".png");
      using (var bitmap = new Bitmap(12, 12))
      { using var surface = Graphics.FromImage(bitmap); surface.Clear(color); bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png); }
      var item = new WallpaperItem(path, name, ".png", WallpaperKind.Image, new FileInfo(path).Length, File.GetLastWriteTime(path));
      return !workshop ? item : item with { Source = WallpaperSource.WallpaperEngine,
        WallpaperEngineReference = new WallpaperEngineReference
        { WorkshopId = "991337", WorkshopRoot = root, RelativePath = Path.GetFileName(path), Name = name } };
    }
    var local = Image(source, "sensitive-original", Color.Teal);
    var workshop = Image(source, "private-workshop", Color.Orange, true);
    var missing = Image(source, "same-name", Color.Moccasin);
    var duplicate = Image(source, "two-copies", Color.Navy);
    var moved = Image(target, "renamed", Color.Teal);
    var relocated = Image(target, "changed", Color.LightBlue, true);
    var wrong = Image(target, "same-name", Color.Blue);
    var targetItems = new[] { moved, relocated, wrong, Image(target, "dup-A", Color.Navy), Image(target, "dup-B", Color.Navy) };

    var style = new StatusbarMetricStyle { Icon = "bolt", TextColor = "#102030", IconColor = "#FFFFFF", DetailTextColor = "#000000", DetailAccentColor = "#55BB77" };
    var initial = new AppSettings { LibraryPath = source, StartWithWindows = true, AutoCheckUpdates = false,
      CodexStatusbar = new() { Enabled = true, TransparentBackground = true, FirstText = true, Appearance = new() { Session = style } },
      ExtensionData = new() { ["FutureScheduler"] = JsonSerializer.SerializeToElement(new { program = "private-marker" }) }
    };
    var group = CreateGroup(initial, "海边");
    group.WallpaperKeys.AddRange(new[] { local.Path, missing.Path, duplicate.Path, Path.Combine(source, "removed.png") });
    var engine = CreateGroup(initial, "Wallpaper Engine"); engine.WallpaperKeys.Add(workshop.Path);
    ReorderGroup(initial, group.Id, AllGroupId, after: false);
    RenameGroup(initial, FavoritesGroupId, "常用");
    initial.FavoriteWallpaperKeys.AddRange(new[] { local.Path, workshop.Path });
    initial.GroupPlaylists[group.Id] = new() { IntervalSeconds = 120, Mode = PlaylistMode.Shuffle,
      LoopIntervalSeconds = 30, ShuffleIntervalSeconds = 604800,
      Members = new() { local.Path, missing.Path }, Durations = new() { [local.Path] = 73 } };
    var sourceStore = new SettingsStore(Path.Combine(source, "settings.json")); sourceStore.Save(initial);
    var saved = new WallpaperPresentation(67, WallpaperFitMode.Fit)
      { Highlights = 11, IsMuted = false, MediaMode = WallpaperMediaMode.Still, CropTopPercent = 5.5, CropRightPercent = 3 };
    var sourceProfiles = new WallpaperPresentationProfiles(Path.Combine(source, "wallpaper-presentations.json"));
    _ = sourceProfiles.Load();
    sourceProfiles.Save(new Dictionary<string, WallpaperPresentation> { [local.Path] = saved, [workshop.Path] = saved with { RevealPercent = 41 } });
    var host = new ManagerA11StateSelfTest.HeldHost();
    ManagerViewModel Model(SettingsStore store, string native, WallpaperItem[] items) => new(
      new DreamSkinService(runtime, (_, _, _) => throw new InvalidOperationException("Unexpected command."),
        host, native, clientRunningProbe: () => false),
      store, enableStartupIntegration: false, loadLibrary: (_, _, _) => Task.FromResult<IReadOnlyList<WallpaperItem>>(items));
    using var export = Model(sourceStore, source, new[] { local, workshop, missing, duplicate });
    var transfer = Path.Combine(directory, "settings.dreamskin.json");
    var data = await export.ExportMigrationAsync(() =>
    {
      Require(export.IsCacheBusy && !export.CanManageCache && !export.CanReserveUpdate && !export.ReserveUpdate(),
        "The file picker did not exclude cache maintenance and updates.");
      return transfer;
    }, default);
    var bytes = File.ReadAllText(transfer);
    Require(data.Omitted == 1 && data.Items.Length == 4 && bytes.Contains("991337") &&
      data.Groups[0].Playback is { Interval: 604800, LoopInterval: null, ShuffleInterval: null } &&
      !bytes.Contains("loopInterval") && !bytes.Contains("shuffleInterval") &&
      !new[] { "private-", "sensitive-", "first-PC", "FutureScheduler", "StartWithWindows", "AutoCheck", "Enabled", "LibraryPath",
        "WallpapEREngineImports", "relativePath", "workshopRoot", "mediaPath", "ExtensionData", "sessionId", "runtime" }
      .Any(marker => bytes.Contains(marker, StringComparison.OrdinalIgnoreCase)), "A transfer omitted metadata or exposed machine-specific data.");
    await RejectAsync(async () => await export.ExportMigrationAsync(() => transfer, default));
    Require(File.ReadAllText(transfer) == bytes && !export.IsCacheBusy, "A refused overwrite damaged a file or leaked the reservation.");
    Require(export.ReserveUpdate(), "A completed export still blocked updates.");
    var opened = false;
    try { await RejectAsync(async () => await export.PreviewMigrationAsync(() => { opened = true; return transfer; }, default)); }
    finally { export.ReleaseUpdateReservation(); }
    Require(!opened && export.CanManageCache, "An update reservation did not block migration before the file picker.");
    report.Add("PASS whitelist export without paths, filenames, machine settings or activation, exclusive operations, no accidental overwrite");

    var targetStore = new SettingsStore(Path.Combine(target, "settings.json"));
    targetStore.Save(new() { LibraryPath = target, ExtensionData = new() { ["FutureScheduler"] = JsonSerializer.SerializeToElement(73) } });
    using var model = Model(targetStore, target, targetItems);
    var original = File.ReadAllBytes(targetStore.SettingsPath);
    var preview = await model.PreviewMigrationAsync(() => transfer, default);
    var profileFile = Path.Combine(target, "wallpaper-presentations.json");
    Require(!model.IsCacheBusy && preview.Plan.Match is { Missing: 1, Ambiguous: 1 } &&
      preview.Plan.Match.Keys.OfType<string>().ToHashSet().SetEquals(new[] { moved.Path, relocated.Path }) &&
      original.SequenceEqual(File.ReadAllBytes(targetStore.SettingsPath)) && !File.Exists(profileFile),
      "Preview wrote data or matched a same-name or duplicate local file.");
    var movedBytes = File.ReadAllBytes(moved.Path);
    var modified = movedBytes.ToArray(); modified[^1] ^= 1;
    File.WriteAllBytes(moved.Path, modified);
    await RejectAsync(async () => await model.ConfirmMigrationAsync(preview, false, default));
    File.WriteAllBytes(moved.Path, movedBytes);
    Require(original.SequenceEqual(File.ReadAllBytes(targetStore.SettingsPath)) && !File.Exists(profileFile), "Stale preview wrote files.");
    preview = await model.PreviewMigrationAsync(() => transfer, default);
    await model.ConfirmMigrationAsync(preview, false, default);
    var merged = targetStore.Load();
    var dest = merged.LibraryGroups.Single(g => g.Name == "海边");
    var playlist = merged.GroupPlaylists[dest.Id];
    var profiles = new WallpaperPresentationProfiles(profileFile).Load();
    var backup = Directory.GetDirectories(Path.Combine(target, "migration-backups")).Single();
    Require(original.SequenceEqual(File.ReadAllBytes(Path.Combine(backup, "manager-settings.json"))) &&
      File.Exists(Path.Combine(backup, "wallpaper-presentations.json.absent")) && merged.LibraryPath == target &&
      !merged.StartWithWindows && merged.AutoCheckUpdates && !model.StatusbarEnabled && merged.ExtensionData!["FutureScheduler"].GetInt32() == 73 &&
      merged.CodexStatusbar.Appearance.Session == style && merged.CodexStatusbar.TransparentBackground && model.StatusbarFirstText &&
      merged.LibraryGroupOrder.First() == dest.Id && DisplayName(merged, FavoritesGroupId) == "常用" &&
      merged.FavoriteWallpaperKeys.SequenceEqual(new[] { moved.Path, relocated.Path }) && dest.WallpaperKeys.SequenceEqual(new[] { moved.Path }) &&
      merged.LibraryGroups.Single(g => g.Name == "Wallpaper Engine").WallpaperKeys.SequenceEqual(new[] { relocated.Path }) &&
      playlist.Mode == PlaylistMode.Shuffle && playlist.Members!.Single() == moved.Path && playlist.Durations![moved.Path] == 73 &&
      playlist is { IntervalSeconds: 604800, LoopIntervalSeconds: null, ShuffleIntervalSeconds: null } &&
      profiles[moved.Path] == saved && profiles[relocated.Path].RevealPercent == 41 && !host.IsActive && !model.PlaylistRunning,
      "Cross-machine migration omitted data, activated playback or overwrote device-specific settings.");
    report.Add("PASS Workshop ID, renamed exact content, same-name rejection, duplicate and missing items, stale preview, backup and cross-machine merge");

    var repeat = await model.PreviewMigrationAsync(() => transfer, default);
    var unchanged = File.ReadAllBytes(targetStore.SettingsPath);
    await model.ConfirmMigrationAsync(repeat, false, default);
    Require(!repeat.Plan.Changes(true) && unchanged.SequenceEqual(File.ReadAllBytes(targetStore.SettingsPath)) &&
      Directory.GetDirectories(Path.Combine(target, "migration-backups")).Length == 1, "Repeated import was not a no-op.");

    model.StatusbarFirstText = false;
    var protectedPreview = await model.PreviewMigrationAsync(() => transfer, default);
    Require(protectedPreview.Plan.StatusConflict && !protectedPreview.Plan.Changes(false) &&
      protectedPreview.Plan.Changes(true), "A custom display preference was overwritten without an opt-in.");
    model.StatusbarTotal = false;
    await RejectAsync(async () => await model.ConfirmMigrationAsync(protectedPreview, true, default));
    var explicitStyle = await model.PreviewMigrationAsync(() => transfer, default);
    await model.ConfirmMigrationAsync(explicitStyle, true, default);
    Require(model.StatusbarFirstText && model.StatusbarTotal && !model.StatusbarEnabled, "Explicit style replacement changed activation or dropped style.");

    merged = targetStore.Load();
    var oldGroup = merged.GroupPlaylists[dest.Id];
    oldGroup.IntervalSeconds = 120; oldGroup.LoopIntervalSeconds = 30; oldGroup.ShuffleIntervalSeconds = 604800;
    var same = WallpaperMigration.Merge(data, preview.Plan.Match, merged, profiles);
    Require(same.Conflicts == 0 && oldGroup.ShuffleIntervalSeconds == 604800,
      "Equivalent old timing conflicted with a new transfer or was changed during preview.");
    merged = targetStore.Load(); profiles[moved.Path] = saved with { RevealPercent = 58 };
    merged.GroupPlaylists[dest.Id].IntervalSeconds = 420;
    var conflict = WallpaperMigration.Merge(data, preview.Plan.Match, merged, profiles);
    Require(conflict.Conflicts == 2 && conflict.Profiles[moved.Path].RevealPercent == 58 &&
      conflict.Settings.GroupPlaylists[dest.Id].IntervalSeconds == 420, "Local parameters or playlist conflicts were ignored.");
    report.Add("PASS idempotent repeat, detected changed settings, retained local parameters and playlist, optional display replacement only");
    return protectedPreview;
  }

  private static void CheckPlaylistIntervals(WallpaperMigration.Package valid, List<string> report)
  {
    var legacy = JsonNode.Parse(WallpaperMigration.Encode(valid))!;
    foreach (var item in legacy["items"]!.AsArray())
      if (item!["parameters"] is JsonObject parameters)
      {
        parameters.Remove("cropTopPercent");
        parameters.Remove("cropRightPercent");
      }
    var playback = legacy["groups"]![0]!["playback"]!.AsObject();
    playback["interval"] = 120;
    var parsed = WallpaperMigration.Parse(Encoding.UTF8.GetBytes(legacy.ToJsonString()));
    Require(parsed.Groups[0].Playback is { Interval: 120, LoopInterval: null, ShuffleInterval: null } &&
      parsed.Items.All(item => item.Parameters?.HasManualCrop != true) &&
      JsonNode.DeepEquals(legacy, JsonNode.Parse(WallpaperMigration.Encode(parsed))), "Legacy parameters and group intervals did not round trip.");

    var group = new WallpaperGroupPlaylist { IntervalSeconds = 120 };
    var oldHash = ManagerPlaybackHandoff.Digest("""{"Mode":0,"IntervalSeconds":120,"Members":null,"Durations":null}""");
    Require(ManagerPlaybackHandoff.Options(group) == oldHash && group.EffectiveIntervalSeconds == 120,
      "The A13 playback handoff cannot be resumed.");
    var editor = new EditorMemory().Capture();
    Require((int)PlaylistMode.Loop == 0 && (int)PlaylistMode.Sequential == 1 && (int)PlaylistMode.Shuffle == 2 &&
      (int)PlaylistMode.RepeatOne == 3 && group.Mode == PlaylistMode.Loop, "Legacy modes or the default were renumbered.");
    foreach (var (mode, expected) in new[] { (PlaylistMode.Loop, 70), (PlaylistMode.Shuffle, 90),
        (PlaylistMode.Sequential, 120), (PlaylistMode.RepeatOne, 120),
        (PlaylistMode.ReverseLoop, 120), (PlaylistMode.ReverseOnce, 120) })
    {
      var previous = new WallpaperGroupPlaylist { Mode = mode, IntervalSeconds = 120,
        LoopIntervalSeconds = 70, ShuffleIntervalSeconds = 90, Members = ["A"], Durations = new() { ["A"] = 73 } };
      var hash = ManagerPlaybackHandoff.Options(previous);
      var current = previous.UnifiedCopy();
      Require(current.Mode == mode && current.IntervalSeconds == expected &&
        current is { LoopIntervalSeconds: null, ShuffleIntervalSeconds: null } &&
        current.Members!.Single() == "A" && current.Durations!["A"] == 73 &&
        !ReferenceEquals(previous.Members, current.Members) && !ReferenceEquals(previous.Durations, current.Durations) &&
        ManagerPlaybackHandoff.Options(previous) == hash, "Upgrading a playlist changed membership, overrides or the legacy handoff.");
      var fallback = mode switch
      {
        PlaylistMode.ReverseLoop => PlaylistMode.Loop, PlaylistMode.ReverseOnce => PlaylistMode.Sequential, _ => mode
      };
      var encoded = JsonSerializer.SerializeToUtf8Bytes(current);
      var disk = JsonNode.Parse(encoded)!.AsObject();
      Require(disk["Mode"]!.GetValue<int>() == (int)fallback && disk.ContainsKey("Reverse") == (mode != fallback) &&
        JsonSerializer.Deserialize<WallpaperGroupPlaylist>(encoded)!.HasSameOptions(current),
        "Saved playback changed an old mode or lost the new direction.");
      // Model A40's settings reader, which drops unrecognized properties.
      disk.Remove("Reverse");
      var legacyGroup = JsonSerializer.Deserialize<WallpaperGroupPlaylist>(disk.ToJsonString())!;
      Require(legacyGroup.Mode == fallback && legacyGroup.IntervalSeconds == expected &&
        legacyGroup.Members!.Single() == "A" && legacyGroup.Durations!["A"] == 73,
        "An older reader would reject the group or lose its timing or membership.");
      foreach (var next in Enum.GetValues<PlaylistMode>())
      {
        current.Mode = next;
        Require(current.EffectiveIntervalSeconds == expected, "Changing mode revived a discarded interval.");
      }

      playback["mode"] = (int)mode; playback["loopInterval"] = 70; playback["shuffleInterval"] = 90;
      var imported = WallpaperMigration.Parse(Encoding.UTF8.GetBytes(legacy.ToJsonString())).Groups[0].Playback!;
      Require(imported.Mode == mode && imported.Interval == expected && imported.LoopInterval is null &&
        imported.ShuffleInterval is null && imported.Durations.Single().Seconds == 73, "Old transfer chose the wrong interval.");

      editor.PlaylistTimings[AllGroupId] = new(mode, 120, 70, 90);
      var draft = EditorMemory.Encode(editor);
      var timings = JsonNode.Parse(draft)!["playlistTimings"]!.AsObject();
      var key = mode == fallback ? AllGroupId : "reverse:" + AllGroupId;
      Require(timings.Count == 1 && timings[key]!.AsObject().Count == 4 &&
        timings[key]!["mode"]!.GetValue<int>() == (int)fallback, "An A40 editor would reject the draft.");
      if (mode != fallback)
      {
        var duplicate = JsonNode.Parse(draft)!;
        duplicate["playlistTimings"]![AllGroupId] = JsonNode.Parse(timings[key]!.ToJsonString());
        try
        {
          EditorMemory.Load(Encoding.UTF8.GetBytes(duplicate.ToJsonString()));
          throw new InvalidOperationException("Accepted two directions for a single draft.");
        }
        catch (InvalidDataException) { }
      }
      var memory = EditorMemory.Load(draft);
      var remembered = memory.PlaylistTimings[AllGroupId];
      var roundTrip = EditorMemory.Load(EditorMemory.Encode(memory.Capture()));
      Require(remembered.Mode == mode && remembered.IntervalSeconds == expected &&
        remembered is { LoopIntervalSeconds: null, ShuffleIntervalSeconds: null } &&
        remembered.HasSameOptions(roundTrip.PlaylistTimings[AllGroupId]), "Old editor timings changed after restart.");
    }
    editor.PlaylistTimings[AllGroupId] = new(PlaylistMode.Sequential, 120, 70, 29);
    try
    {
      EditorMemory.Load(EditorMemory.Encode(editor));
      throw new InvalidOperationException("An invalid inactive draft interval was silently discarded.");
    }
    catch (InvalidDataException) { }
    report.Add("PASS all six modes, A40 storage compatibility, draft conflict detection, handoff identity, transfers and per-item intervals");
  }

  private static void RejectInvalid(WallpaperMigration.Package valid, List<string> report)
  {
    var bytes = WallpaperMigration.Encode(valid);
    void Refuse(byte[] input)
    {
      try { _ = WallpaperMigration.Parse(input); }
      catch (InvalidDataException) { return; }
      throw new InvalidOperationException("Accepted a malformed transfer file.");
    }
    void Mutate(Action<JsonObject> mutation)
    {
      var file = JsonNode.Parse(bytes)!.AsObject(); mutation(file);
      Refuse(Encoding.UTF8.GetBytes(file.ToJsonString()));
    }
    Refuse(bytes[..^1]); Refuse(new byte[8 * 1024 * 1024 + 1]);
    Refuse(Encoding.UTF8.GetBytes(new string('[', 25) + new string(']', 25)));
    Refuse(Encoding.UTF8.GetBytes("{\"version\":1," + Encoding.UTF8.GetString(bytes)[1..]));
    Mutate(o => o["version"] = 999);
    Mutate(o => o["run"] = "do-nothing");
    Mutate(o => o["groups"]![0]!["name"] = @"Z:\private\folder");
    Mutate(o => o["groups"]![0]!["members"] = new JsonArray(10_001));
    Mutate(o => o["groups"]![0]!["members"] = new JsonArray(0, 0));
    Mutate(o => o["groups"]![0]!["playback"]!["interval"] = 2);
    Mutate(o => o["groups"]![0]!["playback"]!.AsObject().Remove("interval"));
    Mutate(o => o["groups"]![0]!["playback"]!["loopInterval"] = 29);
    Mutate(o => o["groups"]![0]!["playback"]!["shuffleInterval"] = 604801);
    Mutate(o => o["items"]![0]!["identity"]!["sha256"] = @"\\untrusted\media");
    Mutate(o => o["items"]![0]!["parameters"]!["revealPercent"] = 120);
    Mutate(o => o["items"]![0]!["parameters"]!["cropTopPercent"] = 45.5);
    Mutate(o => o["items"]![0]!["parameters"]!["cropLeftPercent"] = -1);
    Mutate(o => o["items"]![0]!["parameters"]!["cropBottomPercent"] = "5");
    Mutate(o => o["items"]![0]!["parameters"]!.AsObject().Remove("fit"));
    Mutate(o => o["statusbar"]!["enabled"] = true);
    Mutate(o => o["statusbar"]!["session"]!["textColor"] = "#isBad!");
    Mutate(o => o["statusbar"]!["context"]!["icon"] = "unknown");
    report.Add("PASS rejected oversized, deep, truncated, duplicated, unknown, out-of-range, path-bearing and malformed nested fields");
  }

  private static void CheckRollback(string directory, List<string> report)
  {
    foreach (var hadFile in new[] { true, false })
    foreach (var cropped in new[] { false, true })
    {
      var root = Path.Combine(directory, (hadFile ? "rollback" : "rollback-empty") + (cropped ? "-crop" : ""));
      Directory.CreateDirectory(root);
      var store = new SettingsStore(Path.Combine(root, "settings.json")); store.Save(new() { LibraryPath = root });
      var target = store.Load(); var profile = new WallpaperPresentationProfiles(Path.Combine(root, "profiles.json"));
      var current = profile.Load();
      if (hadFile)
      {
        current.Add(Path.Combine(root, "old.png"), WallpaperPresentation.Default with { CropTopPercent = cropped ? 3.5 : 0 });
        profile.Save(current);
      }
      var before = hadFile ? File.ReadAllBytes(profile.FilePath) : null;
      var beforeCrops = File.Exists(profile.CropPath) ? File.ReadAllBytes(profile.CropPath) : null;
      current.Add(Path.Combine(root, "new.png"), new WallpaperPresentation(12, WallpaperFitMode.Center) { CropBottomPercent = cropped ? 8 : 0 });
      var plan = new WallpaperMigration.Plan(target, current, new(Array.Empty<string>(), 0, 0),
        0, 0, 0, 1, 0, false, false, false, false, 0, "");
      var external = new SettingsStore(store.SettingsPath);
      var latest = external.Load(); latest.UndoHistoryLimit = 37; external.Save(latest);
      var failed = false;
      try { WallpaperMigration.Commit(store, profile, plan, default); }
      catch (IOException error) when (error is not WallpaperMigration.MigrationRollbackException) { failed = true; }
      Require(failed && external.Load().UndoHistoryLimit == 37 &&
        (before is null ? !File.Exists(profile.FilePath) : before.SequenceEqual(File.ReadAllBytes(profile.FilePath))) &&
        (beforeCrops is null ? !File.Exists(profile.CropPath) : beforeCrops.SequenceEqual(File.ReadAllBytes(profile.CropPath))),
        "An intervening save failed to restore the exact prior state.");
      profile.Save(profile.Load());
    }
    report.Add("PASS forced second-store conflict preserved external changes and restored parameter bytes or original absence");
  }

  private static void CheckPanel(ManagerMigrationPreview preview, List<string> report)
  {
    foreach (var light in new[] { false, true })
    {
      var panel = new WallpaperMigrationPanel();
      panel.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary
        { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
      new ManagerTheme(light).Register(panel.Resources);
      panel.ShowPreview(preview);
      panel.Measure(new Wpf.Size(410, double.PositiveInfinity));
      panel.Arrange(new Wpf.Rect(0, 0, 410, panel.DesiredSize.Height)); panel.UpdateLayout();
      Require(panel.ReplaceStyle.Visibility == Wpf.Visibility.Visible && !panel.ConfirmButton.IsEnabled &&
        panel.Missing.Text == "1" && panel.Ambiguous.Text == "1" && panel.Matched.Text == "2" &&
        panel.ConfirmButton.ActualWidth > 40 && panel.PreviewCard.ActualHeight > 120,
        "The compact transfer panel did not expose matching counts and explicit approval.");
      panel.ReplaceStyle.IsChecked = true;
      Require(panel.ConfirmButton.IsEnabled, "Explicit replacement did not enable confirmation.");
    }
    report.Add("PASS light and dark offscreen controls at 410 px, explicit approval and match counts");
  }

  private static async Task RejectAsync(Func<Task> action)
  {
    try { await action(); }
    catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException) { return; }
    throw new InvalidOperationException("A protected migration operation unexpectedly succeeded.");
  }
  private static void Require(bool value, string message)
  { if (!value) throw new InvalidOperationException(message); }
}
