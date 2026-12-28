using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using static CodexDreamSkin.Manager.ManagerA14PlaylistSelfTest;

namespace CodexDreamSkin.Manager;

internal static class ManagerPlaylistWarmupSelfTest
{
  private sealed class Probe : IWallpaperPerformanceProbe
  {
    internal WallpaperPerformanceState State = new(true, TimeSpan.FromHours(1), false);
    public WallpaperPerformanceState Capture() => State;
  }

  internal static void Run(RuntimeProvisioner runtime)
  {
    CheckOrder();
    var previous = SynchronizationContext.Current;
    var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    SettingsStore.EnsureNoReparsePoints(temp);
    var root = Directory.CreateTempSubdirectory("a27-").FullName;
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      CheckWarmup(runtime, root);
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      if (!StringComparer.OrdinalIgnoreCase.Equals(temp, Path.GetDirectoryName(root)) ||
          !Path.GetFileName(root).StartsWith("a27-", StringComparison.Ordinal)) throw new IOException("Unexpected fixture path.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void CheckOrder()
  {
    string[] keys = ["A", "B", "C", "D"];
    foreach (var mode in Enum.GetValues<PlaylistMode>())
    {
      var order = new PlaylistOrder(mode, "B", new Random(271));
      var control = new PlaylistOrder(mode, "B", new Random(271));
      Require(order.PeekNext(keys) == null && order.Next(keys) == control.Next(keys), "Peek chose a start.");
      for (var i = 0; i < 20; i++)
      {
        var remaining = order.RemainingKeys;
        var known = mode is PlaylistMode.Loop or PlaylistMode.ReverseLoop || remaining.Length != 0;
        var next = control.Next(keys);
        for (var count = 0; count < 4; count++)
          Require(order.PeekNext(keys) == (known ? next : null), "Peek guessed an undrawn shuffle or missed a queued member.");
        Require(remaining.SequenceEqual(order.RemainingKeys) && order.Next(keys) == next &&
          control.RemainingKeys.SequenceEqual(order.RemainingKeys), "Warm-up changed the cursor or the next shuffle.");
      }
    }
    var resumed = new PlaylistOrder(PlaylistMode.Shuffle, null, new Random(7));
    resumed.Resume("C", ["D", "A", "B"]);
    Require(resumed.PeekNext(["A", "B", "C"]) == "A" && resumed.Next(keys) == "D",
      "A missing member was consumed by the speculative read.");
    resumed.Resume("B", []);
    Require(resumed.PeekNext(["A", "B"]) == "A" && resumed.PeekNext(["B"]) == null &&
      resumed.Next(["A", "B"]) == "A", "A two-card shuffle or singleton changed at the boundary.");
    var reverse = new PlaylistOrder(PlaylistMode.ReverseLoop, null, new Random(7));
    Require(reverse.Next(keys) == "D" && reverse.PeekQueuedPair() is ["C", "B"] &&
      reverse.PeekNext(["A", "B", "D"]) == "B" && reverse.Next(keys) == "C",
      "Reverse warm-up lost a missing candidate or began at the wrong boundary.");
    reverse.ResumeAtSurvivor("C", keys);
    Require(reverse.Next(keys) == "B" && reverse.Next(keys) == "A" && reverse.PeekNext(keys) == "D",
      "A decoder rollback lost reverse direction.");
    var tail = new PlaylistOrder(PlaylistMode.ReverseOnce, "C", new Random(7));
    Require(tail.Next(keys) == "C" && tail.Next(keys) == "B" &&
      tail.NextAfterFailure(["B", "C", "D"], new HashSet<string> { "B" }, "C") is null,
      "Reverse once wrapped when B failed and the last candidate disappeared.");
  }

  private static void CheckWarmup(RuntimeProvisioner runtime, string root)
  {
    var library = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
    var image = Path.Combine(library, "A.png");
    var movie = Path.Combine(library, "B.mp4");
    var other = Path.Combine(library, "C.mp4");
    WriteImage(image, 1);
    WallpaperVideoEncoder.EncodeAudioFixture(movie, 960, 540);
    var pixels = Enumerable.Repeat((byte)146, 960 * 540 * 4).ToArray();
    WallpaperVideoEncoder.EncodeFixture(other, 960, 540, Enumerable.Repeat(pixels, 16).ToArray());
    var originalHash = SHA256.HashData(File.ReadAllBytes(movie));
    var native = Path.Combine(root, "n");
    var proxies = Path.Combine(native, "playback-proxies");
    var viewport = new Size(480, 270);
    var playback = new WallpaperAdaptiveStatus(true, "", false, null) { Viewport = viewport };
    var host = new FixtureHost { PlaybackStatus = playback };
    var store = new SettingsStore(Path.Combine(root, "settings.json"));
    store.Save(new AppSettings { LibraryPath = library, LowGpuPlayback = true });
    var actions = 0;
    Task<ProcessResult> Execute(string _, IReadOnlyList<string> args, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      actions++;
      var list = args.ToList();
      object response = list[list.IndexOf("-Action") + 1] switch
      {
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fixture.exe") } },
        "SetWallpaper" => new { themeId = "fixture", name = "Test", mediaType = list.Contains(image) ? "image" : "video",
          mediaPath = list[list.IndexOf("-Path") + 1] },
        "Pause" => new { paused = true },
        _ => throw new InvalidOperationException("Unexpected command.")
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(response), ""));
    }
    var clock = new FixtureClock();
    var probe = new Probe();
    var scans = 0;
    var catalog = new WallpaperCatalog();
    using var service = new DreamSkinService(runtime, Execute, host, native, () => true) { PlaylistFreeSpace = _ => 1L << 30 };
    using var model = new ManagerViewModel(service, store, false, loadLibrary: (path, search, token) =>
    {
      Interlocked.Increment(ref scans);
      return catalog.LoadAsync(path, search, token);
    }) { PlaylistClock = clock, PlaylistPerformanceProbe = probe };
    Pump(model.InitializeAsync());
    model.SortOrder = LibrarySortOrder.Name;
    model.PreviewPlaybackGroupId = WallpaperLibraryState.AllGroupId;
    Pump(model.ReloadLibraryAsync()); Pump(model.PlaylistListingReady); Pump(model.ThumbnailsReady);
    var start = model.Wallpapers.Single(card => card.Key == image);
    var video = model.Wallpapers.Single(card => card.Key == movie).Item;
    void Begin(string seconds = "30")
    {
      model.StopPlaylist(); host.Played.Clear();
      model.SelectedWallpaper = start;
      model.PlaylistMode = PlaylistMode.Sequential;
      Require(model.CommitPlaylistInterval(seconds) && model.CanApplyPreview, "Invalid playlist fixture.");
      Pump(model.ApplyPreviewAsync());
      Require(host.Played.SequenceEqual([image]), "Wrong starting wallpaper.");
    }
    void Tick(int seconds) { clock.Advance(seconds); Pump(model.TickPlaylistAsync()); }
    void Phase(WallpaperAutoRenderPhase phase) =>
      model.UpdateAutoRenderSnapshot(new(phase, 0, 0, 0, null, 0, "", null, 0, true, false, null));

    Begin("300");
    var settings = File.ReadAllBytes(store.SettingsPath);
    var preferences = File.ReadAllBytes(Path.Combine(native, "preferences.json"));
    var baseline = (actions, scans);
    Tick(224);
    Phase(WallpaperAutoRenderPhase.Generating); Tick(1);
    Phase(WallpaperAutoRenderPhase.MaintainingCache); Tick(1);
    Phase(WallpaperAutoRenderPhase.Idle);
    host.PlaybackStatus = playback with { IsPlaying = true,
      Video = new(viewport, viewport, viewport, false, true, false, false, "") };
    Tick(1);
    Require(model.PlaylistWarmupWork == null, "Warm-up started too early or overlapped live preparation.");
    host.PlaybackStatus = playback; Tick(1);
    var work = model.PlaylistWarmupWork ?? throw new InvalidOperationException("No speculative work started.");
    Pump(work); Tick(1); Tick(1);
    Require(work.Result && ReferenceEquals(work, model.PlaylistWarmupWork) && Directory.GetFiles(proxies).Length == 1,
      "Warm-up missed its deadline, retried or created extra copies.");
    Require(host.Played.SequenceEqual([image]) && model.SelectedWallpaper == start && model.ActivePlaylistRemaining == TimeSpan.FromSeconds(70) &&
      baseline == (actions, scans) && settings.SequenceEqual(File.ReadAllBytes(store.SettingsPath)) &&
      preferences.SequenceEqual(File.ReadAllBytes(Path.Combine(native, "preferences.json"))),
      "Warm-up applied early, rescanned the library, changed time, selection or preferences.");
    var muted = WallpaperPresentation.Default;
    var audible = muted with { IsMuted = false };
    var hit = WallpaperPlaybackProxy.FindReady(native, movie, viewport, muted, true, default);
    using (hit?.Lease)
      Require(hit is { SourceHasAudio: true } && hit.DecodedSize == viewport, "The next native load could not reuse the verified copy.");
    Require(WallpaperPlaybackProxy.FindReady(native, movie, viewport, audible, true, default) == null &&
      WallpaperPlaybackProxy.FindReady(native, movie, viewport, muted, false, default) == null &&
      WallpaperPlaybackProxy.FindReady(native, other, viewport, muted, true, default) == null, "Warm-up ignored audio or selected the wrong video.");
    Tick(70);
    Require(host.Played.SequenceEqual([image, movie]) && SHA256.HashData(File.ReadAllBytes(movie)).SequenceEqual(originalHash),
      "Warm-up changed playback order or original bytes.");
    using (var candidate = new WallpaperPreviewSurface(native) { AllowAudio = false })
    {
      candidate.SetPlaybackViewport(viewport);
      candidate.SetLowGpuPlayback(true);
      candidate.SetPresentation(host.Presentation);
      Pump(candidate.LoadAsync(movie, WallpaperKind.Video, confirmPlayback: true));
      Require(candidate.PlaybackDiagnostics is { IsProxy: true, SourceHasAudio: true, IsPreparing: false } loaded &&
        loaded.DecodedSize == viewport && candidate.ActualIsMuted, "The first frames opened on the original instead of the warmed proxy.");
    }

    foreach (var state in new WallpaperPerformanceState[] { new(false, null, false), new(null, null, false), new(true, null, true), new(true, null, null) })
    {
      Begin(); probe.State = state; Tick(8);
      Require(ReferenceEquals(work, model.PlaylistWarmupWork), "Battery, fullscreen or an uncertain reading started encoding.");
    }
    probe.State = new(true, TimeSpan.FromHours(1), false);
    service.PlaylistFreeSpace = _ => 0;
    Begin(); Tick(5);
    Require(ReferenceEquals(work, model.PlaylistWarmupWork), "Warm-up overlapped the current startup.");
    Tick(1);
    var lowDisk = model.PlaylistWarmupWork!;
    Pump(lowDisk); Tick(1); Tick(23);
    Require(!lowDisk.Result && ReferenceEquals(lowDisk, model.PlaylistWarmupWork) && host.Played.SequenceEqual([image, movie]),
      "Low disk caused a retry or prevented normal playback.");

    void WhilePreparing(Func<Task> action, bool shouldFinish = false)
    {
      var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var release = new ManualResetEventSlim();
      service.PlaylistFreeSpace = _ => { entered.TrySetResult(); release.Wait(TimeSpan.FromSeconds(10)); return 1L << 30; };
      Begin(); Tick(7);
      var active = model.PlaylistWarmupWork!;
      Task competing;
      try
      {
        Pump(entered.Task);
        var second = service.TryWarmPlaylistAsync(video, muted, playback, 1L << 30, TimeSpan.FromSeconds(10), default);
        Require(second.IsCompletedSuccessfully && !second.Result && !active.IsCompleted, "Speculative work was queued twice.");
        competing = action();
      }
      finally { release.Set(); }
      Pump(Task.WhenAll(competing, active));
      Require(active.Result == shouldFinish, shouldFinish ? "An ordinary tick cancelled the active warm-up." :
        "Stale warm-up was allowed to run to completion.");
    }
    WhilePreparing(() =>
    {
      Tick(1);
      Phase(WallpaperAutoRenderPhase.Scanning); Tick(1);
      Phase(WallpaperAutoRenderPhase.Idle); Tick(1);
      return Task.CompletedTask;
    }, shouldFinish: true);
    WhilePreparing(() => { model.StopPlaylistManually(); return Task.CompletedTask; });
    Require(!model.PlaylistRunning, "Stop restored a cancelled session.");
    WhilePreparing(() => service.InspectCacheAsync([]));
    WhilePreparing(() => { Tick(18); return Task.CompletedTask; });
    WhilePreparing(() => { clock.Advance(23); return model.TickPlaylistAsync(); });
    Require(host.Played.SequenceEqual([image, movie]), "A cancelled warm-up stalled the switch.");
    WhilePreparing(() => { probe.State = new(false, null, false); Tick(1); return Task.CompletedTask; });
    model.StopPlaylist();
    service.PlaylistFreeSpace = _ => 1L << 30;

    bool Warm(WallpaperItem item, WallpaperPresentation look, long limit = 1L << 30)
    {
      var attempt = service.TryWarmPlaylistAsync(item, look, playback, limit, TimeSpan.FromSeconds(15), default);
      Pump(attempt);
      return attempt.Result;
    }
    Require(!Warm(video, audible) && !Warm(video, muted with { MediaMode = WallpaperMediaMode.Still }) &&
      !Warm(video, muted with { Fit = WallpaperFitMode.Tile }) && !Warm(video, muted with { Fit = WallpaperFitMode.Center }) &&
      !Warm(video, muted, 1024) && !Warm(video with { Length = video.Length + 1 }, muted),
      "A cache hit bypassed audio, geometry, source or storage limits.");
    var saved = Directory.CreateDirectory(Path.Combine(native, "scene-renders")).FullName;
    var hash = Convert.ToHexString(originalHash).ToLowerInvariant();
    var path = Path.Combine(saved, hash + ".mp4");
    var reference = new WallpaperEngineReference { WorkshopRoot = Path.Combine(root, "steamapps", "workshop", "content", "431960"),
      WorkshopId = "123", RelativePath = "scene.pkg", RenderedVideoPath = path, RenderedVideoSha256 = hash };
    var scene = video with { Kind = WallpaperKind.Scene, Source = WallpaperSource.WallpaperEngine, WallpaperEngineReference = reference,
      Path = Path.Combine(reference.WorkshopRoot, reference.WorkshopId, reference.RelativePath) };
    File.Copy(movie, path);
    Require(Warm(scene, muted), "A verified saved scene recording was not reusable.");
    File.Copy(other, path, overwrite: true);
    Require(!Warm(scene, muted) && Directory.GetFiles(proxies).Length == 1, "A tampered recording authorized a different movie.");

    probe.State = new(true, TimeSpan.FromHours(1), false);
    model.PlaylistEntries.Single(row => row.Key == movie).Included = false;
    Begin(); Tick(7);
    var subset = model.PlaylistWarmupWork!;
    Pump(subset);
    var checkedMovie = WallpaperPlaybackProxy.FindReady(native, other, viewport, muted, true, default);
    using (checkedMovie?.Lease)
      Require(subset.Result && checkedMovie is { SourceHasAudio: false }, "Warm-up used an unchecked member.");
    Tick(23);
    Require(host.Played.SequenceEqual([image, other]), "The switch did not use the same checked movie as warm-up.");
  }

  private static void Require(bool value, string reason)
  {
    if (!value) throw new InvalidOperationException("Playlist warm-up: " + reason);
  }
}
