using System.Security.Cryptography;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal static class ManagerA9VideoSelfTest
{
  public static void Run()
  {
    Geometry();
    var root = Path.Combine(AppContext.BaseDirectory, "a9-video-fixture-" + Guid.NewGuid().ToString("N"));
    SettingsStore.EnsureNoReparsePoints(root); Directory.CreateDirectory(root);
    try
    {
      Task.Run(() => Codec(root)).GetAwaiter().GetResult();
      Cancellation(root); FingerprintCache(root);
      ManagerV101A8PlaybackSelfTest.Run();
    }
    finally
    {
      var prefix = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (!Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(root).StartsWith("a9-video-fixture-", StringComparison.Ordinal)) throw new IOException("Unexpected video test root.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var item in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(item);
      Directory.Delete(root, true);
    }
  }

  private static void Geometry()
  {
    Require(WallpaperVideoEncoder.Layout(8192, 4608) == new WallpaperVideoLayout(3840, 2160, 3840, 2160), "Landscape video lost its original ratio.");
    Require(WallpaperVideoEncoder.Layout(1080, 1920) == new WallpaperVideoLayout(2160, 3840, 2160, 3840), "Portrait video lost its original ratio.");
    Require(WallpaperVideoEncoder.Layout(8192, 1536) == new WallpaperVideoLayout(3840, 2160, 3840, 720), "Ultrawide source was cropped instead of letterboxed.");
    var source = Enumerable.Repeat((byte)123, 4 * 2 * 4).ToArray(); var output = new byte[4 * 4 * 4];
    WallpaperVideoEncoder.CopyLetterboxed(source, 4, 2, output, 4, 4);
    Require(output.Take(16).All(value => value == 0) && output.Skip(16).Take(32).All(value => value == 123) &&
      output.Skip(48).All(value => value == 0), "Letterboxing changed or cropped the source pixels.");
    foreach (var seconds in new[] { 0, 31, int.MaxValue }) Reject(() => WallpaperVideoEncoder.ValidateSeconds(seconds));
    foreach (var seconds in new[] { 1, 5, 10, 15, 30 }) WallpaperVideoEncoder.ValidateSeconds(seconds);
  }

  private static void Codec(string root)
  {
    // Standard 16:9 macroblock-aligned video. Some installed hardware codec
    // combinations truncate decoding of 64x64 clips at this 4K bitrate;
    // the product always emits 3840x2160 or 2160x3840, never tiny video.
    const int width = 1280, height = 720;
    var path = Path.Combine(root, "fixture.mp4"); var frames = new List<byte[]>();
    for (var index = 0; index < 30; index++)
    {
      var pixels = new byte[width * height * 4];
      for (var y = 0; y < height; y++) for (var x = 0; x < width; x++)
      {
        var offset = (y * width + x) * 4;
        pixels[offset] = (byte)(y < height / 2 ? 0 : 220); pixels[offset + 1] = (byte)(index * 6);
        pixels[offset + 2] = (byte)(y < height / 2 ? 220 : 0); pixels[offset + 3] = 255;
      }
      frames.Add(pixels);
    }
    WallpaperVideoEncoder.EncodeFixture(path, width, height, frames);
    var info = WallpaperVideoEncoder.Inspect(path, verifyMotion: true);
    Require(info.PixelWidth == width && info.PixelHeight == height && Math.Abs(info.DurationSeconds - 1) < .06 &&
      Math.Abs(info.FramesPerSecond - 30) < .05 && !info.HasAudio, "Encoded fixture metadata or silent-video contract failed.");
    Require(info.FirstDecodedSeconds is >= 0 and < .04 && info.LastDecodedSeconds is >= .85 and < 1,
      "Codec verification did not decode the beginning and actual last 150 milliseconds of the clip.");
    Require(info.FirstFrameSha256 is { Length: 64 } && info.LastFrameSha256 is { Length: 64 } &&
      info.FirstFrameSha256 != info.LastFrameSha256, "The encoded video is only one repeated static frame.");
    var top = info.FirstTopRgb!.Value; var bottom = info.FirstBottomRgb!.Value;
    Require((top >> 16 & 255) > 170 && (top & 255) < 50 && (bottom & 255) > 170 && (bottom >> 16 & 255) < 50,
      "H.264 conversion flipped the frame or swapped red/blue channels.");
    var before = SHA256.HashData(File.ReadAllBytes(path));
    TestPlaybackCopy(root, path, info);
    try { WallpaperVideoEncoder.EncodeFixture(path, width, height, frames); throw new InvalidOperationException("Encoder overwrote an existing file."); }
    catch (System.Runtime.InteropServices.COMException) { }
    Require(SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(before), "Encoder overwrote existing content.");
    File.WriteAllText(Path.Combine(root, "invalid.mp4"), "not an mp4 container");
    Reject(() => WallpaperVideoEncoder.Inspect(Path.Combine(root, "invalid.mp4")));
    Reject(() => WallpaperVideoEncoder.Validate(new WallpaperRenderedVideo(path, 3840, 2160, 10, 30, new string('0', 64))));
  }

  private static void TestPlaybackCopy(string root, string path, WallpaperVideoInfo source)
  {
    var original = new Size(source.PixelWidth, source.PixelHeight);
    var smaller = new Size(640, 360);
    var requests = Enumerable.Range(0, 2).Select(_ =>
      WallpaperPlaybackProxy.GetOrCreateAsync(root, path, original, smaller, CancellationToken.None)).ToArray();
    var copies = Task.WhenAll(requests).GetAwaiter().GetResult();
    Require(copies[0] is not null && copies[0] == copies[1], "Concurrent playback requests did not reuse the same copy.");
    var result = WallpaperVideoEncoder.Inspect(copies[0]!);
    var frame = WallpaperVideoEncoder.ReadStillFrame(copies[0]!, CancellationToken.None);
    Require(result.PixelWidth == smaller.Width && result.PixelHeight == smaller.Height &&
      frame.Width == smaller.Width && frame.Height == smaller.Height &&
      Math.Abs(source.FramesPerSecond - result.FramesPerSecond) < .01 &&
      Math.Abs(source.DurationSeconds - result.DurationSeconds) < .04, "Playback copy changed its timing or displayed size.");
    int lower = (frame.Height - 3) * frame.Width * 4;
    Require(frame.BgraPixels[2] > 170 && frame.BgraPixels[0] < 50 &&
      frame.BgraPixels[lower] > 170 && frame.BgraPixels[lower + 2] < 50,
      "Playback copy flipped the image or changed its color channels.");
    Require(WallpaperPlaybackProxy.GetOrCreateAsync(root, path, original, original, default).GetAwaiter().GetResult() is null,
      "Full-resolution playback made an unnecessary copy.");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try
    {
      WallpaperPlaybackProxy.GetOrCreateAsync(root, path, original, smaller, cancelled.Token).GetAwaiter().GetResult();
      throw new InvalidOperationException("A cancelled playback request completed.");
    }
    catch (OperationCanceledException) { }
    Require(!Directory.EnumerateFiles(Path.Combine(root, "playback-proxies"), "pending-*").Any(),
      "Playback requests left incomplete files behind.");
    var maintenance = new WallpaperCacheMaintenance(root);
    var ready = WallpaperPlaybackProxy.FindReady(root, path, smaller, WallpaperPresentation.Default, false, default);
    Require(ready != null, "A warm window-sized video could not start from its verified copy.");
    using (var lease = ready!.Lease)
    {
      Require(lease.Name == copies[0] && lease.Position == 0 && ready.SourceSize == original && ready.DecodedSize == smaller &&
        Math.Abs(ready.Timing.Source.TotalSeconds - source.DurationSeconds) < .04 &&
        ready.Timing.MatchesCopy(WallpaperVideoEncoder.GetPlaybackInfo(lease.Name)!.Value.Duration),
        "Warm playback lost its source geometry, time base or original content identity.");
      var playing = maintenance.Inspect([], default);
      Require(playing.Snapshot.VideoBytes == new FileInfo(copies[0]!).Length && playing.Snapshot.ReclaimableBytes == 0 &&
        maintenance.Delete(playing, default).DeletedFiles == 0, "Cache cleanup exposed an active playback copy to deletion.");
    }
    Require(WallpaperPlaybackProxy.FindReady(root, path, smaller, WallpaperPresentation.Default with { Fit = WallpaperFitMode.Tile }, false, default) == null,
      "A tiled original was replaced with a cached small video.");
    var idle = maintenance.Inspect([], default);
    Require(maintenance.Delete(idle, default).DeletedFiles == 1 && File.Exists(path) && !File.Exists(copies[0]),
      "Clearing the idle playback copy damaged its original or left the copy behind.");
    File.WriteAllBytes(copies[0]!, "damaged cache entry"u8.ToArray());
    Require(WallpaperPlaybackProxy.FindReady(root, path, smaller, WallpaperPresentation.Default, false, default) == null,
      "An altered playback copy was offered for warm startup.");
  }

  private static void Cancellation(string root)
  {
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    var source = Path.Combine(root, "steamapps", "workshop", "content", "431960", "1001", "scene.pkg");
    var renderer = new WallpaperSceneRenderer(Path.Combine(root, "never-created"));
    try { renderer.RenderVideoAsync(source, 3, cancelled.Token).GetAwaiter().GetResult(); throw new InvalidOperationException("Cancelled video operation was started."); }
    catch (OperationCanceledException) { }
    Require(!Directory.Exists(Path.Combine(root, "never-created")), "Pre-cancelled video operation created a cache.");
    Require(WallpaperSceneRenderer.VideoSourceKey(source, 5) != WallpaperSceneRenderer.VideoSourceKey(source, 10), "Different recording lengths share a cache key.");
    Require(renderer.TryReadCachedVideo(source, 3) is null, "A missing video cache was reported as ready.");
  }

  private static void FingerprintCache(string root)
  {
    var cache = Path.Combine(root, "fingerprint-cache"); Directory.CreateDirectory(cache);
    var source = Path.Combine(root, "steamapps", "workshop", "content", "431960", "2001", "scene.pkg");
    var hash = string.Empty; byte[] bytes;
    using (var image = new Bitmap(4, 2)) using (var output = new MemoryStream())
    { image.SetPixel(0, 0, Color.Coral); image.Save(output, System.Drawing.Imaging.ImageFormat.Png); bytes = output.ToArray(); }
    hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(); File.WriteAllBytes(Path.Combine(cache, hash + ".png"), bytes);
    var manifest = new System.Text.Json.Nodes.JsonObject
    {
      ["Schema"] = 1, ["SourcePath"] = source, ["PackageSha256"] = new string('1', 64), ["ProjectSha256"] = new string('2', 64),
      ["Width"] = 4, ["Height"] = 2, ["ImageSha256"] = hash,
    };
    var index = Path.Combine(cache, WallpaperSceneRenderer.SourceKey(source) + ".json");
    File.WriteAllText(index, manifest.ToJsonString()); var renderer = new WallpaperSceneRenderer(cache);
    Require(renderer.TryReadCached(source) is not null, "Legacy schema-1 cache lost compatibility.");
    Require(renderer.TryReadCached(source, expectedSourceFingerprint: new string('a', 64)) is null,
      "A legacy cache without the external-asset fingerprint was reused for a new monitored source.");
    manifest["SourceFingerprint"] = new string('a', 64); File.WriteAllText(index, manifest.ToJsonString());
    Require(renderer.TryReadCached(source, expectedSourceFingerprint: new string('A', 64)) is not null &&
      renderer.TryReadCached(source, expectedSourceFingerprint: new string('b', 64)) is null,
      "External-asset changes did not invalidate a cached scene or same-fingerprint retry lost reuse.");
    manifest["SourceFingerprint"] = "invalid"; File.WriteAllText(index, manifest.ToJsonString());
    Require(renderer.TryReadCached(source) is null, "Malformed external-asset fingerprint was accepted.");
  }

  // Parent Program may call this from a dedicated diagnostic mode. It never
  // touches a manager library or official client; the caller supplies a new
  // private output folder and controls native-test coordination.
  internal static async Task<int> RunRealAsync(string scenePath, string output, int seconds, int cancelAfterMilliseconds = 0)
  {
    if (!Path.IsPathFullyQualified(output)) throw new ArgumentException("A private absolute output directory is required.");
    output = Path.GetFullPath(output); SettingsStore.EnsureNoReparsePoints(output); Directory.CreateDirectory(output);
    using var cancellation = new CancellationTokenSource(cancelAfterMilliseconds > 0 ?
      TimeSpan.FromMilliseconds(cancelAfterMilliseconds) : TimeSpan.FromSeconds(120));
    var trace = Path.Combine(output, "video-progress.jsonl");
    var progress = new DirectProgress(value => File.AppendAllText(trace, JsonSerializer.Serialize(new { Utc = DateTime.UtcNow, Message = value }) + Environment.NewLine));
    try
    {
      var renderer = new WallpaperSceneRenderer(output);
      var result = await renderer.RenderVideoAsync(scenePath, seconds, cancellation.Token, progress).ConfigureAwait(false);
      var decoded = await Task.Run(() => WallpaperVideoEncoder.Inspect(result.Path, true, cancellation.Token), cancellation.Token).ConfigureAwait(false);
      File.WriteAllText(Path.Combine(output, "video-result.json"), JsonSerializer.Serialize(new
      {
        Result = result, Decoded = decoded, Recording = renderer.LastVideoRecordingInfo,
        DecodedMotionDetected = decoded.FirstFrameSha256 != decoded.LastFrameSha256,
        NoAudioTrack = !decoded.HasAudio, CacheHitValidated = renderer.TryReadCachedVideo(scenePath, seconds, true) == result,
      }, new JsonSerializerOptions { WriteIndented = true }));
      return 0;
    }
    catch (Exception error) { File.WriteAllText(Path.Combine(output, "video-error.log"), error.ToString()); return 1; }
  }
  private sealed class DirectProgress(Action<string> report) : IProgress<string> { public void Report(string value) => report(value); }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
  private static void Reject(Action action)
  {
    try { action(); }
    catch (Exception exception) when (exception is ArgumentException or InvalidDataException) { return; }
    throw new InvalidOperationException("Invalid video fixture was accepted.");
  }
}
