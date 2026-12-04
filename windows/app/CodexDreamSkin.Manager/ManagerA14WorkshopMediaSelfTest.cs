using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal static class ManagerA14WorkshopMediaSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var temp = Path.GetFullPath(Path.GetTempPath());
    var root = Path.Combine(temp, "codex-a14-workshop-" + Guid.NewGuid().ToString("N"));
    var context = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(null);
    var report = new List<string>();
    try { CheckAsync(runtime, root, report).GetAwaiter().GetResult(); }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(context);
      File.WriteAllLines(Path.Combine(temp, "codex-a14-workshop-media-self-test.log"), report);
      if (Directory.Exists(root) && Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(temp) &&
          Path.GetFileName(root).StartsWith("codex-a14-workshop-", StringComparison.Ordinal))
      { SettingsStore.EnsureNoReparsePoints(root); Directory.Delete(root, true); }
    }
  }

  private static async Task CheckAsync(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var workshop = Path.Combine(root, "steamapps", "workshop", "content", "431960");
    var project = Path.Combine(workshop, "9111");
    var native = Path.Combine(root, "native"); var cache = Path.Combine(native, "scene-renders");
    var library = Path.Combine(root, "library");
    Directory.CreateDirectory(project); Directory.CreateDirectory(cache); Directory.CreateDirectory(library);
    var scenePath = Path.Combine(project, "scene.pkg"); var descriptor = Path.Combine(project, "project.json");
    const int width = 640, height = 360;
    var sceneJson = JsonSerializer.SerializeToUtf8Bytes(new { general = new { orthogonalprojection = new { width, height } } });
    using (var output = File.Create(scenePath)) using (var writer = new BinaryWriter(output, Encoding.UTF8))
    { writer.Write(8); writer.Write("PKGV0023"u8); writer.Write(1); writer.Write(10); writer.Write("scene.json"u8); writer.Write(0); writer.Write(sceneJson.Length); writer.Write(sceneJson); }
    File.WriteAllText(descriptor, JsonSerializer.Serialize(new { type = "scene", file = "scene.json" }));
    var cover = Path.Combine(project, "preview.png"); new WallpaperCaptureFrame(32, 32, new byte[32 * 32 * 4]).SavePng(cover);
    var scene = new WallpaperEngineItem("9111", "山间雪景", workshop, project, "scene.pkg", scenePath, WallpaperKind.Scene, new FileInfo(scenePath).Length);
    var host = new TestHost(); var scans = 0;
    var store = new SettingsStore(Path.Combine(root, "settings.json"));
    var settings = new AppSettings { LibraryPath = library };
    store.Save(settings);
    WallpaperRenderedScene? still = null;
    var commands = new List<string>();
    using var service = new DreamSkinService(runtime, (_, arguments, token) =>
    {
      token.ThrowIfCancellationRequested();
      string Arg(string name) => arguments[arguments.ToList().IndexOf(name) + 1];
      var action = Arg("-Action"); commands.Add(action);
      object response = action switch
      {
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fixture", "ChatGPT.exe") } },
        "Pause" => new { paused = true },
        "SetWallpaper" or "UseWallpaperEngine" => new { themeId = "private-a14-movie", name = "私有影片", mediaType = "video", mediaPath = Arg("-Path") },
        _ => throw new InvalidOperationException("Unexpected call " + action),
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(response), ""));
    }, host, native, () => true, (_, token) => { token.ThrowIfCancellationRequested(); return Task.FromResult(still); }, () => false);
    var prepared = await service.PrepareWallpaperEngineImportAsync(scene, CancellationToken.None);
    Require(prepared.Path == scene.MediaPath && !RenderedSceneFiles.HasReference(prepared.WallpaperEngineReference), "Offline scene import promoted the Workshop cover to an original PNG.");
    var coverPreview = await service.GetPreviewWallpaperAsync(prepared);
    Require(coverPreview.Path == scenePath && WallpaperEngineReferenceCatalog.GetPreviewPath(coverPreview) == cover, "The pending cover lost its preview-only identity.");
    try { await service.ApplySelectionAsync(prepared, WallpaperPresentation.Default); throw new IOException("Auto applied a small cover."); }
    catch (InvalidOperationException error) when (error.Message.Contains("完整场景尚未生成")) { }
    Require(host.Calls == 0 && commands.Count == 0, "Offline automatic scene selection touched an official client.");
    report.Add("PASS offline validated package imports without launching WE, Workshop cover stays preview-only in automatic mode");

    var temporaryPng = Path.Combine(cache, "input.png");
    new WallpaperCaptureFrame(width, height, new byte[width * height * 4]).SavePng(temporaryPng);
    var pngHash = Hash(temporaryPng); var png = Path.Combine(cache, pngHash + ".png"); File.Move(temporaryPng, png);
    still = new WallpaperRenderedScene(png, width, height, pngHash);
    const int videoWidth = 3840, videoHeight = 2160, seconds = 5;
    var original = Path.Combine(root, "codec.mp4");
    var pixels = new byte[videoWidth * videoHeight * 4];
    for (var o = 0; o < pixels.Length; o += 4)
    { pixels[o + (o < pixels.Length / 2 ? 2 : 0)] = 220; pixels[o + 3] = 255; }
    WallpaperVideoEncoder.EncodeFixture(original, videoWidth, videoHeight, Enumerable.Repeat(pixels, seconds * 30).ToArray());
    var videoHash = Hash(original); var movie = Path.Combine(cache, videoHash + ".mp4"); File.Move(original, movie);
    File.WriteAllText(Path.Combine(cache, WallpaperSceneRenderer.VideoSourceKey(scenePath, seconds) + ".video.json"),
      JsonSerializer.Serialize(new { Schema = 1, SourcePath = scenePath, PackageSha256 = Hash(scenePath), ProjectSha256 = Hash(descriptor),
        SourceWidth = width, SourceHeight = height, Width = videoWidth, Height = videoHeight, Seconds = seconds, Fps = 30,
        WallpaperVideoEncoder.Bitrate, Format = WallpaperVideoEncoder.FormatVersion, VideoSha256 = videoHash }));
    var copied = Path.Combine(root, "unrelated.mp4"); File.Copy(movie, copied);
    var videoProject = Path.Combine(workshop, "9222"); Directory.CreateDirectory(videoProject);
    var videoSource = Path.Combine(videoProject, "original.mp4"); File.Copy(movie, videoSource);
    File.WriteAllText(Path.Combine(videoProject, "project.json"), JsonSerializer.Serialize(new { type = "video", file = "original.mp4" }));
    var video = new WallpaperEngineItem("9222", "原视频", workshop, videoProject, "original.mp4", videoSource, WallpaperKind.Video, new FileInfo(videoSource).Length);
    settings.LocalWallpaperPaths.AddRange(new[] { movie, copied });
    settings.LocalWallpaperNames[movie] = scene.Name + " · 4K 视频"; settings.FavoriteWallpaperKeys.Add(movie);
    var existingGroup = WallpaperLibraryState.CreateGroup(settings, "个人收藏");
    existingGroup.WallpaperKeys.Add(movie);
    settings.GroupPlaylists[existingGroup.Id] = new WallpaperGroupPlaylist
      { Members = new() { movie }, Durations = new() { [movie] = 75 } };
    store.Save(settings);
    var profiles = new WallpaperPresentationProfiles(Path.Combine(native, "wallpaper-presentations.json"));
    var migration = profiles.Load(); migration[movie] = WallpaperPresentation.Default with { ZoomPercent = 127 }; profiles.Save(migration);
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false, loadLibrary: (directory, query, token) =>
    { scans++; return new WallpaperCatalog().LoadAsync(directory, query, token); });
    await model.InitializeAsync();
    var result = new WallpaperAutoRenderResult(new[] {
      new WallpaperAutoRenderArtifact(png, new FileInfo(png).Length, pngHash),
      new WallpaperAutoRenderArtifact(movie, new FileInfo(movie).Length, videoHash) });
    await model.QueueGeneratedSceneSyncAsync(scene, result); // completion before auto-catalog membership
    await model.CatalogDownloadedWallpapersAsync(new[] { scene });
    await model.RetryGeneratedSceneSyncAsync(); await model.ThumbnailsReady;
    var row = model.Wallpapers.Single(card => card.Item.Path == scenePath);
    var after = store.Load();
    Require(row.Item.WallpaperEngineReference?.RenderedVideoPath == movie && row.Item.WallpaperEngineReference.RenderedImagePath == png &&
      after.LibraryGroups.Single(group => group.Name == "Wallpaper Engine").WallpaperKeys.Contains(scenePath), "Early media completion and catalog arrival did not converge on both variants.");
    var reread = new WallpaperPresentationProfiles(Path.Combine(native, "wallpaper-presentations.json")).Load();
    var playlist = after.GroupPlaylists[existingGroup.Id];
    Require(playlist.Members?.SequenceEqual(new[] { scenePath }) == true && playlist.Durations?.Count == 1 &&
      playlist.Durations[scenePath] == 75, "Unifying a legacy movie lost its playlist selection or time override.");
    Require(after.LocalWallpaperPaths.SequenceEqual(new[] { copied }) && after.LibraryGroups.Single(group => group.Id == existingGroup.Id).WallpaperKeys.Contains(scenePath) &&
      after.FavoriteWallpaperKeys.Contains(scenePath) && reread[scenePath].ZoomPercent == 127 && reread[scenePath].MediaMode == WallpaperMediaMode.Motion &&
      reread.ContainsKey(movie), "Verified A13 movie migration lost favorite/group/profile or hid an unrelated copy.");
    var baseline = scans;
    await model.QueueGeneratedSceneSyncAsync(scene, result);
    Require(scans == baseline && ReferenceEquals(row, model.Wallpapers.Single(card => card.Item.Path == scenePath)), "Unchanged cache replay reloaded the library.");
    report.Add("PASS A13 verified 4K cache, two outputs on one card, separate old movie merged with groups/favorite/profile, unrelated copy kept, repeated event skips scan");

    var group = model.Groups.Single(g => g.Name == "Wallpaper Engine");
    await model.RenameGroupAsync(group, "工坊");
    model.AutoGroupWallpaperEngine = false; await model.CatalogDownloadedWallpapersAsync(new[] { video });
    Require(store.Load().WallpaperEngineImports.Count == 1, "Auto grouping ignored disabled setting.");
    model.AutoGroupWallpaperEngine = true; await model.CatalogDownloadedWallpapersAsync(new[] { video });
    Require(store.Load().LibraryGroups.Single(g => g.Id == group.Id && g.Name == "工坊").WallpaperKeys.Contains(videoSource), "A renamed group lost ownership of new downloads.");
    var nativeCard = model.Wallpapers.Single(card => card.Item.Path == videoSource);
    var raw = await service.GetPreviewWallpaperAsync(nativeCard.Item, mode: WallpaperMediaMode.Still);
    Require(raw.Kind == WallpaperKind.Image && raw.WallpaperEngineReference?.RenderedWidth == videoWidth &&
      raw.WallpaperEngineReference.RenderedHeight == videoHeight, "A native video still was not decoded at source resolution.");
    await service.ApplySelectionAsync(nativeCard.Item, WallpaperPresentation.Default with { MediaMode = WallpaperMediaMode.Still });
    Require(host.Path == raw.Path && host.Kind == WallpaperKind.Image, "Native video preview and application used different stills.");
    await model.RemoveLibraryItemAsync(nativeCard); await model.CatalogDownloadedWallpapersAsync(new[] { video });
    Require(store.Load().WallpaperEngineImports.Count == 1 && File.Exists(videoSource), "A removed download was revived or deleted.");
    report.Add("PASS opt-out, stable group ID after rename, explicit removal, 4K native video still preview and Apply");

    File.Move(scenePath, Path.Combine(root, "offline.pkg"));
    foreach (var mode in new[] { WallpaperMediaMode.Motion, WallpaperMediaMode.Auto, WallpaperMediaMode.Still })
    {
      var preview = await service.GetPreviewWallpaperAsync(row.Item, mode: mode);
      var expected = mode == WallpaperMediaMode.Still ? png : movie;
      await service.ApplySelectionAsync(row.Item, WallpaperPresentation.Default with { MediaMode = mode });
      Require(preview.Path == expected && host.Path == expected, "Saved source unavailable / WE closed: media selection did not reach preview and host.");
    }
    report.Add("PASS closed engine and missing source: manual/playlist common Apply resolver and preview select verified full movie or original static PNG");
    await model.StopAutoRenderAsync();
  }

  private static string Hash(string path)
  { using var data = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(); }
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
  private sealed class TestHost : IWallpaperHost
  {
    public int Calls { get; private set; }
    public string? Path { get; private set; }
    public WallpaperKind Kind { get; private set; }
    public bool IsActive => Calls > 0;
    public bool IsPaused => false;
    public int RevealPercent => 35;
    public Task ApplyAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> clients, CancellationToken token, WallpaperPresentation? presentation = null)
    { token.ThrowIfCancellationRequested(); Path = mediaPath; Kind = kind; Calls++; return Task.CompletedTask; }
    public void SetReveal(int percent) { }
    public void Pause() { }
    public void Resume() { }
    public void Remove() { }
    public void Dispose() { }
  }
}
