using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Exercise the normal managed render queue with an offline private project
// and a previously validated, private 4K recording. No browser or WE is started.
internal static class ManagerA14WebRecordingSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "a14-web-recording-" + Guid.NewGuid().ToString("N"));
    var context = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
    var report = new List<string>();
    try { CheckAsync(runtime, root, report).GetAwaiter().GetResult(); }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(context);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a14-web-recording-self-test.log"), report);
      if (Directory.Exists(root) && Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
          Path.GetFileName(root).StartsWith("a14-web-recording-", StringComparison.Ordinal))
      { SettingsStore.EnsureNoReparsePoints(root); Directory.Delete(root, true); }
    }
  }

  private static async Task CheckAsync(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var steam = Path.Combine(root, "steam"); var workshop = Path.Combine(steam, "steamapps", "workshop", "content", "431960");
    var project = Path.Combine(workshop, "9201"); var native = Path.Combine(root, "native"); var cache = Path.Combine(native, "scene-renders");
    Directory.CreateDirectory(project); Directory.CreateDirectory(cache);
    var path = Path.Combine(project, "project.json"); var source = Path.Combine(project, "index.html");
    var dependency = Path.Combine(project, "local.js"); var cover = Path.Combine(project, "preview.gif");
    void Descriptor(string type, string file) => File.WriteAllText(path, JsonSerializer.Serialize(new { type, file, title = "测试网页", preview = "preview.gif" }));
    Descriptor("web", "index.html"); File.WriteAllText(source, "<canvas></canvas>"); File.WriteAllText(dependency, "let n=1;");
    var gif = new GifBitmapEncoder();
    foreach (var color in new byte[] { 30, 200 })
    {
      var pixels = new byte[64 * 28 * 4];
      for (var offset = 0; offset < pixels.Length; offset += 4) { pixels[offset + 2] = color; pixels[offset + 3] = 255; }
      gif.Frames.Add(BitmapFrame.Create(BitmapSource.Create(64, 28, 96, 96, PixelFormats.Bgra32, null, pixels, 64 * 4)));
    }
    using (var output = File.Create(cover)) gif.Save(output);
    Require(WorkshopProjectedCover.TryRead(workshop, "9201", out var row), "Fixture metadata rejected.");
    var item = row.Item; var fingerprint = WallpaperAutoRenderMonitor.ReadSourceFingerprint(item);
    var mtime = File.GetLastWriteTimeUtc(dependency);
    File.WriteAllText(dependency, "let n=2;"); File.SetLastWriteTimeUtc(dependency, mtime);
    Require(fingerprint != WallpaperAutoRenderMonitor.ReadSourceFingerprint(item), "Changed JS bytes with the same file length/time reused a Web source fingerprint.");
    File.WriteAllText(dependency, "let n=1;"); File.SetLastWriteTimeUtc(dependency, mtime);
    var renderer = new WallpaperSceneRenderer(cache, () => false);
    foreach (var invalid in new[] { ("application", "index.html"), ("web", "../index.html"), ("web", "thing.exe"), ("web", "NUL.html") })
    {
      Descriptor(invalid.Item1, invalid.Item2);
      try { await renderer.RenderWebVideoAsync(path, 1, CancellationToken.None); throw new InvalidOperationException("Unsafe source accepted."); }
      catch (InvalidDataException) { }
    }
    Descriptor("web", "index.html");
    try { await renderer.RenderWebVideoAsync(path, 1, CancellationToken.None); throw new InvalidOperationException("Closed engine was started."); }
    catch (WallpaperEngineNotRunningException) { }
    report.Add("PASS HTML source bounds and exact type, no executable projects, closed engine, same-size/mtime JS content changes detected");

    const int seconds = 1, width = 3840, height = 2160;
    var staging = Path.Combine(root, "private.mp4");
    WallpaperVideoEncoder.EncodeFixture(staging, width, height, Enumerable.Repeat(new byte[width * height * 4], seconds * 30).ToArray());
    var sha = Hash(staging); var clip = Path.Combine(cache, sha + ".mp4"); File.Move(staging, clip);
    fingerprint = WallpaperAutoRenderMonitor.ReadSourceFingerprint(item);
    File.WriteAllText(Path.Combine(cache, WallpaperSceneRenderer.VideoSourceKey(path, seconds) + ".video.json"), JsonSerializer.Serialize(new {
      Schema=1, SourcePath=path, SourceFingerprint=fingerprint, PackageSha256=WallpaperSceneRenderer.WebContentHash(project, CancellationToken.None), ProjectSha256=Hash(path),
      SourceWidth=width, SourceHeight=height, Width=width, Height=height, Seconds=seconds, Fps=30, WallpaperVideoEncoder.Bitrate, Format=WallpaperVideoEncoder.FormatVersion, VideoSha256=sha }));
    using var service = new DreamSkinService(runtime, (_, _, _) => throw new InvalidOperationException("Unexpected native command."), new Host(), native,
      () => false, engineRunningProbe: () => false, steamLibraries: () => new[] { steam });
    var result = await service.GenerateWallpaperMediaAsync(new(item, fingerprint, true, seconds), new DirectProgress(), CancellationToken.None);
    var image = result.Artifacts.Single(artifact => artifact.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
    var full = await service.ReadGeneratedWebCoverAsync(image, CancellationToken.None);
    Require(full.PixelWidth == 64 && full.PixelHeight == 28 && result.Artifacts.Single(a => a.Path.EndsWith(".mp4")).Path == clip,
      "The original cover was replaced by a video screenshot.");
    using (var input = File.OpenRead(full.Path))
    {
      var first = new PngBitmapDecoder(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
      var rgba = new FormatConvertedBitmap(first, PixelFormats.Bgra32, null, 0);
      var pixels = new byte[64 * 28 * 4]; rgba.CopyPixels(pixels, 64*4, 0);
      Require(pixels[2] <= 70 && pixels[3] == 255, "Static cover was not the first frame of the animated GIF.");
    }
    var card = row.AsLibraryItem(); var sourceRef = RenderedSceneFiles.Attach(card.WallpaperEngineReference!, full);
    sourceRef.RenderedVideoPath=clip; sourceRef.RenderedVideoSha256=sha;
    File.Move(path, Path.Combine(root, "offline-project.json"));
    var retained = WallpaperEngineReferenceCatalog.ResolveAndPrune(new List<WallpaperEngineReference>{sourceRef},null,out _,()=>Array.Empty<string>(),native).Single();
    Require((await service.GetPreviewWallpaperAsync(retained,mode:WallpaperMediaMode.Still)).Path == full.Path &&
      (await service.GetPreviewWallpaperAsync(retained,mode:WallpaperMediaMode.Auto)).Path == clip &&
      (await service.GetPreviewWallpaperAsync(retained,mode:WallpaperMediaMode.Motion)).Path == clip,
      "Disconnected project lost its saved cover, video or stable source identity.");
    File.Move(Path.Combine(root, "offline-project.json"), path);
    report.Add("PASS save first original GIF frame as checksum-verified PNG, cached signed-source 4K video, single-card Auto/Still/Motion when disconnected");

    var options = new WallpaperAutoRenderOptions(AutoCatalog:false);
    Require(options.RecordWebWallpapers && new AppSettings().RecordWebWallpapers, "Web recording is not enabled by default.");
    var clock = new Clock(); var requests = 0; var running = false;
    await using var monitor = new WallpaperAutoRenderMonitor(native, _ => Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(new[] { item }),
      (request, _, _) => { requests++; Require(request.Item.ProjectType == WorkshopProjectType.Web, "Non-Web project sent to recorder."); return Task.FromResult(result); },
      options with { RecordWebWallpapers=false }, clock, engineRunning:()=>running);
    await monitor.PollOnceAsync(); clock.Advance(); await monitor.PollOnceAsync();
    Require(requests == 0, "Disabling Web recording created a recording.");
    monitor.UpdateOptions(options); await monitor.PollOnceAsync(); clock.Advance(); await monitor.PollOnceAsync();
    Require(requests == 0, "Closed WE started a Web recording.");
    running = true; monitor.SetPaused(true); await monitor.PollOnceAsync();
    Require(requests == 0, "Paused generation created web media.");
    monitor.SetPaused(false); await monitor.PollOnceAsync(); await monitor.PollOnceAsync();
    Require(requests == 1 && monitor.Snapshot.CompletedCount == 1, "No durable serial Web job, or unchanged Web project processed twice with auto-group off.");
    monitor.UpdateOptions(options with {RecordWebWallpapers=false}); await monitor.PollOnceAsync();
    Require(requests==1 && File.Exists(clip), "Disabling Web recording removed an existing playable video.");
    report.Add("PASS default-on opt-out, closed-engine waiting, existing global pause, auto-group off still records once and switch-off preserves output");
  }

  private sealed class DirectProgress : IProgress<WallpaperAutoRenderProgress> { public void Report(WallpaperAutoRenderProgress value) { } }
  private sealed class Clock : IWallpaperAutoRenderClock
  { public DateTimeOffset UtcNow {get;private set;} = DateTimeOffset.UtcNow; internal void Advance()=>UtcNow += TimeSpan.FromSeconds(35);
    public Task DelayAsync(TimeSpan delay, CancellationToken token)=>Task.Delay(delay,token); }
  private sealed class Host : IWallpaperHost
  {
    public bool IsActive=>false; public bool IsPaused=>false; public int RevealPercent=>35;
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> executables, CancellationToken token, WallpaperPresentation? presentation=null) =>
      throw new InvalidOperationException("Fixture must not apply to a live client.");
    public void SetReveal(int percent) { } public void Pause() { } public void Resume() { } public void Remove() { } public void Dispose() { }
  }
  private static string Hash(string path) { using var input=File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant(); }
  private static void Require(bool ok,string reason) { if (!ok) throw new InvalidOperationException(reason); }
}
