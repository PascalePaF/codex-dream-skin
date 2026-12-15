using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal static class ManagerA14DownloadCatalogSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    var name = "codex-a14-discovery-" + Guid.NewGuid().ToString("N");
    var root = Path.Combine(temp, name);
    var report = new List<string>();
    try { Task.Run(() => CheckAsync(runtime, root, report)).GetAwaiter().GetResult(); }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(temp, "codex-a14-discovery-self-test.log"), report);
      if (Directory.Exists(root) && Path.GetDirectoryName(root) == temp && Path.GetFileName(root) == name)
      { SettingsStore.EnsureNoReparsePoints(root); Directory.Delete(root, true); }
    }
  }

  private static async Task CheckAsync(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var steam = Path.Combine(root, "SteamLibrary"); var content = WorkshopDownloadCatalog.ContentRoot(steam);
    var library = Path.Combine(root, "library"); Directory.CreateDirectory(library);
    string Project(string id, string type, string entry, string preview)
    {
      var folder = Path.Combine(content, id); Directory.CreateDirectory(folder);
      File.WriteAllText(Path.Combine(folder, "project.json"), JsonSerializer.Serialize(new { type, title = "私有样例 " + id, file = entry, preview }));
      return folder;
    }
    var webPath = Project("201", "web", "index.html", "art/poster.png");
    var appPath = Project("202", "application", "wallpaper.exe", "../201/art/poster.png");
    var moviePath = Project("203", "video", "original.mp4", "preview.jpg");
    var art = Path.Combine(webPath, "art", "poster.png");
    Directory.CreateDirectory(Path.GetDirectoryName(art)!);
    using (var cover = new System.Drawing.Bitmap(160, 90))
    { using var g = System.Drawing.Graphics.FromImage(cover); g.Clear(System.Drawing.Color.DarkCyan); cover.Save(art, System.Drawing.Imaging.ImageFormat.Png); }
    File.WriteAllText(Path.Combine(webPath, "index.html"), "<title>offline fixture</title>");
    File.WriteAllText(Path.Combine(appPath, "wallpaper.exe"), "not an executable");
    File.WriteAllText(Path.Combine(appPath, "preview.png"), "not an image");
    var video = Path.Combine(moviePath, "original.mp4");
    WallpaperVideoEncoder.EncodeFixture(video, 160, 90, Enumerable.Repeat(new byte[160 * 90 * 4], 30).ToArray());
    using (var file = new FileStream(video, FileMode.Open, FileAccess.Write, FileShare.None))
    {
      // A standard free-space box adds size without manufacturing or reading
      // 128 MiB of video frames. The track and its self-contained index are real.
      file.Seek(0, SeekOrigin.End);
      file.Write(new byte[] { 0, 0, 0, 0, 102, 114, 101, 101 });
      file.SetLength(128L * 1024 * 1024 + 1024);
    }
    File.WriteAllText(Path.Combine(appPath, "decoy.mp4"), "not an image");
    var native = Path.Combine(root, "native");
    using var host = new FixtureHost();
    using var service = new DreamSkinService(runtime, (_, args, token) =>
    {
      token.ThrowIfCancellationRequested();
      object response = args[1] switch
      {
        "ListWallpaperEngine" => new { items = Array.Empty<object>() },
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "ChatGPT.exe") } },
        "Pause" => new { paused = true },
        _ => throw new InvalidOperationException("Unexpected fixture call " + args[1]),
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(response), ""));
    }, host, native, () => true, engineRunningProbe: () => false, steamLibraries: () => new[] { steam });
    var items = await service.ListWallpaperEngineAsync(); Require(items.Count == 3, "Supplemental discovery missed or duplicated projects.");
    var web = items.Single(value => value.WorkshopId == "201"); var app = items.Single(value => value.WorkshopId == "202");
    var movie = items.Single(value => value.WorkshopId == "203");
    Require(web.ProjectType == WorkshopProjectType.Web && app.ProjectType == WorkshopProjectType.Application &&
      web.RelativePath == WorkshopProjectedCover.Descriptor && WorkshopOriginalStream.IsLargeVideo(movie) && movie.MediaPath == video &&
      WorkshopDownloadCatalog.Merge(items, new[] { steam, steam }, default).Count == items.Count, "Incorrect source identity.");
    var preview = await WallpaperImportPreview.LoadResultAsync(web, default);
    var missing = await WallpaperImportPreview.LoadResultAsync(app, default);
    Require(preview.Kind == WallpaperImportPreviewKind.WorkshopCover && preview.Bitmap is { } bitmap && bitmap.PixelWidth * 9 == bitmap.PixelHeight * 16 && !preview.IsComplete &&
      missing.Bitmap is null && missing.Kind == WallpaperImportPreviewKind.Unavailable, "Invalid cover or mislabeled complete artwork.");
    report.Add("PASS trusted discovery, one project card, declared cover and large original; rejected traversal and a fake image.");

    var clock = new FixtureClock();
    var stable = new HashSet<string>(); var webReady = new HashSet<string>();
    await using var monitor = new WallpaperAutoRenderMonitor(native, _ => Task.FromResult(items),
      (_, _, _) => throw new InvalidOperationException("A catalog-only source was sent to the video/scene queue."),
      new WallpaperAutoRenderOptions(AutoCatalog: true, RecordWebWallpapers: false), clock);
    monitor.DownloadsReady += list => stable.UnionWith(list.Select(value => value.WorkshopId));
    monitor.DownloadsReady += list => webReady.UnionWith(list.Where(value => value.ProjectType == WorkshopProjectType.Web).Select(value => value.WorkshopId));
    await monitor.PollOnceAsync();
    Require(stable.Count == 0, "First observation classified an unfinished download as ready.");
    var pending = Path.Combine(steam, "steamapps", "workshop", "downloads", "431960", "201");
    Directory.CreateDirectory(pending); var marker = Path.Combine(pending, "part"); File.WriteAllText(marker, "in progress");
    clock.Advance(); await monitor.PollOnceAsync();
    Require(stable.SetEquals(new[] { "202", "203" }) && webReady.Count == 0, "Incomplete project entered the library.");
    try { await service.PrepareWallpaperEngineImportAsync(web, default); throw new InvalidOperationException("Unfinished manual import passed."); }
    catch (IOException error) when (error.Message.Contains("Steam", StringComparison.Ordinal)) { }
    File.Delete(marker); clock.Advance(); await monitor.PollOnceAsync(); clock.Advance(); await monitor.PollOnceAsync();
    Require(stable.Count == 3 && webReady.SetEquals(new[] { "201" }) && monitor.Snapshot.QueuedCount == 0 &&
      monitor.Snapshot.CompletedCount == 0 && monitor.Snapshot.LatestFailure is null, "A stable source did not reach its proper queue.");
    report.Add("PASS two observations and Steam's download marker gate manual and automatic import; direct sources use no artifact queue.");

    var store = new SettingsStore(Path.Combine(root, "settings.json"));
    store.Save(new AppSettings { LibraryPath = library, AutoCheckUpdates = false });
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false);
    await model.InitializeAsync();
    var imported = await model.ImportWallpaperEngineAsync(new[] { web }, null, default);
    Require(imported.Failures.Count == 0, "Manual projected import failed.");
    await model.CatalogDownloadedWallpapersAsync(new[] { web, app }); await model.ReloadLibraryAsync();
    var row = model.Wallpapers.Single(x => x.Item.ProjectType == WorkshopProjectType.Web);
    var application = model.Wallpapers.Single(x => x.Item.ProjectType == WorkshopProjectType.Application);
    Require(store.Load().WallpaperEngineImports.Count == 2 && model.Wallpapers.Count == 2 &&
      store.Load().LibraryGroups.Single(group => group.Name == "Wallpaper Engine").WallpaperKeys.Contains(row.Item.Path) &&
      row.Detail.Contains("网页壁纸") && application.Detail.Contains("程序壁纸") && application.ThumbnailSource.Length < 0,
      "Manual and automatic catalog paths did not converge or mislabeled the media.");
    var saved = store.Load().WallpaperEngineImports;
    model.SetPlaylistPanelOpen(true);
    await model.PlaylistListingReady;
    Require(model.PlaylistEntries.Any(entry => entry.Key == row.Item.Path),
      "The group's playlist lost a Web wallpaper that is visible in the library.");
    model.SetPlaylistPanelOpen(false);
    Require(WallpaperEngineReferenceCatalog.ResolveAndPrune(saved, null, out _, () => Array.Empty<string>()).Count == 0,
      "A project could read a cover from an unregistered Steam library.");
    var display = await service.GetPreviewWallpaperAsync(row.Item, mode: WallpaperMediaMode.Still);
    Require(display.Path == art && display.Kind == WallpaperKind.Image, "Preview lost the original project cover.");
    await service.ApplySelectionAsync(row.Item, WallpaperPresentation.Default with { MediaMode = WallpaperMediaMode.Still });
    Require(host.Path is not null && host.Kind == WallpaperKind.Image && host.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
      new FileInfo(host.Path).Exists, "Original static cover did not reach the wallpaper host.");
    try { await service.ApplySelectionAsync(application.Item, WallpaperPresentation.Default with { MediaMode = WallpaperMediaMode.Motion });
      throw new InvalidOperationException("Application project entered a media player."); }
    catch (InvalidOperationException error) when (error.Message.Contains("仅支持显示工坊封面", StringComparison.Ordinal)) { }
    var imagePath = host.Path!;
    model.SelectedWallpaper = row;
    model.MediaMode = WallpaperMediaMode.Motion;
    model.Brightness = 7;
    model.SetDefaultParameters();
    Require(model.SaveParameterPreset("video", false), "Could not save the video preset.");
    model.SelectedWallpaper = application;
    Require(!model.MediaModeAvailable && model.MediaMode == WallpaperMediaMode.Still && !model.CanRestoreParameters &&
      model.Brightness == 7, "A Motion default made an application cover unusable.");
    model.Brightness = 18;
    model.UseParameterPreset("video");
    Require(model.MediaMode == WallpaperMediaMode.Still && model.Brightness == 7, "The preset reintroduced Motion.");
    model.SelectedWallpaper = row;
    Require(model.MediaMode == WallpaperMediaMode.Motion, "Static fallback changed another wallpaper's media mode.");
    report.Add("PASS motion defaults and presets adapt to cover-only projects and keep the source video settings.");
    var retained = RenderedSceneFiles.Attach(row.Item.WallpaperEngineReference!, new WallpaperRenderedScene(
      imagePath, 160, 90, Path.GetFileNameWithoutExtension(imagePath)));
    var live = WallpaperEngineReferenceCatalog.ResolveAndPrune(new List<WallpaperEngineReference> { retained }, null, out _,
      () => new[] { content }, native).Single();
    Require(live.ProjectCoverPath == imagePath && retained.ProjectType == WorkshopProjectType.Web, "Saved cover or project type was lost.");
    File.Move(web.MediaPath, Path.Combine(webPath, "offline.json"));
    var offline = WallpaperEngineReferenceCatalog.ResolveAndPrune(new List<WallpaperEngineReference> { retained }, null, out _,
      () => Array.Empty<string>(), native).Single();
    Require(offline.Path == web.MediaPath && offline.ProjectType == WorkshopProjectType.Web &&
      WallpaperThumbnailSource.Read(offline).Path == imagePath, "Offline card lost its identity, type or preserved cover.");
    Require(WallpaperEngineReferenceCatalog.ResolveAndPrune(new List<WallpaperEngineReference> { retained }, null, out _,
      () => Array.Empty<string>(), Path.Combine(root, "unrelated")).Count == 0, "Offline card accepted another installation's cached image.");
    var malformedRoot = Path.Combine(root, "corrupted"); Directory.CreateDirectory(Path.Combine(malformedRoot, "scene-renders"));
    retained.RenderedImagePath = Path.Combine(malformedRoot, "scene-renders", Path.GetFileName(imagePath));
    File.WriteAllText(retained.RenderedImagePath, "changed contents");
    Require(WallpaperEngineReferenceCatalog.ResolveAndPrune(new List<WallpaperEngineReference> { retained }, null, out _,
      () => Array.Empty<string>(), malformedRoot).Count == 0, "Offline card accepted corrupt cached bytes.");
    await model.StopAutoRenderAsync();
    report.Add("PASS persistent manual and automatic grouping, trusted project resolution, source labels, static cover preview/application, application motion rejected.");
    report.Add("PASS live and disconnected Web project use the verified original cover on one stable card; unrelated or corrupt cache rejected.");
  }
  private static void Require(bool okay, string reason) { if (!okay) throw new InvalidOperationException(reason); }
  private sealed class FixtureClock : IWallpaperAutoRenderClock
  { public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UtcNow; public void Advance() => UtcNow += TimeSpan.FromSeconds(32);
    public Task DelayAsync(TimeSpan delay, CancellationToken token) => Task.Delay(delay, token); }
  private sealed class FixtureHost : IWallpaperHost
  {
    internal string? Path { get; private set; } internal WallpaperKind Kind { get; private set; }
    public bool IsActive => Path is not null; public bool IsPaused => false; public int RevealPercent => 30;
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> clients, CancellationToken token, WallpaperPresentation? presentation = null)
    { token.ThrowIfCancellationRequested(); Path = path; Kind = kind; return Task.CompletedTask; }
    public void Pause() { } public void Resume() { } public void Remove() { } public void SetReveal(int percent) { } public void Dispose() { }
  }
}
