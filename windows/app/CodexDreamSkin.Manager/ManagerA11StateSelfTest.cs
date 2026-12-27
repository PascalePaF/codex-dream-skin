using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Isolated images, stores and a held fake host. No native wallpaper window,
// Wallpaper Engine renderer or official client is contacted by this fixture.
internal static class ManagerA11StateSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a11-state-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root); var previous = SynchronizationContext.Current; var report = new List<string>();
    try
    {
      SynchronizationContext.SetSynchronizationContext(null);
      Storage(root); report.Add("PASS bounded full-profile storage / atomic round trip / conflict, corruption, invalid values and reparse rejection");
      CropStorage(root); report.Add("PASS A35 parameter bytes, crop round trip, rollback, interrupted commits and stale or malformed companions");
      HistoryBounds(); report.Add("PASS history default 20 / maximum 100 / one complete gesture per step / resize and branch semantics");
      Independence(runtime, Path.Combine(root, "independent")).GetAwaiter().GetResult();
      report.Add("PASS A/B defaults and independent drafts / per-wallpaper undo-redo / reset and selection commit / unchanged cards / restart keeps applied snapshots");
      Capacity(runtime, Path.Combine(root, "capacity")).GetAwaiter().GetResult();
      report.Add("PASS configurable history limits / all histories resized independently / settings save failure retains capacities / reload");
      ApplyIsolation(runtime, Path.Combine(root, "apply")).GetAwaiter().GetResult();
      report.Add("PASS held apply captures item and all options / switch-undo-edit cannot contaminate commit / failure retains both histories / restore preserves profiles");
      PersistenceFailure(runtime, Path.Combine(root, "failure")).GetAwaiter().GetResult();
      report.Add("PASS locked profile save retains disk and in-memory draft / explicit retry / malformed store retained without silent migration");
      DestructiveActionSaveWarning(runtime, Path.Combine(root, "save-warning")).GetAwaiter().GetResult();
      report.Add("PASS restore and library removal still complete with a locked profile / final success retains unsaved-parameter warning / source bytes and dirty history survive / unlock retry saves");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a11-state-self-test.log"), report);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(root).StartsWith("codex-a11-state-", StringComparison.Ordinal), "Unexpected fixture cleanup root.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }
  private static WallpaperPresentation Example() => new(43, WallpaperFitMode.Tile)
  {
    ZoomPercent = 147, OffsetXPercent = -28, OffsetYPercent = 31, Exposure = 1.25, Temperature = -27,
    Tint = 34, Highlights = -48, Shadows = 56, Whites = -19, Blacks = 22, Vibrance = 63,
    Brightness = -13, Contrast = 18, Saturation = -29, Hue = 73, Gamma = 1.6, PlaybackSpeed = 1.4,
    IsMuted = false, PauseOnBattery = true, PauseWhenFullscreen = true,
  };
  private static void SetOptions(ManagerViewModel model, WallpaperPresentation value)
  {
    model.RevealPercent = value.RevealPercent; model.FitMode = value.Fit; model.ZoomPercent = value.ZoomPercent;
    model.OffsetXPercent = value.OffsetXPercent; model.OffsetYPercent = value.OffsetYPercent;
    model.Exposure = value.Exposure; model.Temperature = value.Temperature; model.Tint = value.Tint;
    model.Highlights = value.Highlights; model.Shadows = value.Shadows; model.Whites = value.Whites;
    model.Blacks = value.Blacks; model.Vibrance = value.Vibrance; model.Brightness = value.Brightness;
    model.Contrast = value.Contrast; model.Saturation = value.Saturation; model.Hue = value.Hue;
    model.Gamma = value.Gamma; model.PlaybackSpeed = value.PlaybackSpeed; model.IsMuted = value.IsMuted;
    model.PauseOnBattery = value.PauseOnBattery; model.PauseWhenFullscreen = value.PauseWhenFullscreen;
  }
  private static void Storage(string root)
  {
    var path = Path.Combine(root, "profiles.json"); var key = Path.Combine(root, "a.png"); var secondKey = Path.Combine(root, "b.png");
    var first = new WallpaperPresentationProfiles(path);
    Require(first.Load().Count == 0 && !File.Exists(path), "Reading an absent store wrote a file.");
    var values = new Dictionary<string, WallpaperPresentation>(StringComparer.OrdinalIgnoreCase)
    { [key] = Example(), [secondKey] = WallpaperPresentation.Default with { Exposure = -3.5, Fit = WallpaperFitMode.Center } };
    first.Save(values); var bytes = File.ReadAllBytes(path);
    var second = new WallpaperPresentationProfiles(path); var read = second.Load();
    Require(read.Count == 2 && read[key] == values[key] && read[secondKey] == values[secondKey], "Full profiles did not round trip.");
    values[key] = Example() with { Tint = 56 }; first.Save(values); var current = File.ReadAllBytes(path);
    Reject(() => second.Save(read)); Require(File.ReadAllBytes(path).SequenceEqual(current), "A stale writer overwrote another commit.");
    Reject(() => new WallpaperPresentationProfiles(path).Save(values));
    values[key] = Example() with { Exposure = double.NaN }; Reject(() => first.Save(values));
    Require(File.ReadAllBytes(path).SequenceEqual(current), "Invalid values replaced the last valid profile file.");
    values[key] = Example();
    Reject(() => first.Save(new Dictionary<string, WallpaperPresentation> { ["relative.png"] = Example() }));
    var tooMany = Enumerable.Range(0, WallpaperPresentationProfiles.MaximumProfiles + 1)
      .ToDictionary(index => Path.Combine(root, "many-" + index + ".png"), _ => WallpaperPresentation.Default);
    Reject(() => first.Save(tooMany));
    var valid = Encoding.UTF8.GetString(bytes);
    var damaged = new[]
    {
      "{", "", valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":99", StringComparison.Ordinal),
      valid[..^1] + ",\"profiles\":[]}",
      valid.Replace("\"exposure\":1.25", "\"exposure\":6", StringComparison.Ordinal),
      valid.Replace("\"temperature\":-27", "\"temperature\":\"warm\"", StringComparison.Ordinal),
      valid[..^1] + ",\"futureField\":true}",
      new string(' ', WallpaperPresentationProfiles.MaximumBytes + 1),
    };
    for (var index = 0; index < damaged.Length; index++)
    {
      var corruptPath = Path.Combine(root, "corrupt-" + index + ".json"); File.WriteAllText(corruptPath, damaged[index]);
      var original = File.ReadAllBytes(corruptPath); var corrupt = new WallpaperPresentationProfiles(corruptPath);
      Reject(() => corrupt.Load()); Reject(() => corrupt.Save(values));
      Require(File.ReadAllBytes(corruptPath).SequenceEqual(original), "A malformed profile file was silently replaced.");
    }
    var duplicate = Path.Combine(root, "duplicate.json");
    using (var json = JsonDocument.Parse(bytes))
    {
      var entry = json.RootElement.GetProperty("profiles")[0].GetRawText();
      File.WriteAllText(duplicate, "{\"schemaVersion\":1,\"profiles\":[" + entry + "," + entry + "]}");
    }
    Reject(() => new WallpaperPresentationProfiles(duplicate).Load());
    var target = Path.Combine(root, "link-target"); var link = Path.Combine(root, "link"); Directory.CreateDirectory(target);
    Directory.CreateSymbolicLink(link, target);
    try { Reject(() => new WallpaperPresentationProfiles(Path.Combine(link, "profiles.json")).Load()); }
    finally { Directory.Delete(link); }
    Require(!Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any(), "A failed save left staging files behind.");
  }
  private static void CropStorage(string root)
  {
    const string legacy = """{"schemaVersion":1,"revealPercent":25,"fit":"Fill","displayMode":"Original","zoomPercent":100,"offsetXPercent":0,"offsetYPercent":0,"exposure":0,"temperature":0,"tint":0,"highlights":0,"shadows":0,"whites":0,"blacks":0,"vibrance":0,"brightness":0,"contrast":0,"saturation":0,"hue":0,"gamma":1,"mediaMode":"Auto","playbackSpeed":1,"isMuted":true,"pauseWhenFullscreen":false,"pauseOnBattery":false}""";
    var plain = WallpaperPresentation.Default;
    var crop = plain with { CropLeftPercent = 7.5, CropRightPercent = 45, CropTopPercent = .5, CropBottomPercent = 12 };
    Require(!plain.HasManualCrop && crop.HasManualCrop && crop.WithoutManualCrop() == plain &&
      ManagerPlaybackHandoff.Parameters(plain) == ManagerPlaybackHandoff.Digest(legacy) &&
      ManagerPlaybackHandoff.Parameters(crop) != ManagerPlaybackHandoff.Parameters(plain), "A35 update handoff digest changed or lost manual crop.");
    using (var json = JsonDocument.Parse(WallpaperPresentationStorage.Serialize(crop)))
      Require(WallpaperPresentationStorage.Read(json.RootElement) == crop, "Cropped preferences did not round trip.");
    using (var json = JsonDocument.Parse("""{"schemaVersion":1,"fit":"SmartFill","cropLeftPercent":46,"cropTopPercent":2.5,"cropBottomPercent":"1"}"""))
      Require(WallpaperPresentationStorage.Read(json.RootElement) == plain with { Fit = WallpaperFitMode.SmartFill, CropTopPercent = 2.5 },
        "Optional preference fallback changed valid fields.");
    foreach (var invalid in new[] { crop with { CropLeftPercent = -.5 }, crop with { CropRightPercent = 45.1 },
      crop with { CropTopPercent = double.NaN }, crop with { CropBottomPercent = double.PositiveInfinity } })
      Reject(() => WallpaperPresentationStorage.Serialize(invalid));

    var key = Path.Combine(root, "crop.png");
    var file = Path.Combine(root, "cropped.json");
    var store = new WallpaperPresentationProfiles(file);
    var profiles = store.Load();
    profiles[key] = plain; store.Save(profiles);
    var v1 = File.ReadAllBytes(file);
    Require(!File.Exists(store.CropPath), "Zero crop created an unnecessary companion.");
    var stale = new WallpaperPresentationProfiles(file); var untouched = stale.Load();
    profiles[key] = crop; store.Save(profiles);
    Require(v1.SequenceEqual(File.ReadAllBytes(file)) && new WallpaperPresentationProfiles(file).Load()[key] == crop,
      "A crop-only update changed the A35 profile bytes or lost its values.");
    Reject(() => stale.Save(untouched));
    var next = crop with { Brightness = 32, CropTopPercent = 5.5 };
    profiles[key] = next; store.Save(profiles);
    var current = File.ReadAllBytes(file);
    var archive = File.ReadAllText(store.CropPath);
    using (var json = JsonDocument.Parse(archive))
      Require(json.RootElement.GetProperty("Pages").GetArrayLength() == 2 && !archive.Contains("crop.png"),
        "A staged update omitted the previous snapshot or exposed a path.");
    // Simulate termination between the companion and primary atomic moves.
    File.WriteAllBytes(file, v1);
    Require(new WallpaperPresentationProfiles(file).Load()[key] == crop, "New crop data was paired with an older snapshot.");
    File.WriteAllBytes(file, current);
    Require(new WallpaperPresentationProfiles(file).Load()[key] == next, "Newly committed crop was lost.");
    File.AppendAllText(file, " ");
    Require(new WallpaperPresentationProfiles(file).Load()[key] == next.WithoutManualCrop(), "Unrelated file bytes acquired stale crop data.");
    File.WriteAllBytes(file, current);
    foreach (var damaged in new[] { archive.Replace("\"Left\":7.5", "\"Left\":46"), archive.Replace("\"Slot\":0", "\"Slot\":2"),
      archive.Replace("\"SchemaVersion\":1", "\"SchemaVersion\":1,\"SchemaVersion\":1"), "{" })
    {
      File.WriteAllText(store.CropPath, damaged);
      var invalid = new WallpaperPresentationProfiles(file);
      Reject(() => invalid.Load()); Reject(() => invalid.Save(profiles)); Reject(() => store.Save(profiles));
      Require(current.SequenceEqual(File.ReadAllBytes(file)) && File.ReadAllText(store.CropPath) == damaged,
        "An unreadable or externally changed companion was overwritten.");
    }
    File.WriteAllText(store.CropPath, archive);
    profiles[key] = next.WithoutManualCrop(); store.Save(profiles);
    Require(new WallpaperPresentationProfiles(file).Load()[key] == profiles[key], "Reset crop reappeared after restart.");
  }
  private static void HistoryBounds()
  {
    var history = new WallpaperEditHistory(WallpaperPresentation.Default);
    Require(history.Capacity == 20 && !history.CanUndo && !history.CanRedo, "History did not start empty with 20 steps.");
    history.BeginEdit(); history.BeginEdit();
    for (var value = -100; value <= 100; value++) history.Set(history.Current with { Brightness = value });
    history.EndEdit(); Require(history.IsEditing, "Nested editing scope ended prematurely."); history.EndEdit();
    Require(history.Undo() && history.Current == WallpaperPresentation.Default && !history.CanUndo && history.Redo() && history.Current.Brightness == 100,
      "A large nested drag became more than one history step.");
    history.SetCapacity(100);
    for (var index = 1; index <= 105; index++) history.Set(history.Current with { Exposure = index / 100d });
    for (var index = 0; index < 100; index++) Require(history.Undo(), "The 100-step capacity lost a recent step.");
    Require(!history.CanUndo && history.Current.Exposure == .05, "History was unbounded or retained discarded older steps.");
    history.SetCapacity(1); Require(history.CanRedo && history.Redo() && !history.CanRedo && history.Current.Exposure == .06,
      "Shrinking redo retained distant states instead of the nearest next state.");
    history.SetCapacity(100); Require(history.Undo() && !history.CanUndo, "Increasing capacity recreated discarded history.");
    history.Set(history.Current with { Tint = 8 }); Require(!history.CanRedo, "A new branch retained stale redo steps.");
    Reject(() => history.SetCapacity(0)); Reject(() => history.SetCapacity(101));
  }
  private static async Task Independence(RuntimeProvisioner runtime, string root)
  {
    WallpaperPresentation savedA, savedB;
    using (var f = new Fixture(runtime, root))
    {
      await f.Initialize(); var model = f.Model;
      var cards = model.Wallpapers.ToArray(); var thumbnails = cards.Select(card => card.Thumbnail).ToArray();
      Require(model.UndoHistoryLimit == 20 && model.DraftPresentation == WallpaperPresentation.Default, "A10 global preferences leaked into an unowned draft.");
      model.SelectedWallpaper = f.A;
      Require(model.DraftPresentation == WallpaperPresentation.Default && !model.CanUndo, "An unconfigured wallpaper inherited global options.");
      model.BeginSettingsEdit(); SetOptions(model, Example()); await Task.Delay(650);
      Require(!File.Exists(f.ProfilesPath) && f.Host.Requests == 0, "A drag wrote every intermediate value or applied live.");
      model.EndSettingsEdit(); Require(model.DraftPresentation == Example() && !File.Exists(f.ProfilesPath), "Finishing a drag lost its values or saved an unapplied draft.");
      model.UndoSettings(); Require(model.DraftPresentation == WallpaperPresentation.Default && !model.CanUndo && model.CanRedo, "A full adjustment was not one undo step.");
      model.RedoSettings(); model.SelectedWallpaper = f.B;
      Require(model.DraftPresentation == WallpaperPresentation.Default && !model.CanUndo && !model.CanRedo, "Wallpaper B inherited A's history.");
      savedB = WallpaperPresentation.Default with { Exposure = -1.5, RevealPercent = 11, Fit = WallpaperFitMode.Center, Temperature = 40 };
      model.BeginSettingsEdit(); SetOptions(model, savedB); model.EndSettingsEdit();
      model.SelectedWallpaper = f.A; Require(model.DraftPresentation == Example(), "Returning to A lost its complete draft.");
      model.UndoSettings(); model.SelectedWallpaper = f.B;
      Require(model.DraftPresentation == savedB && model.CanUndo, "Undo on A changed B.");
      model.SelectedWallpaper = f.A; model.RedoSettings(); model.ResetAdvancedSettings();
      var reset = WallpaperPresentation.Default with { RevealPercent = Example().RevealPercent, Fit = Example().Fit };
      Require(model.DraftPresentation == reset, "Reset changed ordinary settings or missed advanced values.");
      model.UndoSettings(); Require(model.DraftPresentation == Example(), "Reset did not undo as one complete operation.");
      model.RedoSettings(); model.UndoSettings(); model.Exposure = 3.25;
      Require(!model.CanRedo, "A new edit failed to discard A's redo branch.");
      var beforeGesture = model.DraftPresentation; var changes = 0; var commitPending = true;
      model.WallpaperSelectionChanging += (_, _) =>
      {
        changes++;
        if (commitPending) { Require(model.SelectedWallpaper?.Item.Path == f.A.Item.Path, "Selection changed before pending input was committed."); model.Tint = 71; model.EndSettingsEdit(); commitPending = false; }
      };
      var same = new WallpaperCard(f.A.Item with { Name = "A renamed" }) { Thumbnail = f.A.Thumbnail };
      model.SelectedWallpaper = same; Require(changes == 0 && model.DraftPresentation == beforeGesture, "Same-identity rebinding reset a draft or fired selection-changing.");
      model.BeginSettingsEdit(); model.ZoomPercent = 210; model.SelectedWallpaper = f.B;
      Require(changes == 1 && model.DraftPresentation == savedB, "Pending A inputs were assigned to B.");
      model.SelectedWallpaper = f.A;
      Require(model.ZoomPercent == 210 && model.Tint == 71, "Switching did not preserve the old editor's complete gesture.");
      model.UndoSettings(); Require(model.DraftPresentation == beforeGesture, "A drag plus pending commit was split into multiple undo steps.");
      model.RedoSettings(); savedA = model.DraftPresentation;
      Require(cards.SequenceEqual(model.Wallpapers) && thumbnails.SequenceEqual(cards.Select(card => card.Thumbnail)) && f.Host.Requests == 0 && f.Calls.Count == 0,
        "Editing or history operations rebuilt cards, thumbnails or contacted the client.");
      model.Exposure = 3.5; model.CropLeftPercent = 6.5; model.CropBottomPercent = 4; savedA = model.DraftPresentation;
      await model.ApplyAsync();
      model.SelectedWallpaper = f.B; await model.ApplyAsync();
      Require(f.ReadProfiles()[f.A.Item.Path] == savedA && f.ReadProfiles()[f.B.Item.Path] == savedB, "Apply did not persist the two independent snapshots.");
      model.SelectedWallpaper = f.C; model.BeginSettingsEdit(); model.Blacks = -42;
      // C's draft reopens without creating an applied profile or a new undo step.
    }
    using var reopened = new Fixture(runtime, root); await reopened.Initialize();
    reopened.Model.SelectedWallpaper = reopened.A;
    Require(reopened.Model.DraftPresentation == savedA && !reopened.Model.CanUndo && !reopened.Model.CanRedo, "A's draft failed to restart independently or session history was serialized.");
    reopened.Model.SelectedWallpaper = reopened.B; Require(reopened.Model.DraftPresentation == savedB, "B's profile was overwritten at exit.");
    reopened.Model.SelectedWallpaper = reopened.C;
    Require(reopened.Model.DraftPresentation == (WallpaperPresentation.Default with { Blacks = -42 }) && !reopened.Model.CanUndo &&
      !reopened.ReadProfiles().ContainsKey(reopened.C.Item.Path), "Closing lost C's preview or committed it as an applied profile.");
  }
  private static async Task Capacity(RuntimeProvisioner runtime, string root)
  {
    using (var f = new Fixture(runtime, root))
    {
      await f.Initialize(); var model = f.Model; model.SelectedWallpaper = f.C;
      for (var index = 1; index <= 25; index++) model.Brightness = index;
      for (var index = 0; index < 20; index++) model.UndoSettings();
      Require(model.Brightness == 5 && !model.CanUndo, "The VM's default history exceeded 20 complete edits.");
      model.SelectedWallpaper = f.A; model.Brightness = 1; model.Brightness = 2; model.Brightness = 3;
      model.SelectedWallpaper = f.B; model.Brightness = 10; model.Brightness = 20; model.Brightness = 30;
      model.UndoHistoryLimit = 1; Require(new SettingsStore(f.SettingsPath).Load().UndoHistoryLimit == 1, "History limit was not persisted.");
      model.SelectedWallpaper = f.A; model.UndoSettings(); Require(model.Brightness == 2 && !model.CanUndo, "Shrinking did not preserve A's nearest undo step.");
      model.SelectedWallpaper = f.B; model.UndoSettings(); Require(model.Brightness == 20 && !model.CanUndo, "Shrinking did not independently trim B's history.");
      model.RedoSettings(); model.SelectedWallpaper = f.A; model.RedoSettings(); Require(model.Brightness == 3, "History resize mixed A and B redo branches.");
      model.UndoHistoryLimit = 0; Require(model.UndoHistoryLimit == 1 && model.IsErrorMessage, "Zero history capacity was accepted.");
      model.UndoHistoryLimit = 101; Require(model.UndoHistoryLimit == 1 && model.IsErrorMessage, "Capacity above 100 was accepted.");
      using (var locked = File.Open(f.SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) model.UndoHistoryLimit = 40;
      Require(model.UndoHistoryLimit == 1 && model.IsErrorMessage, "A failed settings write changed the active history limit.");
      model.UndoSettings(); Require(!model.CanUndo, "A failed history-limit save altered an existing history capacity.");
      model.UndoHistoryLimit = 100; Require(model.UndoHistoryLimit == 100 && !model.CanUndo, "Growing the limit recreated discarded old steps.");
      model.UndoHistoryLimit = 7;
    }
    using var reopened = new Fixture(runtime, root); await reopened.Initialize();
    Require(reopened.Model.UndoHistoryLimit == 7, "History capacity did not survive restart.");
  }
  private static async Task ApplyIsolation(RuntimeProvisioner runtime, string root)
  {
    using var f = new Fixture(runtime, root); await f.Initialize(); var model = f.Model;
    model.SelectedWallpaper = f.A; model.BeginSettingsEdit(); SetOptions(model, Example()); model.EndSettingsEdit();
    model.SelectedWallpaper = f.B; model.BeginSettingsEdit(); model.Exposure = -2; model.RevealPercent = 16; model.EndSettingsEdit();
    model.SelectedWallpaper = f.A; f.Host.Hold(); var applying = model.ApplyAsync(); await f.Host.Entered.WaitAsync(TimeSpan.FromSeconds(12));
    Require(f.Host.Requested == Example() && f.Host.RequestedPath == f.A.Item.Path, "Apply did not capture A and its full profile.");
    model.UndoSettings(); model.Exposure = 2.4; model.SelectedWallpaper = f.B; model.UndoSettings(); model.Exposure = -4;
    var draftB = model.DraftPresentation; f.Host.Release(); await applying;
    Require(f.Host.Presentation == Example() && f.Host.MediaPath == f.A.Item.Path && model.DraftPresentation == draftB && !model.CanRedo,
      "A late successful apply overwrote the selected B draft/history or used later A edits.");
    Require(f.ReadProfiles().Count == 1 && f.ReadProfiles()[f.A.Item.Path] == Example(), "A late Apply saved to the wrong wallpaper or used an edit made during loading.");
    model.UndoSettings(); Require(model.DraftPresentation == WallpaperPresentation.Default, "Apply completion inserted a hidden B undo step."); model.RedoSettings();
    f.Host.Hold(); f.Host.Fail = true; applying = model.ApplyAsync(); await f.Host.Entered.WaitAsync(TimeSpan.FromSeconds(12));
    model.SelectedWallpaper = f.A; model.Temperature = 55; var draftA = model.DraftPresentation;
    f.Host.Release(); await applying; f.Host.Fail = false;
    Require(model.ApplyState == WallpaperApplyState.Failed && model.DraftPresentation == draftA &&
      f.Host.Presentation == Example() && model.Message.Contains("当前设置已保留"), "Failed B apply damaged active A or the newer A draft.");
    Require(!f.ReadProfiles().ContainsKey(f.B.Item.Path), "A failed Apply committed an unaccepted profile.");
    model.UndoSettings(); Require(model.Exposure == 2.4 && model.Temperature == 0, "Failed apply modified A's history."); model.RedoSettings();
    model.EndSettingsEdit(); var beforeRestore = f.ReadProfiles();
    f.Host.Hold(); applying = model.ApplyAsync(); await f.Host.Entered.WaitAsync(TimeSpan.FromSeconds(12));
    await model.RestoreAsync(); await applying;
    Require(model.ApplyState == WallpaperApplyState.Cancelled && model.SelectedWallpaper is null &&
      model.DraftPresentation == WallpaperPresentation.Default && !f.Host.IsActive, "Restore did not cancel the in-flight native operation.");
    var afterRestore = f.ReadProfiles();
    Require(beforeRestore.Count == afterRestore.Count && beforeRestore.All(pair => afterRestore.GetValueOrDefault(pair.Key) == pair.Value),
      "Restoring the original client appearance erased wallpaper profiles.");
    model.SelectedWallpaper = f.A; Require(model.DraftPresentation == draftA && model.CanUndo, "Restore erased A's saved draft or session history.");
    model.SelectedWallpaper = f.B; Require(model.DraftPresentation == draftB && model.CanUndo, "Restore erased another wallpaper's draft or history.");
    Require(f.Calls.All(action => action is "NativeClientInfo" or "SetWallpaper" or "Pause"), "A11 requested a restart or injection.");
  }
  private static async Task PersistenceFailure(RuntimeProvisioner runtime, string root)
  {
    using (var f = new Fixture(runtime, root))
    {
      await f.Initialize(); var model = f.Model; model.SelectedWallpaper = f.A; model.Exposure = 1; await model.ApplyAsync();
      var bytes = File.ReadAllBytes(f.ProfilesPath);
      using (var locked = File.Open(f.ProfilesPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      {
        model.Exposure = 2; await model.ApplyAsync();
        Require(model.IsErrorMessage && model.Exposure == 2 && model.ApplyState == WallpaperApplyState.Succeeded &&
          f.Host.Presentation.Exposure == 2 && f.Host.Requests == 2, "Failed persistence lost the applied snapshot or misreported a native failure.");
      }
      Require(File.ReadAllBytes(f.ProfilesPath).SequenceEqual(bytes), "A locked write modified the previous profile file.");
      model.EndSettingsEdit(); Require(f.ReadProfiles()[f.A.Item.Path].Exposure == 2, "A later explicit flush could not save the retained draft.");
    }
    File.WriteAllText(Path.Combine(root, "native", "wallpaper-presentations.json"), "{broken");
    using var damaged = new Fixture(runtime, root); await damaged.Initialize();
    Require(damaged.Model.IsErrorMessage && File.ReadAllText(damaged.ProfilesPath) == "{broken", "Loading a corrupt profile store silently repaired/overwrote it.");
  }
  private static async Task DestructiveActionSaveWarning(RuntimeProvisioner runtime, string root)
  {
    foreach (var removeReference in new[] { false, true })
    {
      using var f = new Fixture(runtime, Path.Combine(root, removeReference ? "remove" : "restore"));
      await f.Initialize(); var model = f.Model; var card = f.A;
      var mediaBytes = File.ReadAllBytes(card.Item.Path);
      model.SelectedWallpaper = card; model.Exposure = 1; model.EndSettingsEdit(); await model.ApplyAsync();
      Require(f.Host.IsActive && f.Host.Requests == 1, "The warning fixture did not begin with an active wallpaper.");
      var savedBytes = File.ReadAllBytes(f.ProfilesPath);
      using (var locked = File.Open(f.ProfilesPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      {
        model.Exposure = 2; await model.ApplyAsync();
        if (removeReference) await model.RemoveLibraryItemAsync(card); else await model.RestoreAsync();
        Require(model.SelectedWallpaper is null && model.IsErrorMessage &&
          model.Message.Contains(removeReference ? "已从壁纸库移除" : "已恢复原样") && model.Message.Contains("参数未保存") &&
          model.Message.Contains("当前会话仍保留"),
          "A restore/removal success message concealed the outgoing profile-save failure.");
        Require(removeReference ? model.Wallpapers.All(item => item.Item.Path != card.Item.Path) && f.Host.IsActive : !f.Host.IsActive,
          "A failed profile save prevented the requested reference removal or native restore.");
      }
      Require(File.ReadAllBytes(f.ProfilesPath).SequenceEqual(savedBytes) && File.ReadAllBytes(card.Item.Path).SequenceEqual(mediaBytes),
        "Restore/removal overwrote a locked profile or changed original wallpaper bytes.");
      model.EndSettingsEdit();
      Require(f.ReadProfiles()[card.Item.Path].Exposure == 2, "Clearing the selection lost the dirty profile before its unlocked retry.");
      if (removeReference) { await model.AddLocalFilesAsync(new[] { card.Item.Path }); await model.ThumbnailsReady; }
      model.SelectedWallpaper = model.Wallpapers.Single(item => item.Item.Path == card.Item.Path);
      Require(model.Exposure == 2 && model.CanUndo && f.Host.Requests == 2, "Restore/removal lost the remembered draft/history or automatically reapplied it.");
      model.UndoSettings(); Require(model.Exposure == 1, "The unsaved edit did not remain one undo step after restore/removal.");
    }
  }
  internal sealed class Fixture : IDisposable
  {
    internal string SettingsPath { get; }
    internal string ProfilesPath { get; }
    internal ManagerViewModel Model { get; }
    internal HeldHost Host { get; } = new();
    internal List<string> Calls { get; } = new();
    internal WallpaperCard A => Model.Wallpapers.Single(card => card.Item.Name == "A");
    internal WallpaperCard B => Model.Wallpapers.Single(card => card.Item.Name == "B");
    internal WallpaperCard C => Model.Wallpapers.Single(card => card.Item.Name == "C");
    internal Fixture(RuntimeProvisioner runtime, string root)
    {
      var media = Path.Combine(root, "media"); Directory.CreateDirectory(media);
      foreach (var name in new[] { "A", "B", "C" })
      {
        var path = Path.Combine(media, name + ".png");
        if (File.Exists(path)) continue;
        using var image = new Bitmap(24, 16); using var canvas = Graphics.FromImage(image); canvas.Clear(Color.SteelBlue);
        image.Save(path, System.Drawing.Imaging.ImageFormat.Png);
      }
      SettingsPath = Path.Combine(root, "settings.json"); var store = new SettingsStore(SettingsPath);
      if (!File.Exists(SettingsPath)) store.Save(new AppSettings { LibraryPath = media });
      var native = Path.Combine(root, "native"); Directory.CreateDirectory(native);
      var legacy = Path.Combine(native, "preferences.json");
      if (!File.Exists(legacy)) File.WriteAllText(legacy, WallpaperPresentationStorage.Serialize(Example()));
      ProfilesPath = Path.Combine(native, "wallpaper-presentations.json");
      Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
      {
        token.ThrowIfCancellationRequested(); var action = args[args.ToList().IndexOf("-Action") + 1]; Calls.Add(action);
        object data = action switch
        {
          "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "official", "ChatGPT.exe") } },
          "SetWallpaper" => new { themeId = "a11-fixture", name = "A11 fixture", mediaType = "image", mediaPath = args[args.ToList().IndexOf("-Path") + 1] },
          "Pause" => new { paused = true },
          _ => throw new InvalidOperationException("Unexpected A11 command: " + action),
        };
        return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(data), ""));
      }
      var service = new DreamSkinService(runtime, Execute, Host, native, clientRunningProbe: () => true);
      Model = new ManagerViewModel(service, store, enableStartupIntegration: false);
    }
    internal async Task Initialize() { await Model.InitializeAsync(); await Model.ThumbnailsReady; }
    internal Dictionary<string, WallpaperPresentation> ReadProfiles() => new WallpaperPresentationProfiles(ProfilesPath).Load();
    public void Dispose() => Model.Dispose();
  }
  internal sealed class HeldHost : IWallpaperHost
  {
    private TaskCompletionSource? _gate;
    private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Entered => _entered.Task;
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    public WallpaperPresentation Presentation { get; private set; } = WallpaperPresentation.Default;
    public WallpaperPresentation? Requested { get; private set; }
    public string? RequestedPath { get; private set; }
    public string? MediaPath { get; private set; }
    public int RevealPercent => Presentation.RevealPercent;
    public WallpaperFitMode FitMode => Presentation.Fit;
    public long ActiveGeneration { get; private set; }
    public int Requests { get; private set; }
    public bool Fail { get; set; }
    public void Hold() { _gate = new(TaskCreationOptions.RunContinuationsAsynchronously); _entered = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public void Release() => _gate!.TrySetResult();
    public async Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> executables, CancellationToken token, WallpaperPresentation? presentation = null)
    {
      Requests++; Requested = presentation; RequestedPath = path; _entered.TrySetResult(); var gate = _gate;
      try { if (gate is not null) await gate.Task.WaitAsync(token); }
      finally { if (ReferenceEquals(gate, _gate)) _gate = null; }
      token.ThrowIfCancellationRequested(); if (Fail) throw new IOException("A11 fixture apply failed.");
      Presentation = presentation!; MediaPath = path; IsActive = true; IsPaused = false; ActiveGeneration++;
    }
    public void SetReveal(int value) => Presentation = Presentation with { RevealPercent = value };
    public void Pause() { IsPaused = IsActive || IsPaused; IsActive = false; }
    public void Resume() { IsActive = IsPaused; IsPaused = false; }
    public void Remove() { IsActive = IsPaused = false; ActiveGeneration = 0; }
    public void Dispose() => Remove();
  }
  private static void Reject(Action action)
  {
    try { action(); } catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or JsonException or InvalidOperationException or UnauthorizedAccessException) { return; }
    throw new InvalidOperationException("An invalid profile/history operation was accepted.");
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A11 state fixture: " + message); }
}
