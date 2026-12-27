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
    Task<ProcessResult> Execute(string ignored, IReadOnlyList<string> arguments, CancellationToken token)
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
    }
    using var service = new DreamSkinService(runtime, Execute, host, native, () => true,
      (_, token) => { token.ThrowIfCancellationRequested(); return Task.FromResult(still); }, () => false);
    var prepared = await service.PrepareWallpaperEngineImportAsync(scene, CancellationToken.None);
    Require(prepared.Path == scene.MediaPath && !RenderedSceneFiles.HasReference(prepared.WallpaperEngineReference), "Offline scene import promoted the Workshop cover to an original PNG.");
    var coverPreview = await service.GetPreviewWallpaperAsync(prepared);
    Require(coverPreview.Path == scenePath && WallpaperEngineReferenceCatalog.GetPreviewPath(coverPreview) == cover, "The pending cover lost its preview-only identity.");
    try { await service.ApplySelectionAsync(prepared, WallpaperPresentation.Default); throw new IOException("Auto applied a small cover."); }
    catch (InvalidOperationException error) when (error.Message.Contains("完整场景尚未生成")) { }
    Require(host.Calls == 0 && commands.Count == 0, "Offline automatic scene selection touched an official client.");
    report.Add("PASS offline validated package imports without launching WE, Workshop cover stays preview-only in automatic mode");

    service.AllowTemporarySceneCover = true;
    try { await service.ApplySelectionAsync(prepared, WallpaperPresentation.Default); throw new IOException("Blank cover reached host."); }
    catch (WallpaperItemException error) when (error.Message.Contains("空白")) { }
    File.Delete(cover);
    new WallpaperCaptureFrame(32, 32, Enumerable.Repeat((byte)155, 32 * 32 * 4).ToArray()).SavePng(cover);
    try { await service.ApplySelectionAsync(prepared, WallpaperPresentation.Default with { MediaMode = WallpaperMediaMode.Motion });
      throw new IOException("Motion silently used a temporary cover."); }
    catch (WallpaperItemException error) when (error.Message.Contains("动态视频尚未生成")) { }
    service.AllowTemporarySceneCover = false;
    Require(host.Calls == 0 && commands.Count == 0, "Rejected media reached host.");

    var temporaryPng = Path.Combine(cache, "input.png");
    new WallpaperCaptureFrame(width, height, Enumerable.Repeat((byte)255, width * height * 4).ToArray()).SavePng(temporaryPng);
    var pngHash = Hash(temporaryPng); var png = Path.Combine(cache, pngHash + ".png"); File.Move(temporaryPng, png);
    still = new WallpaperRenderedScene(png, width, height, pngHash);
    const int videoWidth = 3840, videoHeight = 2160, seconds = 5;
    var original = Path.Combine(root, "codec.mp4");
    var pixels = new byte[videoWidth * videoHeight * 4];
    for (var o = 0; o < pixels.Length; o += 4)
    { pixels[o + (o < pixels.Length / 2 ? 2 : 0)] = 220; pixels[o + 3] = 255; }
    WallpaperVideoEncoder.EncodeFixture(original, videoWidth, videoHeight, Enumerable.Repeat(pixels, seconds * 30).ToArray());
    var videoHash = Hash(original); var movie = Path.Combine(cache, videoHash + ".mp4"); File.Move(original, movie);
    await CheckOfflineUpgrade(runtime, Execute, scene, root, still, movie, videoHash, report);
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

    var clock = new ManagerA14PlaylistSelfTest.FixtureClock();
    model.PlaylistClock = clock;
    model.PreviewPlaybackGroupId = WallpaperLibraryState.AllGroupId;
    await model.ReloadLibraryAsync(); await model.PlaylistListingReady;
    model.SelectedWallpaper = model.Wallpapers.Single(c => c.Item.Path == scenePath);
    model.PlaylistMode = PlaylistMode.Shuffle;
    model.MediaMode = WallpaperMediaMode.Auto;
    model.Brightness = 13;
    Require(model.CommitPlaylistInterval("30") && model.CanApplyPreview, "Missing scene in video recovery group.");
    host.RejectVideo = true;
    await model.ApplyPreviewAsync();
    Require(host.Path == png && service.ActiveSelection?.Path == scenePath && model.PlaylistRunning &&
      host.Presentation.MediaMode == WallpaperMediaMode.Auto && host.Presentation.Brightness == 13 &&
      profiles.Load()[scenePath] == host.Presentation && model.ApplyStatusText.Contains("静态图"),
      "Auto did not keep the selected scene, original parameters and validated PNG on decoder failure.");
    model.StopPlaylist();
    model.MediaMode = WallpaperMediaMode.Motion;
    await model.ApplyPreviewAsync();
    Require(!model.PlaylistRunning && host.Path == png && model.ApplyState == WallpaperApplyState.Failed &&
      profiles.Load()[scenePath].MediaMode == WallpaperMediaMode.Auto, "Explicit video silently switched to a still or changed the profile.");
    model.MediaMode = WallpaperMediaMode.Auto;
    host.RejectVideo = false;
    await model.ApplyPreviewAsync();
    Require(host.Path == movie && model.PlaylistRunning, "A successful retry did not return to video.");
    clock.Advance(8); await model.TickPlaylistAsync();
    model.Brightness = -19;
    host.InterruptVideo();
    model.RefreshStatus(); model.RefreshStatus();
    await model.TickPlaylistAsync();
    Require(host.Path == png && !host.IsPaused && model.PlaylistRunning && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(22) &&
      host.Presentation.Brightness == 13 && model.Brightness == -19 && service.ActiveSelection?.Path == scenePath,
      "Late decoder failure lost the active scene, remaining time or unsaved preview.");
    clock.Advance(22); await model.TickPlaylistAsync();
    Require(model.PlaylistRunning && service.ActiveSelection?.Path == copied, "The next shuffle member did not follow the still fallback.");
    model.StopPlaylist();
    report.Add("PASS 4K scene startup and delayed failures keep same PNG, Auto parameters and time; Motion is strict; shuffle advances");

    File.Move(scenePath, Path.Combine(root, "offline.pkg"));
    foreach (var mode in new[] { WallpaperMediaMode.Motion, WallpaperMediaMode.Auto, WallpaperMediaMode.Still })
    {
      var preview = await service.GetPreviewWallpaperAsync(row.Item, mode: mode);
      var expected = mode == WallpaperMediaMode.Still ? png : movie;
      await service.ApplySelectionAsync(row.Item, WallpaperPresentation.Default with { MediaMode = mode });
      Require(preview.Path == expected && host.Path == expected, "Saved source unavailable / WE closed: media selection did not reach preview and host.");
    }
    report.Add("PASS closed engine and missing source: manual/playlist common Apply resolver and preview select verified full movie or original static PNG");
    await CheckStillFrames(service, host, cache, row.Item, root, report);
    await model.StopAutoRenderAsync();
  }

  private static async Task CheckOfflineUpgrade(RuntimeProvisioner runtime,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> execute, WallpaperEngineItem scene,
    string root, WallpaperRenderedScene original, string movie, string videoHash, List<string> report)
  {
    foreach (var variant in new[] { "auto", "still", "decoder-failed", "different-card" })
    {
      var native = Path.Combine(root, "upgrade-" + variant);
      var cache = Path.Combine(native, "scene-renders");
      Directory.CreateDirectory(cache);
      var moviePath = Path.Combine(cache, Path.GetFileName(movie));
      var still = original with { Path = Path.Combine(cache, Path.GetFileName(original.Path)) };
      var host = new TestHost { RejectVideo = variant == "decoder-failed" };
      var store = new SettingsStore(Path.Combine(native, "settings.json"));
      store.Save(new AppSettings { LibraryPath = Path.Combine(native, "library") });
      using var service = new DreamSkinService(runtime, execute, host, native, () => true,
        (_, _) => Task.FromResult<WallpaperRenderedScene?>(still), () => false);
      using var model = new ManagerViewModel(service, store, enableStartupIntegration: false);
      await model.InitializeAsync();
      if (variant != "still") model.AllowTemporarySceneCover = true;
      Require(store.Load().AllowTemporarySceneCover == (variant != "still"), "Temporary cover preference failed to persist.");
      await model.CatalogDownloadedWallpapersAsync(new[] { scene });
      var clock = new ManagerA14PlaylistSelfTest.FixtureClock();
      model.PlaylistClock = clock;
      model.PreviewPlaybackGroupId = WallpaperLibraryState.AllGroupId;
      await model.ReloadLibraryAsync(); await model.PlaylistListingReady;
      model.SelectedWallpaper = model.Wallpapers.Single(card => card.Item.Path == scene.MediaPath);
      model.PlaylistMode = PlaylistMode.Shuffle;
      model.MediaMode = variant == "still" ? WallpaperMediaMode.Still : WallpaperMediaMode.Auto;
      model.Brightness = 13;
      Require(model.CommitPlaylistInterval("30") && model.CanApplyPreview, "No offline selection.");
      await model.ApplyPreviewAsync();
      Require(host.Kind == WallpaperKind.Image && service.UsesTemporaryCover && model.PlaylistRunning &&
        model.WallpaperStatus.Contains("临时封面") && !RenderedSceneFiles.HasReference(store.Load().WallpaperEngineImports.Single()),
        "Offline fallback missing or promoted to a full image: " + variant + " " + model.ApplyStatusText);
      clock.Advance(8); await model.TickPlaylistAsync();
      model.Brightness = -19;
      File.Copy(original.Path, still.Path); File.Copy(movie, moviePath);
      var image = new WallpaperAutoRenderArtifact(still.Path, new FileInfo(still.Path).Length, still.Sha256);
      var video = new WallpaperAutoRenderArtifact(moviePath, new FileInfo(moviePath).Length, videoHash);
      if (variant == "different-card")
      {
        var other = new WallpaperItem(still.Path, "other", ".png", WallpaperKind.Image, image.Length, DateTime.Now,
          WallpaperSource.RenderedScene, RenderedSceneFiles.Attach(new(), still));
        await service.ApplySelectionAsync(other, WallpaperPresentation.Default);
        var generation = host.Calls;
        await model.QueueGeneratedSceneSyncAsync(scene, new(new[] { image, video }));
        Require(host.Calls == generation && service.ActiveSelection?.Path == other.Path, "A late receipt stole the current card.");
      }
      else
      {
        if (variant == "auto")
        {
          await model.QueueGeneratedSceneSyncAsync(scene, new(new[] { image }));
          Require(!service.UsesTemporaryCover && host.Path == still.Path, "First complete image did not replace the cover.");
        }
        var result = new WallpaperAutoRenderResult(new[] { image, video });
        await model.QueueGeneratedSceneSyncAsync(scene, result);
        var calls = host.Calls;
        await model.QueueGeneratedSceneSyncAsync(scene, result);
        Require(host.Calls == calls && !service.UsesTemporaryCover && host.Path == (variant == "auto" ? moviePath : still.Path) &&
          service.ActiveSelection?.Path == scene.MediaPath && model.PlaylistRunning &&
          model.ActivePlaylistRemaining == TimeSpan.FromSeconds(22) && host.Presentation.Brightness == 13 &&
          model.Brightness == -19 && model.Wallpapers.Count == 1,
          $"Upgrade lost mode, draft, timer, or card: {variant}, calls={host.Calls}, status={model.ApplyStatusText}");
      }
      await model.StopAutoRenderAsync();
    }
    report.Add("PASS A35 offline opt-in, strict Motion, blank rejection, still-only, PNG then 4K, decoder fallback, duplicate and stale receipts, timer and draft");
  }

  private static async Task CheckStillFrames(DreamSkinService service, TestHost host, string cache, WallpaperItem scene,
    string root, List<string> report)
  {
    const int w = 320, h = 180;
    var empty = new byte[w * h * 4];
    var color = new byte[empty.Length];
    for (int i = 0; i < empty.Length; i += 4)
    {
      color[i + 3] = empty[i + 3] = 255;
      color[i < empty.Length / 2 ? i + 2 : i] = 186;
    }
    var video = Path.Combine(root, "lead-in.mp4");
    // A center-only sample is black too. The first later visible frame must keep the full source size.
    WallpaperVideoEncoder.EncodeFixture(video, w, h,
      Enumerable.Range(0, 60).Select(i => i >= 42 ? color : empty).ToArray());
    var best = WallpaperVideoEncoder.ReadStillFrame(video, default);
    Require(!WallpaperStill.Blank(best) && best.Width == w && best.Height == h &&
      best.BgraPixels[2] > 128 && best.BgraPixels[^4] > 128, "A video with a long black lead-in lost its full visible still.");
    await CheckPreservedVideo(service, host, root, video, report);
    var blackVideo = Path.Combine(root, "black.mp4");
    WallpaperVideoEncoder.EncodeFixture(blackVideo, w, h, Enumerable.Repeat(empty, 6).ToArray());
    Require(WallpaperStill.Blank(WallpaperVideoEncoder.ReadStillFrame(blackVideo, default)), "A valid all-black clip was rejected.");
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    try { WallpaperVideoEncoder.ReadStillFrame(video, canceled.Token); throw new InvalidOperationException("Ignored cancellation."); }
    catch (OperationCanceledException) { }
    var digest = Hash(video);
    var recording = Path.Combine(cache, digest + ".mp4");
    File.Move(video, recording);
    WallpaperItem Pair(byte[] pixels)
    {
      var temp = Path.Combine(root, "still.png");
      new WallpaperCaptureFrame(w, h, pixels).SavePng(temp);
      var hash = Hash(temp); var path = Path.Combine(cache, hash + ".png");
      File.Move(temp, path);
      var source = RenderedSceneFiles.Attach(scene.WallpaperEngineReference!, new(path, w, h, hash));
      source.RenderedVideoPath = recording; source.RenderedVideoSha256 = digest;
      return scene with { WallpaperEngineReference = source };
    }
    using var thumbs = new WallpaperThumbnailCache(recover: (item, token) =>
      service.GetPreviewWallpaperAsync(item, token, WallpaperMediaMode.Still));
    var still = WallpaperPresentation.Default with { MediaMode = WallpaperMediaMode.Still };
    foreach (var values in new[] { empty, new byte[empty.Length] })
    {
      var pair = Pair(values);
      var source = WallpaperThumbnailSource.Read(pair);
      var thumb = await thumbs.GetAsync(source, default);
      var preview = await service.GetPreviewWallpaperAsync(pair, mode: WallpaperMediaMode.Still);
      await service.ApplySelectionAsync(pair, still);
      Require(thumb != null && !WallpaperStill.Blank(thumb, default) &&
        host.Path == preview.Path && host.Kind == WallpaperKind.Image && preview.Path != source.Path &&
        !WallpaperStill.Blank(RenderedSceneFiles.Read(preview.WallpaperEngineReference!), default) &&
        Hash(source.Path) == source.ContentIdentity, "Blank PNG recovery, cache preservation or preview/apply parity failed.");
    }
    var night = (byte[])empty.Clone();
    night[^4] = 24;
    var dark = Pair(night);
    var correct = dark.WallpaperEngineReference!.RenderedImagePath!;
    Require((await service.GetPreviewWallpaperAsync(dark, mode: WallpaperMediaMode.Still)).Path == correct,
      "Valid dark artwork was replaced by a movie.");
    File.WriteAllBytes(correct, new byte[] { 1, 2, 3, 4 });
    var repaired = await service.GetPreviewWallpaperAsync(dark, mode: WallpaperMediaMode.Still);
    Require(repaired.Kind == WallpaperKind.Image && repaired.Path != correct &&
      !WallpaperStill.Blank(RenderedSceneFiles.Read(repaired.WallpaperEngineReference!), default),
      "A damaged cache hid a verified recording.");
    report.Add("PASS black intro, opaque and transparent posters, damaged PNG, legitimate night scene, all-black clip, cancellation and grid/preview/apply parity");
  }

  private static async Task CheckPreservedVideo(DreamSkinService service, TestHost host, string root, string fixture, List<string> report)
  {
    var workshop = Path.Combine(root, "steamapps", "workshop", "content", "431960");
    var project = Directory.CreateDirectory(Path.Combine(workshop, "9333")).FullName;
    var manifest = Path.Combine(project, "project.json");
    void Declare(string file) => File.WriteAllText(manifest, JsonSerializer.Serialize(new { type = "video", file }));
    Declare("movie.mp4");
    var original = Path.Combine(project, "movie.mp4");
    File.Copy(fixture, original);
    var entry = new WallpaperEngineItem("9333", "test", workshop, project, "movie.mp4", original,
      WallpaperKind.Video, new FileInfo(original).Length);
    var copy = await WallpaperOriginalVideoStore.PreserveAsync(entry, Path.Combine(root, "native", "source-videos"), default);
    var card = WorkshopMediaFiles.AsLibraryItem(entry);
    card.WallpaperEngineReference!.RenderedVideoPath = copy.Path;
    card.WallpaperEngineReference.RenderedVideoSha256 = copy.Sha256;
    var previous = service.IsTrustedVideoWorkshop;
    var trusted = true;
    service.IsTrustedVideoWorkshop = path => trusted && path == workshop;

    async Task<WallpaperItem> Expect(WallpaperItem source, WallpaperMediaMode mode, string? path, WallpaperKind kind)
    {
      var preview = await service.GetPreviewWallpaperAsync(source, mode: mode);
      await service.ApplySelectionAsync(source, WallpaperPresentation.Default with { MediaMode = mode });
      Require(preview.Kind == kind && (path == null || preview.Path == path) && host.Kind == kind && host.Path == preview.Path,
        "Preserved movie preview and application must agree on a verified source.");
      return preview;
    }
    async Task Reject(WallpaperItem source, WallpaperMediaMode mode = WallpaperMediaMode.Motion)
    {
      var calls = host.Calls;
      try { await service.GetPreviewWallpaperAsync(source, mode: mode); throw new IOException("Unsafe movie preview accepted."); }
      catch (WallpaperVideoException) { }
      try { await service.ApplySelectionAsync(source, WallpaperPresentation.Default with { MediaMode = mode }); throw new IOException("Unsafe movie applied."); }
      catch (WallpaperVideoException) { }
      Require(host.Calls == calls, "An invalid video reached the host.");
    }
    try
    {
      await Expect(card, WallpaperMediaMode.Auto, copy.Path, WallpaperKind.Video);
      var damaged = File.ReadAllBytes(original);
      damaged[damaged.Length / 2] ^= 1;
      File.WriteAllBytes(copy.Path, damaged);
      var recovered = await Expect(card, WallpaperMediaMode.Motion, original, WallpaperKind.Video);
      Require(recovered.OriginalStream != null && Hash(original) == copy.Sha256 && Hash(copy.Path) != copy.Sha256,
        "Recovery bypassed the source lease or wrote to the original/copy.");
      var poster = await Expect(card, WallpaperMediaMode.Still, null, WallpaperKind.Image);
      File.Delete(copy.Path);
      await Expect(card, WallpaperMediaMode.Auto, original, WallpaperKind.Video);
      trusted = false;
      await Reject(card);
      trusted = true;
      Declare("../movie.mp4"); await Reject(card);
      File.Copy(original, Path.Combine(project, "different.mp4"));
      Declare("different.mp4"); await Reject(card);
      Declare("movie.mp4");
      File.WriteAllBytes(original, damaged);
      try { using var lease = recovered.OriginalStream!.OpenRead(); throw new IOException("Replaced movie was accepted at decode time."); }
      catch (InvalidDataException) { }
      await Reject(card, WallpaperMediaMode.Auto);
      await Reject(card, WallpaperMediaMode.Still);
      File.Delete(original);
      await Reject(card);
      var withCover = card with { WallpaperEngineReference = poster.WallpaperEngineReference };
      await Expect(withCover, WallpaperMediaMode.Auto, poster.Path, WallpaperKind.Image);
      await Reject(withCover);
      report.Add("PASS verified copy, corrupt/missing copy recovery, stale bytes, path change, untrusted root, missing original, verified Auto cover, strict Motion and host isolation");
    }
    finally { service.IsTrustedVideoWorkshop = previous; }
  }

  private static string Hash(string path)
  { using var data = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(); }
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
  private sealed class TestHost : IWallpaperHost
  {
    public int Calls { get; private set; }
    public string? Path { get; private set; }
    public WallpaperKind Kind { get; private set; }
    public bool RejectVideo { get; set; }
    public WallpaperVideoFailure? VideoFailure { get; private set; }
    public long ActiveGeneration => Calls;
    public bool IsActive => Calls > 0 && !IsPaused;
    public bool IsPaused => VideoFailure is not null;
    public WallpaperPresentation Presentation { get; private set; } = WallpaperPresentation.Default;
    internal void InterruptVideo() => VideoFailure = new(ActiveGeneration, true);
    public Task ApplyOriginalAsync(WorkshopOriginalStream source, IReadOnlyCollection<string> clients, CancellationToken token,
      WallpaperPresentation? presentation)
    { using var lease = source.OpenRead(token); return ApplyAsync(source.MediaPath, WallpaperKind.Video, clients, token, presentation); }
    public int RevealPercent => 35;
    public Task ApplyAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> clients, CancellationToken token, WallpaperPresentation? presentation = null)
    {
      token.ThrowIfCancellationRequested();
      if (RejectVideo && kind == WallpaperKind.Video) throw new WallpaperVideoException("fixture decoder timeout");
      VideoFailure = null; Presentation = presentation ?? WallpaperPresentation.Default;
      Path = mediaPath; Kind = kind; Calls++; return Task.CompletedTask;
    }
    public void SetReveal(int percent) { }
    public void Pause() { }
    public void Resume() { }
    public void Remove() { }
    public void Dispose() { }
  }
}
