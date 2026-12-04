using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexDreamSkin.Manager;

// Every filesystem mutation is inside this test's private fixture. The recycle
// delegate moves to a simulated bin: these tests NEVER invoke Windows recycling.
internal static class ManagerA6LibrarySelfTest
{
  // Explicit diagnostic entry only: the normal Run() below always injects a
  // simulated recycler. This smoke creates a new, caller-named D-drive fixture
  // and leaves ONLY its own small project in the real Recycle Bin for inspection.
  public static WallpaperRecycleReceipt RunRecycleSmoke(string root)
  {
    var full = Path.GetFullPath(root);
    var name = Path.GetFileName(full);
    const string prefix = "recycle-smoke-a6-";
    if (!string.Equals(Path.GetPathRoot(full), @"D:\", StringComparison.OrdinalIgnoreCase) ||
        !name.StartsWith(prefix, StringComparison.Ordinal) ||
        !Guid.TryParseExact(name[prefix.Length..], "N", out _) || Directory.Exists(full) || File.Exists(full))
      throw new ArgumentException("Real recycle smoke requires a fresh D-drive recycle-smoke-a6-GUID directory.");
    SettingsStore.EnsureNoReparsePoints(full);
    Directory.CreateDirectory(full);
    var fixture = CreateProject(full, "source", "97000000000000001");
    var content = "Codex A6 private recycle smoke " + Guid.NewGuid().ToString("N");
    File.WriteAllText(fixture.Item.Path, content);
    var store = new SettingsStore(Path.Combine(full, "fixture-settings.json"));
    store.Save(fixture.Settings);
    var removal = new WallpaperFileRemoval(Path.Combine(full, "fixture-journal"));
    var plan = WallpaperFileRemoval.GetDeletionInfo(fixture.Settings, fixture.Item);
    var receipt = removal.RecycleAsync(plan, fixture.Settings).GetAwaiter().GetResult();
    Require(receipt.JournalWarning is null && !Directory.Exists(plan.ProjectDirectory) &&
      Directory.Exists(receipt.RecycleLocation) &&
      File.ReadAllText(Path.Combine(receipt.RecycleLocation, "clip.mp4")) == content,
      "Real Shell smoke did not preserve the private project in the Recycle Bin.");
    Require(removal.ReadPendingCompletions().Single().OperationId == receipt.OperationId,
      "Real Shell smoke did not persist its completion receipt.");
    WallpaperFileRemoval.RemoveReferences(fixture.Settings, plan);
    store.Save(fixture.Settings);
    removal.Complete(receipt);
    Require(new SettingsStore(store.SettingsPath).Load().WallpaperEngineImports.Count == 0 &&
      removal.ReadPendingCompletions().Count == 0, "Real Shell smoke did not finish metadata cleanup.");
    return receipt;
  }

  public static void Run()
  {
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
      "a6-library-fixture-" + Guid.NewGuid().ToString("N")));
    SettingsStore.EnsureNoReparsePoints(root);
    Directory.CreateDirectory(root);
    try
    {
      WallpaperFileRemoval.ValidateRecycleSinkInterop();
      GroupOrderAndNames(root);
      GroupInputFailures(root);
      RecycleValidation(root);
      RecycleAndRecoverMetadata(root);
      ReparseRejection(root);
    }
    finally
    {
      var prefix = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (!root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(root).StartsWith("a6-library-fixture-", StringComparison.Ordinal))
        throw new IOException("Refusing to clean an unexpected A6 fixture.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void GroupOrderAndNames(string root)
  {
    var path = Path.Combine(root, "groups.json");
    var existing = new AppSettings { LibraryPath = root, LibrarySchemaVersion = 1 };
    for (var index = 0; index < 49; index++)
      existing.WallpaperEngineImports.Add(new WallpaperEngineReference
      {
        WorkshopId = (1000 + index).ToString(), WorkshopRoot = Path.Combine(root, "steamapps", "workshop", "content", "431960"),
        RelativePath = "scene.pkg", Name = "Existing " + index,
      });
    existing.LibraryGroups.Add(new WallpaperLibraryGroup { Id = "wallpaper-engine", Name = "Wallpaper Engine" });
    existing.LibraryGroups.Add(new WallpaperLibraryGroup { Id = "my-group", Name = "My group" });
    var legacy = JsonNode.Parse(JsonSerializer.Serialize(existing))!.AsObject();
    legacy.Remove(nameof(AppSettings.LibraryGroupOrder));
    legacy.Remove(nameof(AppSettings.BuiltInGroupNames));
    legacy.Remove(nameof(AppSettings.IsLightTheme));
    legacy["FutureField"] = new JsonObject { ["untouched"] = 42 };
    File.WriteAllText(path, legacy.ToJsonString());
    var store = new SettingsStore(path);
    var settings = store.Load();
    Require(settings.LibrarySchemaVersion == 1 && settings.WallpaperEngineImports.Count == 49 && !settings.IsLightTheme,
      "A5 migration changed its schema, references, or default manager theme.");
    Require(WallpaperLibraryState.GetOrderedGroups(settings).Select(group => group.Id)
      .SequenceEqual(new[] { "all", WallpaperLibraryState.FavoritesGroupId, "ungrouped", "wallpaper-engine", "my-group" }), "Legacy group order was not preserved when adding the favorites view.");
    WallpaperLibraryState.RenameGroup(settings, "all", "Every wallpaper");
    WallpaperLibraryState.RenameGroup(settings, "ungrouped", "No category");
    WallpaperLibraryState.RenameGroup(settings, "wallpaper-engine", "Workshop");
    WallpaperLibraryState.RenameGroup(settings, "my-group", "Favorites");
    Require(WallpaperLibraryState.ReorderGroup(settings, "wallpaper-engine", "all", after: false), "WE group did not move.");
    Require(WallpaperLibraryState.ReorderGroup(settings, "all", "my-group", after: true), "Built-in group did not move.");
    Require(!WallpaperLibraryState.ReorderGroup(settings, "all", "all", after: true), "A self-drop changed order.");
    settings.IsLightTheme = true;
    store.Save(settings);
    var restarted = new SettingsStore(path).Load();
    Require(restarted.IsLightTheme && restarted.WallpaperEngineImports.Count == 49 &&
      restarted.LibraryGroupOrder.SequenceEqual(new[] { "wallpaper-engine", WallpaperLibraryState.FavoritesGroupId, "ungrouped", "my-group", "all" }),
      "Group order/theme/imports were not persisted.");
    Require(WallpaperLibraryState.GetOrderedGroups(restarted).Select(group => group.Name)
      .SequenceEqual(new[] { "Workshop", "收藏", "No category", "Favorites", "Every wallpaper" }), "Display names were not persisted.");
    Require(restarted.ExtensionData!["FutureField"].GetProperty("untouched").GetInt32() == 42, "Unknown settings were lost.");
    Throws<ArgumentException>(() => WallpaperLibraryState.DeleteGroup(restarted, "all"));
    Throws<ArgumentException>(() => WallpaperLibraryState.DeleteGroup(restarted, "ungrouped"));
    var added = WallpaperLibraryState.CreateGroup(restarted, "New group");
    Require(restarted.LibraryGroupOrder.Last() == added.Id, "New groups were not appended.");
    WallpaperLibraryState.DeleteGroup(restarted, added.Id);
    Require(!restarted.LibraryGroupOrder.Contains(added.Id), "Deleted group's order entry survived.");

    var collision = new AppSettings { LibraryPath = root, LibrarySchemaVersion = 1 };
    collision.LibraryGroups.Add(new WallpaperLibraryGroup { Id = "legacy-all", Name = "全部壁纸" });
    collision.LibraryGroups.Add(new WallpaperLibraryGroup { Id = "legacy-ungrouped", Name = "未分组" });
    WallpaperLibraryState.Normalize(collision);
    Require(collision.LibraryGroups[0].Name == "全部壁纸" && collision.LibraryGroups[1].Name == "未分组" &&
      WallpaperLibraryState.DisplayName(collision, "all") != "全部壁纸" &&
      WallpaperLibraryState.GetOrderedGroups(collision).Select(group => group.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 5,
      "Legacy custom names colliding with built-ins were not preserved uniquely.");
    collision.LibraryGroupOrder = new() { "all", "all", "missing", "legacy-all" };
    WallpaperLibraryState.Normalize(collision);
    Require(collision.LibraryGroupOrder.SequenceEqual(new[] { "all", WallpaperLibraryState.FavoritesGroupId, "legacy-all", "ungrouped", "legacy-ungrouped" }),
      "Stale or repeated order entries were not normalized.");
  }

  private static void GroupInputFailures(string root)
  {
    var settings = new AppSettings { LibraryPath = root };
    WallpaperLibraryState.Normalize(settings);
    WallpaperLibraryState.CreateGroup(settings, "Existing");
    foreach (var invalid in new[] { "", " ", "bad\nname", new string('x', 61), "Existing", "未分组" })
      Throws<ArgumentException>(() => WallpaperLibraryState.RenameGroup(settings, "all", invalid));
    Throws<ArgumentException>(() => WallpaperLibraryState.ReorderGroup(settings, "missing", "all", false));
    var invalidOrder = Clone(settings);
    invalidOrder.LibraryGroupOrder = Enumerable.Repeat("all", WallpaperLibraryState.MaximumGroups + 4).ToList();
    Throws<InvalidDataException>(() => WallpaperLibraryState.Normalize(invalidOrder));
    var invalidNames = Clone(settings);
    invalidNames.BuiltInGroupNames["unknown"] = "Cannot rename an unknown system view";
    Throws<InvalidDataException>(() => WallpaperLibraryState.Normalize(invalidNames));

    var path = Path.Combine(root, "group-save-failure.json");
    var store = new SettingsStore(path);
    store.Save(settings);
    var draft = Clone(settings);
    WallpaperLibraryState.RenameGroup(draft, "all", "Changed in draft");
    var external = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    external["OtherProgramField"] = "new value";
    File.WriteAllText(path, external.ToJsonString());
    var bytes = File.ReadAllBytes(path);
    Throws<IOException>(() => store.Save(draft));
    Require(File.ReadAllBytes(path).SequenceEqual(bytes) && WallpaperLibraryState.DisplayName(settings, "all") == "全部壁纸",
      "Failed settings save changed disk state or the committed in-memory name.");
  }

  private static void RecycleValidation(string root)
  {
    var fixture = CreateProject(root, "validation", "212345");
    var called = 0;
    var removal = new WallpaperFileRemoval(Path.Combine(root, "validation-journal"), (_, _) => { called++; throw new IOException("Simulated bin failure"); });
    var plan = WallpaperFileRemoval.GetDeletionInfo(fixture.Settings, fixture.Item);
    var before = JsonSerializer.Serialize(fixture.Settings);
    Throws<IOException>(() => removal.RecycleAsync(plan, fixture.Settings).GetAwaiter().GetResult());
    Require(called == 1 && File.Exists(fixture.Item.Path) && JsonSerializer.Serialize(fixture.Settings) == before,
      "A failed recycle removed library references or source files.");
    Require(removal.ReadPendingCompletions().Count == 0, "Failed recycle left a false completion.");
    called = 0;
    var mismatched = Clone(fixture.Settings);
    mismatched.WallpaperEngineImports[0].Name = "Another reference";
    Throws<InvalidDataException>(() => removal.RecycleAsync(plan, mismatched).GetAwaiter().GetResult());
    File.WriteAllText(Path.Combine(plan.ProjectDirectory, "added-after-confirmation.txt"), "new content");
    Throws<IOException>(() => removal.RecycleAsync(plan, fixture.Settings).GetAwaiter().GetResult());
    Require(called == 0, "Changed references or changed project contents reached the recycler.");
    var renewed = WallpaperFileRemoval.GetDeletionInfo(fixture.Settings, fixture.Item);
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    Throws<OperationCanceledException>(() => removal.RecycleAsync(renewed, fixture.Settings, cancellation.Token).GetAwaiter().GetResult());
    Require(called == 0, "Cancellation did not stop recycling.");

    var noMove = new WallpaperFileRemoval(Path.Combine(root, "no-move-journal"), (_, _) => "simulated but not moved");
    Throws<IOException>(() => noMove.RecycleAsync(renewed, fixture.Settings).GetAwaiter().GetResult());
    Require(noMove.ReadPendingCompletions().Count == 0 && File.Exists(fixture.Item.Path), "An unchanged directory was reported as recycled.");
    Throws<ArgumentException>(() => WallpaperFileRemoval.GetDeletionInfo(fixture.Settings, fixture.Item with { Source = WallpaperSource.Library }));
    foreach (var relative in new[] { "..\\elsewhere.mp4", "sub\\..\\clip.mp4", "C:\\outside.mp4", "clip.mp4:stream", ".\\clip.mp4" })
    {
      var bad = CopyReference(fixture.Item.WallpaperEngineReference!);
      bad.RelativePath = relative;
      Throws<ArgumentException>(() => WallpaperFileRemoval.GetDeletionInfo(fixture.Settings, fixture.Item with { WallpaperEngineReference = bad }));
    }
    foreach (var id in new[] { "../212345", "", "12a", new string('1', 21) })
    {
      var bad = CopyReference(fixture.Item.WallpaperEngineReference!);
      bad.WorkshopId = id;
      Throws<ArgumentException>(() => WallpaperFileRemoval.GetDeletionInfo(fixture.Settings, fixture.Item with { WallpaperEngineReference = bad }));
    }
    var wrongRoot = CopyReference(fixture.Item.WallpaperEngineReference!);
    wrongRoot.WorkshopRoot = Path.Combine(root, "ordinary-library");
    Throws<ArgumentException>(() => WallpaperFileRemoval.GetDeletionInfo(fixture.Settings, fixture.Item with { WallpaperEngineReference = wrongRoot }));
    var blockedJournal = Path.Combine(root, "journal-is-a-file");
    File.WriteAllText(blockedJournal, "keep");
    var failureBeforeMove = new WallpaperFileRemoval(blockedJournal, (_, _) => { called++; return "not reached"; });
    Throws<IOException>(() => failureBeforeMove.RecycleAsync(renewed, fixture.Settings).GetAwaiter().GetResult());
    Require(called == 0 && File.ReadAllText(blockedJournal) == "keep", "Failed journal preparation reached the recycler.");
  }

  private static void RecycleAndRecoverMetadata(string root)
  {
    var fixture = CreateProject(root, "recovery", "312345");
    var secondPath = Path.Combine(Path.GetDirectoryName(fixture.Item.Path)!, "second.mp4");
    File.WriteAllText(secondPath, "second private source");
    var secondReference = CopyReference(fixture.Item.WallpaperEngineReference!);
    secondReference.RelativePath = "second.mp4";
    fixture.Settings.WallpaperEngineImports.Add(secondReference);
    fixture.Settings.LocalWallpaperPaths.Add(secondPath);
    var group = WallpaperLibraryState.CreateGroup(fixture.Settings, "Recovery fixtures");
    group.WallpaperKeys.AddRange(new[] { fixture.Item.Path, secondPath });
    var unrelated = Path.Combine(root, "unrelated-source.mp4");
    File.WriteAllText(unrelated, "must remain");
    fixture.Settings.LocalWallpaperPaths.Add(unrelated);
    group.WallpaperKeys.Add(unrelated);
    var store = new SettingsStore(Path.Combine(root, "recovery-settings.json"));
    store.Save(fixture.Settings);
    var committed = JsonSerializer.Serialize(fixture.Settings);
    var plan = WallpaperFileRemoval.GetDeletionInfo(fixture.Settings, fixture.Item);
    var journalPath = Path.Combine(root, "recovery-journal");
    var simulatedBin = Path.Combine(root, "simulated-bin");
    Directory.CreateDirectory(simulatedBin);
    var removal = new WallpaperFileRemoval(journalPath, (confirmed, _) =>
    {
      Require(Directory.GetFiles(journalPath, "*.json").Length == 1, "Recovery plan was not durable before the move.");
      var destination = Path.Combine(simulatedBin, confirmed.WorkshopId);
      Directory.Move(confirmed.ProjectDirectory, destination);
      return destination;
    });
    var receipt = removal.RecycleAsync(plan, fixture.Settings).GetAwaiter().GetResult();
    Require(receipt.JournalWarning is null && !Directory.Exists(plan.ProjectDirectory) &&
      File.Exists(Path.Combine(receipt.RecycleLocation, "clip.mp4")) &&
      JsonSerializer.Serialize(fixture.Settings) == committed, "Recycling mutated metadata or failed the private move.");
    var pending = new WallpaperFileRemoval(journalPath, (_, _) => throw new InvalidOperationException("Recovery must never recycle again"))
      .ReadPendingCompletions();
    Require(pending.Count == 1 && pending[0].Plan == plan, "Confirmed recovery record did not survive reopening.");
    var external = JsonNode.Parse(File.ReadAllText(store.SettingsPath))!.AsObject();
    external["ConcurrentUserValue"] = "keep";
    File.WriteAllText(store.SettingsPath, external.ToJsonString());
    var next = Clone(fixture.Settings);
    WallpaperLibraryState.RemoveFromLibrary(next, new WallpaperItem(unrelated, "Unrelated", ".MP4", WallpaperKind.Video, 1, DateTime.UtcNow));
    WallpaperFileRemoval.RemoveReferences(next, plan);
    Throws<IOException>(() => store.Save(next));
    Require(removal.ReadPendingCompletions().Count == 1 && File.Exists(unrelated), "Failed metadata save discarded recovery or unrelated source.");
    var latestStore = new SettingsStore(store.SettingsPath);
    var latest = latestStore.Load();
    var extraGroup = WallpaperLibraryState.CreateGroup(latest, "Created while recycling");
    WallpaperFileRemoval.RemoveReferences(latest, pending[0].Plan);
    latestStore.Save(latest);
    removal.Complete(pending[0]);
    var restarted = latestStore.Load();
    Require(restarted.WallpaperEngineImports.Count == 0 && !restarted.LocalWallpaperPaths.Contains(secondPath) &&
      restarted.LocalWallpaperPaths.Contains(unrelated) && restarted.LibraryGroups.Any(item => item.Id == extraGroup.Id) &&
      restarted.LibraryGroups.Single(item => item.Id == group.Id).WallpaperKeys.SequenceEqual(new[] { unrelated }) &&
      restarted.ExtensionData!["ConcurrentUserValue"].GetString() == "keep" && removal.ReadPendingCompletions().Count == 0,
      "Metadata recovery lost concurrent data or left project references behind.");
    Require(File.ReadAllText(Path.Combine(receipt.RecycleLocation, "clip.mp4")) == "private source fixture" &&
      File.ReadAllText(unrelated) == "must remain", "The private recycled or unrelated source was changed.");

    // Prepared-only records and regenerated source directories never authorize
    // automatic metadata cleanup, much less another filesystem deletion.
    var second = CreateProject(root, "restored", "412345");
    var secondRemoval = new WallpaperFileRemoval(Path.Combine(root, "restored-journal"), (confirmed, _) =>
    {
      var destination = Path.Combine(simulatedBin, confirmed.WorkshopId);
      Directory.Move(confirmed.ProjectDirectory, destination);
      return destination;
    });
    var secondPlan = WallpaperFileRemoval.GetDeletionInfo(second.Settings, second.Item);
    var secondReceipt = secondRemoval.RecycleAsync(secondPlan, second.Settings).GetAwaiter().GetResult();
    Directory.CreateDirectory(secondPlan.ProjectDirectory);
    File.WriteAllText(second.Item.Path, "newly downloaded copy");
    Require(secondRemoval.ReadPendingCompletions().Count == 0, "Old journal hid a newly downloaded project.");
    var journalFile = Path.Combine(root, "restored-journal", secondReceipt.OperationId + ".json");
    var preparedOnly = File.ReadLines(journalFile).First() + "\n";
    File.WriteAllText(journalFile, preparedOnly);
    Require(secondRemoval.ReadPendingCompletions().Count == 0, "Prepared-only record was mistaken for successful recycling.");
    File.WriteAllText(journalFile, "{\"Version\":1,\"Version\":1}");
    Throws<InvalidDataException>(() => secondRemoval.ReadPendingCompletions());
    Require(File.ReadAllText(second.Item.Path) == "newly downloaded copy", "Corrupt journal changed source media.");
  }

  private static void ReparseRejection(string root)
  {
    var fixture = CreateProject(root, "reparse", "512345");
    var target = Path.Combine(root, "private-link-target");
    Directory.CreateDirectory(target);
    File.WriteAllText(Path.Combine(target, "outside.txt"), "private target untouched");
    var link = Path.Combine(Path.GetDirectoryName(fixture.Item.Path)!, "linked-subdirectory");
    Directory.CreateSymbolicLink(link, target);
    try { Throws<IOException>(() => WallpaperFileRemoval.GetDeletionInfo(fixture.Settings, fixture.Item)); }
    finally { Directory.Delete(link); }
    Require(File.ReadAllText(Path.Combine(target, "outside.txt")) == "private target untouched", "Link validation changed its target.");
  }

  private static (AppSettings Settings, WallpaperItem Item) CreateProject(string root, string area, string id)
  {
    var workshop = Path.Combine(root, area, "Steam", "steamapps", "workshop", "content", "431960");
    var project = Path.Combine(workshop, id);
    Directory.CreateDirectory(project);
    var media = Path.Combine(project, "clip.mp4");
    File.WriteAllText(media, "private source fixture");
    var reference = new WallpaperEngineReference { WorkshopId = id, WorkshopRoot = workshop, RelativePath = "clip.mp4", Name = "Private fixture" };
    var settings = new AppSettings { LibraryPath = root, WallpaperEngineImports = new() { reference } };
    WallpaperLibraryState.Normalize(settings);
    return (settings, new WallpaperItem(media, reference.Name, ".MP4", WallpaperKind.Video,
      new FileInfo(media).Length, File.GetLastWriteTime(media), WallpaperSource.WallpaperEngine, reference));
  }

  private static WallpaperEngineReference CopyReference(WallpaperEngineReference value) => new()
  { WorkshopId = value.WorkshopId, WorkshopRoot = value.WorkshopRoot, RelativePath = value.RelativePath, Name = value.Name };

  private static AppSettings Clone(AppSettings value) => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(value))!;
  private static void Throws<T>(Action action) where T : Exception
  {
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name + " from the A6 library fixture.");
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException(message); }
}
