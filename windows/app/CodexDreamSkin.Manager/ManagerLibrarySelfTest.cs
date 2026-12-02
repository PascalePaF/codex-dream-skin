using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexDreamSkin.Manager;

// Private filesystem fixtures only: never reads the user's settings, scans
// their Wallpaper Engine library, or starts a manager/official app window.
internal static class ManagerLibrarySelfTest
{
  public static void Run()
  {
    var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
    var fixture = Path.Combine(temporaryRoot, "codex-library-self-test-" + Guid.NewGuid().ToString("N"));
    SettingsStore.EnsureNoReparsePoints(temporaryRoot);
    Directory.CreateDirectory(fixture);
    try
    {
      MigrationAndMembership(fixture);
      UnknownFields(fixture);
      CorruptionAndFailedWrites(fixture);
    }
    finally
    {
      var fullFixture = Path.GetFullPath(fixture);
      var prefix = temporaryRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (!fullFixture.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(fullFixture).StartsWith("codex-library-self-test-", StringComparison.Ordinal))
        throw new IOException("Refusing to clean an unexpected library self-test path.");
      SettingsStore.EnsureNoReparsePoints(fullFixture);
      foreach (var path in Directory.EnumerateFileSystemEntries(fullFixture, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(fullFixture, recursive: true);
    }
  }

  private static void MigrationAndMembership(string fixture)
  {
    var library = Path.Combine(fixture, "original-library");
    var otherLibrary = Path.Combine(fixture, "new-library");
    var workshop = Path.Combine(fixture, "steamapps", "workshop", "content", "431960");
    Directory.CreateDirectory(library);
    Directory.CreateDirectory(otherLibrary);
    var localPath = Path.Combine(library, "本地壁纸.png");
    File.WriteAllText(localPath, "private image fixture, not decoded");
    var local = Item(localPath);
    var references = new List<WallpaperEngineReference>();
    for (var index = 0; index < 49; index++)
    {
      var reference = new WallpaperEngineReference
      {
        WorkshopId = (1000 + index).ToString(), WorkshopRoot = workshop,
        RelativePath = "scene.pkg", Name = "旧 WE 壁纸 " + index,
      };
      var media = Path.Combine(workshop, reference.WorkshopId, reference.RelativePath);
      Directory.CreateDirectory(Path.GetDirectoryName(media)!);
      File.WriteAllText(media, "private scene " + index);
      references.Add(reference);
    }
    var settingsPath = Path.Combine(fixture, "migrated-settings.json");
    var a3Json = JsonSerializer.Serialize(new
    {
      LibraryPath = library, StartWithWindows = true, WallpaperEngineImports = references,
      SidebarFraction = 0.23, LibraryFraction = 0.67,
    });
    File.WriteAllText(settingsPath, a3Json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    var store = new SettingsStore(settingsPath);
    var settings = store.Load();
    Require(File.ReadAllText(settingsPath) == a3Json, "Loading silently rewrote the A3 source file.");
    Require(settings.WallpaperEngineImports.Count == 49 && settings.LibraryGroups.Count == 1 &&
      settings.LibraryGroups[0].Id == WallpaperLibraryState.WallpaperEngineGroupId &&
      settings.LibraryGroups[0].WallpaperKeys.Count == 49, "A3 migration lost imports or default membership.");
    Require(settings.StartWithWindows && settings.SidebarFraction == 0.23 && settings.LibraryFraction == 0.67,
      "Library migration changed unrelated settings.");
    var importedReference = settings.WallpaperEngineImports[0];
    var engine = Item(Path.Combine(workshop, importedReference.WorkshopId, "scene.pkg"), importedReference);
    var engineContents = File.ReadAllBytes(engine.Path);
    var localContents = File.ReadAllBytes(local.Path);
    var mixed = WallpaperLibraryState.CreateGroup(settings, " 混合壁纸 ");
    var another = WallpaperLibraryState.CreateGroup(settings, "另一个分组");
    Require(mixed.Name == "混合壁纸", "Group names were not trimmed.");
    WallpaperLibraryState.AddToGroup(settings, mixed.Id, new[] { local, engine, local });
    WallpaperLibraryState.AddToGroup(settings, another.Id, local);
    Require(mixed.WallpaperKeys.Count == 2 && another.WallpaperKeys.Count == 1 &&
      settings.WallpaperEngineImports.Count == 49, "Duplicate/cross-source membership duplicated a reference.");
    Require(!WallpaperLibraryState.AddToGroup(settings, mixed.Id, local), "Repeated add was not idempotent.");
    var caseVariant = local with { Path = local.Path.ToUpperInvariant() };
    Require(WallpaperLibraryState.Filter(settings, new[] { local, caseVariant, engine }, mixed.Id).Count == 2,
      "Case-insensitive paths or mixed source group filtering failed.");
    Require(WallpaperLibraryState.Filter(settings, new[] { local, engine }, WallpaperLibraryState.UngroupedGroupId).Count == 0,
      "Grouped items appeared in the ungrouped view.");
    WallpaperLibraryState.RenameGroup(settings, mixed.Id, "自定义合集");
    Require(mixed.Name == "自定义合集", "Rename lost the existing group.");
    Throws<ArgumentException>(() => WallpaperLibraryState.CreateGroup(settings, "  "));
    Throws<ArgumentException>(() => WallpaperLibraryState.CreateGroup(settings, "x\ny"));
    Throws<ArgumentException>(() => WallpaperLibraryState.CreateGroup(settings, new string('长', 61)));
    Throws<ArgumentException>(() => WallpaperLibraryState.RenameGroup(settings, mixed.Id, another.Name));
    Throws<ArgumentException>(() => WallpaperLibraryState.DeleteGroup(settings, WallpaperLibraryState.AllGroupId));
    Throws<ArgumentException>(() => WallpaperLibraryState.AddToGroup(settings, "missing", local));
    Throws<ArgumentException>(() => WallpaperLibraryState.RestoreToLibrary(settings, local with { Path = "relative.png" }));
    Throws<ArgumentException>(() => WallpaperLibraryState.RestoreToLibrary(settings, engine with { Path = local.Path }));
    Throws<ArgumentException>(() => WallpaperLibraryState.KeyFor(local with { Path = local.Path + ":stream" }));

    store.Save(settings);
    settings = new SettingsStore(settingsPath).Load();
    mixed = settings.LibraryGroups.Single(group => group.Id == mixed.Id);
    another = settings.LibraryGroups.Single(group => group.Id == another.Id);
    Require(mixed.Name == "自定义合集" && mixed.WallpaperKeys.Count == 2 && another.WallpaperKeys.Count == 1,
      "Restart did not preserve renamed/multiple memberships.");
    settings.LibraryPath = otherLibrary;
    store.Save(settings);
    settings = store.Load();
    Require(WallpaperLibraryState.ResolveLocalReferences(settings).Single().Path == local.Path &&
      WallpaperLibraryState.Filter(settings, new[] { local, engine }, mixed.Id).Count == 2,
      "Changing the scanned folder lost independently referenced grouped files.");

    WallpaperLibraryState.RemoveFromGroup(settings, mixed.Id, local);
    Require(WallpaperLibraryState.Filter(settings, new[] { local, engine }, mixed.Id).Single() == engine &&
      WallpaperLibraryState.Filter(settings, new[] { local }, another.Id).Count == 1,
      "Removing one membership affected a different group.");
    WallpaperLibraryState.DeleteGroup(settings, mixed.Id);
    WallpaperLibraryState.DeleteGroup(settings, WallpaperLibraryState.WallpaperEngineGroupId);
    store.Save(settings);
    settings = store.Load();
    Require(settings.WallpaperEngineImports.Count == 49 && settings.LibraryGroups.Count == 1 &&
      settings.LibraryGroups[0].Id == another.Id, "Deleted default group was recreated or its files were removed.");
    Require(WallpaperLibraryState.Filter(settings, new[] { local, engine }, WallpaperLibraryState.UngroupedGroupId)
      .Single() == engine, "Deleting a group did not make its otherwise ungrouped members available.");

    WallpaperLibraryState.RemoveFromLibrary(settings, new[] { local, engine });
    store.Save(settings);
    settings = store.Load();
    Require(settings.WallpaperEngineImports.Count == 48 && settings.LocalWallpaperPaths.Count == 0 &&
      settings.ExcludedWallpaperKeys.Count == 2 && settings.LibraryGroups[0].WallpaperKeys.Count == 0,
      "Library removal did not remove references, all memberships, and scanning visibility together.");
    Require(WallpaperLibraryState.Filter(settings, new[] { local, engine, caseVariant }, WallpaperLibraryState.AllGroupId).Count == 0,
      "A scan resurrected a deliberately removed wallpaper.");
    Require(File.ReadAllBytes(local.Path).AsSpan().SequenceEqual(localContents) &&
      File.ReadAllBytes(engine.Path).AsSpan().SequenceEqual(engineContents),
      "A metadata removal changed a source wallpaper file.");
    Require(!WallpaperLibraryState.RemoveFromLibrary(settings, local), "Repeated library removal was not idempotent.");
    WallpaperLibraryState.RestoreToLibrary(settings, new[] { local, engine });
    Require(settings.ExcludedWallpaperKeys.Count == 0 && settings.WallpaperEngineImports.Count == 49 &&
      WallpaperLibraryState.Filter(settings, new[] { local, engine }, WallpaperLibraryState.AllGroupId).Count == 2,
      "Explicit re-import did not clear the removed state.");
    Require(settings.LibraryGroups.All(group => group.WallpaperKeys.Count == 0),
      "Restoring a file unexpectedly restored deleted memberships.");
    store.Save(settings);
    var missingPath = Path.Combine(library, "temporarily-offline.jpg");
    WallpaperLibraryState.AddToGroup(settings, another.Id, Item(missingPath));
    store.Save(settings);
    settings = store.Load();
    _ = WallpaperLibraryState.ResolveLocalReferences(settings);
    Require(settings.LocalWallpaperPaths.Contains(missingPath, StringComparer.OrdinalIgnoreCase) &&
      settings.LibraryGroups[0].WallpaperKeys.Contains(missingPath, StringComparer.OrdinalIgnoreCase),
      "A missing/offline source destructively removed its saved membership.");
  }

  private static void UnknownFields(string fixture)
  {
    var path = Path.Combine(fixture, "unknown-fields.json");
    var store = new SettingsStore(path);
    var settings = new AppSettings
    {
      LibraryPath = fixture,
      WallpaperEngineImports = new() { new() { WorkshopId = "1001", Name = "preserve incomplete legacy record" } },
    };
    var group = WallpaperLibraryState.CreateGroup(settings, "扩展字段");
    store.Save(settings);
    var document = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    document["FutureFeature"] = new JsonObject { ["Value"] = 7, ["Enabled"] = true };
    document["LaunchCodexWithWallpaper"] = false;
    document["LibraryGroups"]![0]!["FutureGroup"] = "kept";
    document["WallpaperEngineImports"]![0]!["FutureImport"] = new JsonArray(1, 2, 3);
    File.WriteAllText(path, document.ToJsonString());
    settings = store.Load();
    document["FutureFeature"]!["Value"] = 9;
    File.WriteAllText(path, document.ToJsonString());
    var externallyUpdated = File.ReadAllBytes(path);
    Throws<IOException>(() => store.Save(settings));
    Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(externallyUpdated),
      "A stale settings model overwrote a field added by another program.");
    settings = store.Load();
    WallpaperLibraryState.RenameGroup(settings, group.Id, "仍保留扩展字段");
    settings.SidebarFraction = 0.31;
    store.Save(settings);
    var saved = JsonNode.Parse(File.ReadAllText(path))!;
    Require(saved["FutureFeature"]!["Value"]!.GetValue<int>() == 9 &&
      !saved["LaunchCodexWithWallpaper"]!.GetValue<bool>() &&
      saved["LibraryGroups"]![0]!["FutureGroup"]!.GetValue<string>() == "kept" &&
      saved["WallpaperEngineImports"]![0]!["FutureImport"]!.AsArray().Count == 3 &&
      saved["SidebarFraction"]!.GetValue<double>() == 0.31,
      "Saving known settings erased or reverted unknown root/nested fields.");
    Require(store.Load().WallpaperEngineImports.Single().Name == "preserve incomplete legacy record",
      "Migration discarded an incomplete historical reference.");
  }

  private static void CorruptionAndFailedWrites(string fixture)
  {
    var path = Path.Combine(fixture, "atomic-settings.json");
    var store = new SettingsStore(path);
    var settings = new AppSettings { LibraryPath = fixture };
    store.Save(settings);
    var original = File.ReadAllBytes(path);
    WallpaperLibraryState.CreateGroup(settings, "未成功保存");
    using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
      ThrowsWriteFailure(() => store.Save(settings));
    Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(original), "Failed atomic replace damaged the previous file.");
    Require(Directory.GetFiles(fixture, "atomic-settings.json.*.tmp").Length == 0,
      "A failed write left its staged settings behind.");
    store.Save(settings);
    Require(store.Load().LibraryGroups.Single().Name == "未成功保存", "A retry after failed save did not work.");
    var external = JsonNode.Parse(File.ReadAllText(path))!;
    external["LibraryPath"] = Path.Combine(fixture, "user-selected-new-library");
    external["LibraryGroups"]!.AsArray().Add(new JsonObject
    {
      ["Id"] = "user-created", ["Name"] = "用户新增分组", ["WallpaperKeys"] = new JsonArray(),
    });
    File.WriteAllText(path, external.ToJsonString());
    var externalBytes = File.ReadAllBytes(path);
    Throws<IOException>(() => store.Save(settings));
    Throws<IOException>(() => new SettingsStore(path).Save(new AppSettings { LibraryPath = fixture }));
    Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(externalBytes),
      "A stale/new settings store overwrote a user's concurrent library changes.");
    var reloaded = store.Load();
    reloaded.SidebarFraction = 0.29;
    store.Save(reloaded);
    Require(store.Load().LibraryGroups.Count == 2 && store.Load().LibraryPath.EndsWith("user-selected-new-library"),
      "Reloading after a concurrent edit did not allow a safe subsequent save.");

    foreach (var invalid in new[]
    {
      "{", "null", "[]", "{} {}", "{\"LibraryPath\":\"a\",\"LibraryPath\":\"b\"}",
      "{\"LibraryGroups\":\"not a list\"}", "{\"LibrarySchemaVersion\":2}",
      "{\"LocalWallpaperPaths\":[\"relative.png\"]}",
      "{\"LibraryGroups\":[{\"Id\":\"all\",\"Name\":\"fake system view\"}]}",
    })
    {
      File.WriteAllText(path, invalid);
      Throws<InvalidDataException>(() => new SettingsStore(path).Load());
      Throws<InvalidDataException>(() => new SettingsStore(path).Save(new AppSettings { LibraryPath = fixture }));
      Require(File.ReadAllText(path) == invalid, "Corrupt settings were overwritten by defaults.");
    }
    using (var tooLarge = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
      tooLarge.SetLength(SettingsStore.MaximumSettingsBytes + 1L);
    Throws<InvalidDataException>(() => store.Load());
    Throws<InvalidDataException>(() => store.Save(settings));
    Require(new FileInfo(path).Length == SettingsStore.MaximumSettingsBytes + 1L,
      "An oversized settings file was silently replaced.");
    File.WriteAllBytes(path, original);
    _ = store.Load();
    var excessive = new AppSettings { LibraryPath = fixture };
    for (var index = 0; index <= WallpaperLibraryState.MaximumGroups; index++)
      excessive.LibraryGroups.Add(new WallpaperLibraryGroup { Id = "group-" + index, Name = "分组 " + index });
    Throws<InvalidDataException>(() => store.Save(excessive));
    Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(original), "An invalid outgoing model changed existing settings.");
  }

  private static WallpaperItem Item(string path, WallpaperEngineReference? reference = null) => new(
    path, Path.GetFileNameWithoutExtension(path), Path.GetExtension(path).ToUpperInvariant(),
    reference is null ? WallpaperKind.Image : WallpaperKind.Scene,
    File.Exists(path) ? new FileInfo(path).Length : 0, DateTime.UtcNow,
    reference is null ? WallpaperSource.Library : WallpaperSource.WallpaperEngine, reference);

  private static void Throws<TException>(Action action) where TException : Exception
  {
    try { action(); }
    catch (TException) { return; }
    throw new InvalidOperationException("Expected " + typeof(TException).Name + " from invalid library input.");
  }

  private static void ThrowsWriteFailure(Action action)
  {
    try { action(); }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }
    throw new InvalidOperationException("A locked settings file unexpectedly allowed replacement.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}
