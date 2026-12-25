using System.Diagnostics;
using System.Security.Cryptography;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

// Generate a real H.264 + AAC file with a silent PCM signal in the isolated
// fixture. The restored track can be enabled without producing system sounds.
internal static partial class WallpaperVideoEncoder
{
  private static readonly byte[] FixturePcm = new byte[48000 / FramesPerSecond * sizeof(short)];
  private static uint AddFixtureAudioTrack(Com writer)
  {
    static Com AudioType(bool encoded)
    {
      var media = MediaType();
      try
      {
        SetGuid(media, MajorType, Audio);
        SetGuid(media, Subtype, encoded ? new("00001610-0000-0010-8000-00aa00389b71") : new("00000001-0000-0010-8000-00aa00389b71"));
        Set32(media, new("37e48bf5-645e-4c5b-89de-ada9e29b696a"), 1);
        Set32(media, new("5faeeae7-0290-4c31-9e8a-c534f68d9dba"), 48000);
        Set32(media, new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669"), 16);
        Set32(media, new("1aab75c8-cfef-451c-ab95-ac034b8e1731"), encoded ? 12000u : 96000u);
        if (!encoded) Set32(media, new("322de230-9eeb-43bd-ab7a-ff412251541d"), 2);
        return media;
      }
      catch { media.Dispose(); throw; }
    }
    using var aac = AudioType(true);
    using var pcm = AudioType(false);
    Check(Call<AddStream>(writer, 3)(writer.Handle, aac.Handle, out var stream), "建立测试音轨");
    Check(Call<SetInput>(writer, 4)(writer.Handle, stream, pcm.Handle, IntPtr.Zero), "输入测试音频");
    return stream;
  }

  internal static void EncodeAudioFixture(string path, int width, int height)
  {
    using var runtime = new MediaRuntime();
    using var session = new Session(path, width, height, fixtureAudio: true);
    var pixels = new byte[checked(width * height * 4)];
    Array.Fill(pixels, (byte)160);
    const int count = 64;
    for (int index = 0; index < count; index++)
    {
      Array.Fill(pixels, (byte)(index * 3), 0, width * 48 * 4);
      session.WriteFrame(pixels, index, default);
    }
    session.Complete(count, default);
  }
}

internal static class ManagerV101A8PlaybackSelfTest
{
  private static void Require(bool value, string message)
  {
    if (!value) throw new InvalidOperationException("Audio playback: " + message);
  }

  internal static void Run()
  {
    CheckAudioTailTiming();
    CheckHevcPolicy();
    // Keep native decoder URLs within the Windows media player's path budget,
    // even when the self-test executable lives deep inside a build checkout.
    var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    SettingsStore.EnsureNoReparsePoints(temp);
    var root = Directory.CreateTempSubdirectory("a8-audio-").FullName;
    try { Exercise(root, new Size(1920, 1080)); }
    finally
    {
      if (!string.Equals(temp, Path.GetDirectoryName(root), StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(root).StartsWith("a8-audio-", StringComparison.Ordinal)) throw new IOException("Unexpected test root.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var file in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(file);
      Directory.Delete(root, recursive: true);
    }
  }

  // These policy checks run on CI even when the optional HEVC decoder is absent.
  private static void CheckHevcPolicy()
  {
    var coded = new Size(3840, 2176);
    var visible = new Rectangle(0, 0, 3840, 2160);
    Require(WallpaperVideoEncoder.ValidPlaybackArea(coded, visible, true) &&
      !WallpaperVideoEncoder.ValidPlaybackArea(coded, visible, false) &&
      !WallpaperVideoEncoder.ValidPlaybackArea(coded, new Rectangle(0, 8, 3840, 2160), true) &&
      !WallpaperVideoEncoder.ValidPlaybackArea(coded, new Rectangle(0, 0, 3840, 2112), true) &&
      !WallpaperVideoEncoder.ValidPlaybackArea(coded, new Rectangle(0, 0, 3840, 2178), true),
      "Misinterpreted the coded HEVC aperture.");
    Require(WallpaperVideoEncoder.PlaybackColorSupported(true, 2, 5) &&
      WallpaperVideoEncoder.PlaybackColorSupported(true, 1, 7) &&
      !WallpaperVideoEncoder.PlaybackColorSupported(true, 3, 5) &&
      !WallpaperVideoEncoder.PlaybackColorSupported(true, 2, null) &&
      !WallpaperVideoEncoder.PlaybackColorSupported(true, 2, 15) &&
      !WallpaperVideoEncoder.PlaybackColorSupported(true, 2, 16), "Unsupported HEVC color transfer.");
    var info = new WallpaperVideoEncoder.PlaybackInfo(visible.Size, TimeSpan.FromSeconds(21), 60, true) { IsHevc = true };
    var output = info with { Size = new Size(1280, 720), IsHevc = false, HasAudio = false };
    Require(info.HighMemoryDecode && !output.HighMemoryDecode && !(output with { IsHevc = true }).HighMemoryDecode &&
      info.MatchesSilentCopy(output, output.Size) && !info.MatchesSilentCopy(output with { IsHevc = true }, output.Size),
      "Cache verification did not distinguish source and presentation codecs.");
    var policy = new WallpaperAdaptivePlayback();
    var high = new WallpaperPlaybackDiagnostics(info.Size, info.Size, output.Size, false, false, true, false, "")
      { HighMemoryDecode = true };
    var environment = new AutomaticPauseEnvironment(false, false);
    policy.Update(0, info.Size, WallpaperPresentation.Default, high, environment);
    Require(policy.Reduced, "A high-memory HEVC source waited for GPU pressure.");
    policy.Update(1000, info.Size, WallpaperPresentation.Default with { IsMuted = false }, high, environment);
    Require(!policy.Reduced, "Unmuting did not restore the original stream.");
    policy.Update(2000, info.Size, WallpaperPresentation.Default with { Fit = WallpaperFitMode.Tile }, high, environment);
    Require(!policy.Reduced, "Native-size tiling requested an HEVC proxy.");
  }

  // No media payload is needed to test the bounded timing reader. The native
  // encode, cached playback and audio restoration tests run separately below.
  private static void CheckAudioTailTiming()
  {
    static byte[] Fields(params uint[] values)
    {
      var bytes = new byte[values.Length * 4];
      for (int i = 0; i < values.Length; i++)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), values[i]);
      return bytes;
    }
    static byte[] Box(string type, params byte[][] parts) =>
      [.. Fields((uint)(8 + parts.Sum(p => p.Length))), .. System.Text.Encoding.ASCII.GetBytes(type), .. parts.SelectMany(p => p)];
    static byte[] Movie(uint samples = 1800, uint sttsEntries = 1, uint audioMs = 30038,
      uint editRate = 65536, bool duplicate = false)
    {
      var table = Box("stbl", Box("stts", Fields(0, sttsEntries, 1800, 256)), Box("stsz", Fields(0, 10, samples)));
      var video = Box("trak", Box("tkhd", Fields(1, 0, 0, 1, 0, 30000)),
        Box("edts", Box("elst", Fields(0, 1, 30000, 256, editRate))),
        Box("mdia", Box("hdlr", Fields(0, 0, 0x76696465)), Box("mdhd", Fields(0, 0, 0, 15360, 460800)), Box("minf", table)));
      var audio = Box("trak", Box("tkhd", Fields(1, 0, 0, 2, 0, audioMs)),
        Box("mdia", Box("hdlr", Fields(0, 0, 0x736f756e)), Box("mdhd", Fields(0, 0, 0, 48000, 1441792))));
      return [.. Box("ftyp", Fields(0)), .. Box("mdat", Fields(0)), .. Box("moov",
        Box("mvhd", Fields(0, 0, 0, 1000, 30038)), audio, video, duplicate ? video : [])];
    }
    var duration = TimeSpan.FromMilliseconds(30038);
    int? Frames(byte[] bytes) => Mp4PlaybackTiming.VideoFrames(new MemoryStream(bytes, false), duration, 60);
    var valid = Movie();
    Require(Frames(valid) == 1800, "An AAC tail was counted as missing video frames.");
    foreach (var invalid in new[] { Movie(1799), Movie(sttsEntries: 2), Movie(audioMs: 30000),
      Movie(editRate: 0), Movie(duplicate: true), valid[..^1], Fields(uint.MaxValue, 0) })
      Require(Frames(invalid) is null, "Unverified timing overrode the container duration.");
    var original = new WallpaperVideoEncoder.PlaybackInfo(new Size(1920, 1080), duration, 60, true);
    var verified = original with { VideoFrames = Frames(valid) };
    var wanted = new Size(1280, 720);
    var silent = new WallpaperVideoEncoder.PlaybackInfo(wanted, TimeSpan.FromSeconds(30), 60, false);
    Require(!original.CoversVideo(1800) && !original.MatchesSilentCopy(silent, wanted) &&
      verified.CoversVideo(1800) && !verified.CoversVideo(1799) && !verified.CoversVideo(1801) &&
      verified.MatchesSilentCopy(silent, wanted) &&
      !verified.MatchesSilentCopy(silent with { Duration = TimeSpan.FromSeconds(1799d / 60) }, wanted) &&
      !verified.MatchesSilentCopy(silent with { HasAudio = true }, wanted), "Silent proxy frame validation was weakened.");
    var copyDuration = TimeSpan.FromTicks(299999833);
    var proxy = new PlaybackTimeline(duration, copyDuration);
    var seconds29 = TimeSpan.FromSeconds(29);
    var seconds30 = TimeSpan.FromSeconds(30);
    Require(proxy.MatchesCopy(seconds29) && proxy.CanSwitch(seconds29, default, seconds30, out var loop) &&
      loop == copyDuration && default(PlaybackTimeline).CanSwitch(seconds30, proxy, seconds29, out _) &&
      proxy.CanSwitch(copyDuration, proxy, seconds29, out _) &&
      !proxy.MatchesCopy(TimeSpan.FromSeconds(28)) && !proxy.MatchesCopy(TimeSpan.FromSeconds(29.5)) &&
      !proxy.CanSwitch(seconds29, default, seconds29, out _) &&
      !proxy.CanSwitch(seconds29, new PlaybackTimeline(seconds30, copyDuration), seconds29, out _) &&
      !default(PlaybackTimeline).CanSwitch(seconds29, default, seconds30, out _),
      "The player confused an integer display duration with the other file's verified clock.");
  }

  private static void Exercise(string root, Size original)
  {
    var previous = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      var task = CheckAsync(root, original).WaitAsync(TimeSpan.FromSeconds(90));
      if (!task.IsCompleted)
      {
        var frame = new DispatcherFrame();
        task.GetAwaiter().OnCompleted(() => frame.Continue = false);
        Dispatcher.PushFrame(frame);
      }
      task.GetAwaiter().GetResult();
    }
    finally { SynchronizationContext.SetSynchronizationContext(previous); }
  }

  private static async Task CheckAsync(string root, Size original)
  {
    string source = Path.Combine(root, "audio.mp4");
    var target = new Size(1280, 720);
    var muted = WallpaperPresentation.Default;
    var audible = muted with { IsMuted = false };
    await Task.Run(() => WallpaperVideoEncoder.EncodeAudioFixture(source, original.Width, original.Height));
    var info = WallpaperVideoEncoder.Inspect(source);
    Require(info.HasAudio && info.PixelWidth == original.Width && info.PixelHeight == original.Height,
      "AAC source metadata did not round trip.");
    var before = SHA256.HashData(File.ReadAllBytes(source));
    var cache = root;
    using var surface = new WallpaperPreviewSurface(cache);
    surface.SetPlaybackViewport(target);
    surface.SetPresentation(audible);
    surface.SetLowGpuPlayback(true);
    await surface.LoadAsync(source, WallpaperKind.Video);
    await surface.ConfirmPlaybackAsync(default);
    Require(surface.ActualIsMuted, "The candidate emitted audio before commit.");
    surface.Play();
    Require(!surface.ActualIsMuted && surface.SharePlayingVideo()?.CurrentPlayer.HasAudio == true &&
      surface.PlaybackDiagnostics is { IsProxy: false, IsPreparing: false, SourceHasAudio: true },
      "An audible source used a silent rendition.");
    surface.SetLowGpuPlayback(false);
    surface.SetPresentation(muted);
    Require(surface.ActualIsMuted && surface.PlaybackDiagnostics is { IsProxy: false, IsPreparing: false },
      "An audio track was transcoded without low-GPU mode.");
    surface.SetLowGpuPlayback(true);
    Require(surface.PlaybackDiagnostics is { IsPreparing: true }, "The pending proxy was not announced.");
    surface.SetPresentation(audible);
    await Task.Delay(550);
    Require(!surface.ActualIsMuted && surface.PlaybackDiagnostics is { IsProxy: false, IsPreparing: false } &&
      !Directory.Exists(Path.Combine(cache, "playback-proxies")), "A cancelled downgrade took over the player.");

    surface.SetPresentation(muted);
    await AwaitSwitchAsync(surface);
    Require(surface.PlaybackDiagnostics is { IsProxy: true, SourceHasAudio: true } reduced &&
      reduced.SourceSize == original && reduced.DecodedSize == target && reduced.TargetSize == target && surface.ActualIsMuted &&
      surface.SharePlayingVideo()?.CurrentPlayer.HasAudio == false,
      "No muted rendition: " + surface.PlaybackDiagnostics);
    var shared = surface.SharePlayingVideo()!;
    using var preview = new WallpaperPreviewSurface(cache) { AllowAudio = false };
    preview.DisplaySharedVideo(shared);
    preview.SetPresentation(audible);
    Require(preview.ActualIsMuted && preview.PlaybackDiagnostics is { IsShared: true, IsProxy: true } &&
      surface.ActualIsMuted, "A borrowed preview changed the active player.");
    var file = Directory.EnumerateFiles(Path.Combine(cache, "playback-proxies"), "*.mp4").Single();
    var proxy = WallpaperVideoEncoder.Inspect(file);
    Require(!proxy.HasAudio && Math.Abs(info.DurationSeconds - proxy.DurationSeconds) <= 1d / info.FramesPerSecond + .00001,
      "The rendition retained audio or changed the time base.");
    Require(WallpaperPlaybackProxy.FindReady(cache, source, target, muted, false, default) == null &&
      WallpaperPlaybackProxy.FindReady(cache, source, target, audible, true, default) == null &&
      await WallpaperPlaybackProxy.GetOrCreateAsync(cache, source, original, target, default) == null,
      "A cached silent rendition escaped its mute policy.");
    foreach (var fit in new[] { WallpaperFitMode.Center, WallpaperFitMode.Tile })
      Require(WallpaperPlaybackProxy.FindReady(cache, source, target, muted with { Fit = fit }, true, default) is null,
        "Center or tile used a proxy.");

    using (var candidate = new WallpaperPreviewSurface(cache))
    {
      candidate.SetPlaybackViewport(target);
      candidate.SetLowGpuPlayback(true);
      candidate.SetPresentation(audible);
      await candidate.LoadAsync(source, WallpaperKind.Video);
      await candidate.ConfirmPlaybackAsync(default);
      await candidate.FollowPreviousPlaybackAsync(shared, default);
      Require(candidate.CanFollowClock(shared) && candidate.ActualIsMuted &&
        candidate.PlaybackDiagnostics is { IsProxy: false, SourceHasAudio: true }, "Mute reapply lost its source clock.");
      candidate.Play();
      Require(!candidate.ActualIsMuted && candidate.SharePlayingVideo()?.CurrentPlayer.HasAudio == true,
        "The applied original stayed muted.");
    }
    // A user can change their mind while the original is still opening.
    surface.SetPresentation(audible);
    surface.SetPresentation(muted);
    Require(surface.ActualIsMuted && surface.PlaybackDiagnostics is { IsProxy: true, IsPreparing: false },
      "Cancelling an in-flight promotion failed to preserve muted playback.");
    surface.SetPresentation(audible);
    await AwaitSwitchAsync(surface);
    Require(!surface.ActualIsMuted && surface.PlaybackDiagnostics is { IsProxy: false, SourceHasAudio: true } restored &&
      restored.DecodedSize == original && surface.SharePlayingVideo()?.CurrentPlayer.HasAudio == true &&
      preview.ActualIsMuted && preview.PlaybackDiagnostics is { IsProxy: false, IsShared: true },
      "Unmute did not restore the original audio track: " + surface.PlaybackDiagnostics);
    preview.CloseMedia();
    surface.CloseMedia();
    preview.SetPlaybackViewport(target);
    preview.SetPresentation(muted);
    preview.SetLowGpuPlayback(true);
    var ready = WallpaperPlaybackProxy.FindReady(cache, source, target, muted, true, default);
    using (ready?.Lease)
      Require(ready is { SourceHasAudio: true } && ready.DecodedSize == target, "No warm audio proxy was found.");
    await preview.LoadAsync(source, WallpaperKind.Video);
    preview.Play();
    Require(preview.ActualIsMuted && preview.PlaybackDiagnostics is { IsProxy: true, SourceHasAudio: true },
      "Warm startup forgot the audio track: " + preview.PlaybackDiagnostics + " muted=" + preview.ActualIsMuted);
    preview.SetPresentation(audible);
    await AwaitSwitchAsync(preview);
    Require(preview.ActualIsMuted && preview.PlaybackDiagnostics is { IsProxy: false, SourceHasAudio: true } &&
      preview.SharePlayingVideo()?.CurrentPlayer.HasAudio == true, "Preview emitted audio or lost the original.");
    preview.CloseMedia();
    await CheckIneligibleCopiesAsync(root, source, original, target, file);
    var blocked = Path.Combine(root, "busy-cache");
    Directory.CreateDirectory(blocked);
    File.WriteAllText(Path.Combine(blocked, "playback-proxies"), "not a cache directory");
    using var fallback = new WallpaperPreviewSurface(blocked) { AllowAudio = false };
    fallback.SetPlaybackViewport(target);
    fallback.SetLowGpuPlayback(true);
    await fallback.LoadAsync(source, WallpaperKind.Video);
    fallback.Play();
    await AwaitSwitchAsync(fallback);
    Require(fallback.IsPlaying && fallback.PlaybackDiagnostics is { IsProxy: false, Reason.Length: > 0 } &&
      fallback.LastFailure == null, "An inaccessible cache failed the original or had no explanation.");
    Require(SHA256.HashData(File.ReadAllBytes(source)).SequenceEqual(before), "The original was modified.");
  }

  private static async Task CheckIneligibleCopiesAsync(string root, string source, Size original, Size target, string good)
  {
    string other = Path.Combine(root, "other");
    // This entry has matching hashes, dimensions, frame rate and duration but
    // carries AAC. Neither cache identity nor a valid name grants audio permission.
    var directory = Directory.CreateDirectory(Path.Combine(other, "playback-proxies")).FullName;
    string alternate = Path.Combine(other, "audio.mp4");
    await Task.Run(() => WallpaperVideoEncoder.EncodeAudioFixture(alternate, target.Width, target.Height));
    var hash = Convert.ToBase64String(SHA256.HashData(File.ReadAllBytes(alternate))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var name = Path.GetFileName(good)[..^47] + hash + ".mp4";
    File.Copy(alternate, Path.Combine(directory, name));
    Require(WallpaperPlaybackProxy.IsComplete(name) && WallpaperVideoEncoder.Inspect(alternate).HasAudio &&
      WallpaperPlaybackProxy.FindReady(other, source, target, WallpaperPresentation.Default, true, default) is null,
      "An extra audio track passed warm-cache validation.");
    var webm = Path.Combine(other, "untouched.webm");
    File.WriteAllText(webm, "webm fixture");
    var skipped = await WallpaperPlaybackProxy.PrepareAsync(other, webm, original, target, true, default);
    using (skipped.Lease)
      Require(skipped.Lease == null && skipped.Reason.Length > 0 && File.ReadAllText(webm) == "webm fixture",
        "An unsupported format was modified or received no fallback reason.");
    Require(!Directory.EnumerateFiles(Path.Combine(root, "playback-proxies"), "pending-*").Any(),
      "Playback cancellation left an incomplete cache file.");
  }

  private static async Task AwaitSwitchAsync(WallpaperPreviewSurface surface)
  {
    var watch = Stopwatch.StartNew();
    while (surface.PlaybackDiagnostics?.IsPreparing == true && watch.Elapsed < TimeSpan.FromSeconds(30))
      await Task.Delay(30);
    surface.ThrowIfFailed();
    Require(surface.PlaybackDiagnostics?.IsPreparing == false, "Timed out on " + surface.PlaybackDiagnostics);
  }
}
