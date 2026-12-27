using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// All sources, Steam manifests and outputs below belong to the private fixture.
// No renderer, Wallpaper Engine executable, desktop window or user library runs.
internal static class ManagerA9AutoRenderSelfTest
{
  public static void Run()
  {
    var root = Path.Combine(Path.GetTempPath(), "a9-auto-render-fixture-" + Guid.NewGuid().ToString("N"));
    SettingsStore.EnsureNoReparsePoints(root); Directory.CreateDirectory(root);
    var context = SynchronizationContext.Current; var report = new List<string>();
    SynchronizationContext.SetSynchronizationContext(null);
    try
    {
      Test("A14 stable auto-grouping while disabled/paused; no closed-engine render; native videos and later motion recovery", () => CatalogAndEngineAsync(root));
      Test("stable observations, durable completion, source change and cache repair", () => DurabilityAsync(root));
      Test("A39 removed sources stay out of automatic rendering and resume after explicit import", () => ExcludedSourcesAsync(root));
      Test("A39 retry only the old Web surface failure without bypassing new backoff", () => LegacyWebRetryAsync(root));
      Test("restart content verification with preserved source size/mtime and no extra stability delay", () => RestartFingerprintAsync(root));
      Test("serial queue, monotonic progress and isolated completion callbacks", () => SerialAsync(root));
      Test("Steam manifest/download readiness and malformed-state retry", () => SteamAsync(root));
      Test("per-project Steam manifest changes, latest-version readiness and unrelated update isolation", () => SteamRevisionAsync(root));
      Test("scan snapshot is not trusted before generation or when a render finishes", () => SteamRenderChecksAsync(root));
      Test("bounded exponential backoff and original-video preservation", () => RetryAndVideoAsync(root));
      Test("pause cancellation, options replacement and awaited shutdown cleanup", () => CancellationAsync(root));
      Test("cache reservation, disabled monitoring and non-destructive capacity recovery", () => CapacityAsync(root));
      Test("oversized jobs yield to smaller jobs, retain priority, and obey cache and disk limits", () => MixedCapacityAsync(root));
      Test("immediate startup discovery, low-frequency clock scheduling and loop shutdown", () => SchedulingAsync(root));
      Test("strict manifest, external edit, exclusive ownership and artifact boundary", () => SafetyAsync(root));
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(context);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a9-auto-render-self-test.log"), report);
      DeleteFixture(root);
    }
    void Test(string name, Func<Task> action)
    { action().GetAwaiter().GetResult(); report.Add("PASS " + name); }
  }

  private static async Task CatalogAndEngineAsync(string root)
  {
    await using var fixture = new Fixture(root, "a14-downloads");
    var scene = fixture.AddScene("1901"); var nativeVideo = fixture.AddVideo("1902");
    var running = false;
    var options = new WallpaperAutoRenderOptions(Enabled: false, AutoCatalog: true);
    var monitor = fixture.Monitor(options, () => running);
    var catalog = new List<string>();
    monitor.DownloadsReady += items => catalog.AddRange(items.Select(item => item.MediaPath));
    await monitor.PollOnceAsync();
    Require(catalog.Count == 0 && fixture.Requests.Count == 0, "Catalog accepted an unstable Steam download.");
    fixture.Clock.Advance(25); await monitor.PollOnceAsync();
    Require(catalog.Contains(scene.MediaPath) && catalog.Contains(nativeVideo.MediaPath) && fixture.Requests.Count == 0,
      "Stable downloads were not cataloged independently from generation.");
    monitor.UpdateOptions(options with { Enabled = true });
    await monitor.PollOnceAsync(); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && fixture.Requests[0].Item == nativeVideo &&
      monitor.Snapshot.Phase == WallpaperAutoRenderPhase.WaitingConditions, "Closed WE started a scene job or blocked an original video.");
    monitor.SetPaused(true); running = true; await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1, "Paused generation started a scene.");
    monitor.SetPaused(false); await monitor.PollOnceAsync(); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2 && fixture.Requests[1].Item == scene && fixture.LastResult?.Artifacts.Count == 2,
      "Opening WE did not produce a full still and movie for the existing source.");
    running = false; fixture.RewriteSource(scene, "changed scene"); await monitor.PollOnceAsync();
    fixture.Clock.Advance(25); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2, "A changed source launched the closed engine.");
    running = true; await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 3 && fixture.Requests.Last().SourceFingerprint != fixture.Requests[1].SourceFingerprint,
      "Changed Workshop content reused its previous output.");
  }

  private static async Task DurabilityAsync(string root)
  {
    await using var fixture = new Fixture(root, "durability"); var item = fixture.AddScene("1001");
    var monitor = fixture.Monitor(); var completions = 0;
    monitor.ItemCompleted += (_, result) =>
    {
      using var manifest = JsonDocument.Parse(File.ReadAllBytes(fixture.StatePath));
      Require(manifest.RootElement.GetProperty("Jobs").EnumerateArray().Any(job => job.GetProperty("CompletedKey").GetString()?.Length == 64),
        "Completion event arrived before its durable record.");
      Require(result.Artifacts.All(artifact => File.Exists(artifact.Path)), "Completion advertised a missing artifact."); completions++;
    };
    await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 0 && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.WaitingStable, "First discovery rendered an unstable download.");
    fixture.Clock.Advance(19); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 0, "Two observations alone bypassed the 20-second stability period.");
    fixture.Clock.Advance(1); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && completions == 1 && monitor.Snapshot.CompletedCount == 1, "Stable existing download did not complete once.");
    var firstFingerprint = fixture.Requests[0].SourceFingerprint; var firstArtifacts = fixture.LastResult!.Artifacts.ToArray();
    Require(WallpaperAutoRenderMonitor.ReadSourceFingerprint(item) == firstFingerprint, "Manual and automatic source fingerprints disagreed.");
    fixture.Clock.Advance(30); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1, "An unchanged source was processed again during polling.");
    await monitor.DisposeAsync();
    var replay = 0; monitor = fixture.Monitor(); monitor.ItemCompleted += (_, _) => replay++; await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && monitor.Snapshot.CompletedCount == 1, "Restart ignored the completed source record.");
    await monitor.PollOnceAsync();
    Require(replay == 1, "A restarted completed record was not announced once, or repeated every scan.");

    var image = firstArtifacts.First(artifact => Path.GetExtension(artifact.Path) == ".png");
    var corrupt = File.ReadAllBytes(image.Path); corrupt[0] ^= 0x7f; File.WriteAllBytes(image.Path, corrupt);
    File.SetLastWriteTimeUtc(image.Path, DateTime.UtcNow.AddMinutes(2));
    await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2, "A changed cached artifact was trusted without checking its hash.");
    Require(SHA256.HashData(File.ReadAllBytes(image.Path)).SequenceEqual(Convert.FromHexString(image.Sha256)), "Damaged cache was not regenerated.");

    fixture.RewriteSource(item, "new source bytes"); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2 && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.WaitingStable, "Changed source skipped the stability window.");
    fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 3 && fixture.Requests[^1].SourceFingerprint != firstFingerprint, "Source changes did not create a new fingerprint.");
    Require(firstArtifacts.All(artifact => File.Exists(artifact.Path)), "Source refresh deleted older local products.");
  }

  private static async Task ExcludedSourcesAsync(string root)
  {
    await using var fixture = new Fixture(root, "library-exclusions");
    var web = fixture.AddWeb("1011");
    var settings = new AppSettings();
    var card = WorkshopMediaFiles.AsLibraryItem(web);
    WallpaperLibraryState.RestoreToLibrary(settings, card);
    var monitor = fixture.Monitor(new(AutoCatalog: true));
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(monitor.Snapshot.CompletedCount == 1, "Web fixture did not record its first movie.");
    var saved = fixture.LastResult!.Artifacts.Single();
    WallpaperLibraryState.RemoveFromLibrary(settings, card);
    monitor.UpdateExcludedSources(settings.ExcludedWallpaperKeys);
    await monitor.PollOnceAsync();
    Require(monitor.Snapshot.CompletedCount == 0 && monitor.Snapshot.QueuedCount == 0 && File.Exists(saved.Path),
      "Removing a card left an automatic job or removed its saved movie.");
    await monitor.DisposeAsync();

    var video = fixture.AddVideo("1012");
    monitor = fixture.Monitor(new(AutoCatalog: true));
    var exclusions = settings.ExcludedWallpaperKeys.Select(path => path.ToUpperInvariant()).ToList();
    monitor.UpdateExcludedSources(exclusions); exclusions.Clear();
    var discovered = new List<WallpaperEngineItem>(); var replay = 0;
    monitor.DownloadsReady += items => discovered.AddRange(items);
    monitor.ItemCompleted += (source, _) => { if (source == web) replay++; };
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(discovered.SequenceEqual(new[] { video }) && replay == 0 && fixture.Requests.Count == 2 &&
      fixture.Requests[^1].Item == video, "A removed source leaked through discovery or blocked an unrelated video.");
    WallpaperLibraryState.RestoreToLibrary(settings, card);
    monitor.UpdateExcludedSources(settings.ExcludedWallpaperKeys);
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(replay == 1 && discovered.Contains(web) && fixture.Requests.Count == 2 && File.Exists(saved.Path),
      "Re-import failed to reuse the verified recording.");

    var otherUnaffected = false; var removedCanceled = false;
    fixture.Handler = (request, _, token) =>
    {
      monitor.UpdateExcludedSources(new[] { video.MediaPath });
      otherUnaffected = !token.IsCancellationRequested;
      monitor.UpdateExcludedSources(new[] { web.MediaPath });
      removedCanceled = token.IsCancellationRequested;
      token.ThrowIfCancellationRequested();
      return Task.FromResult(fixture.WriteProducts(request));
    };
    File.WriteAllText(Path.Combine(web.ProjectDirectory, "index.html"), "updated private fixture page");
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    await monitor.PollOnceAsync();
    Require(otherUnaffected && removedCanceled && replay == 1 && monitor.Snapshot.LatestFailure is null &&
      File.Exists(saved.Path), "Removal did not isolate cancellation or preserve the earlier movie.");
  }

  private static async Task LegacyWebRetryAsync(string root)
  {
    await using var fixture = new Fixture(root, "legacy-web-retry");
    fixture.AddWeb("1013");
    var monitor = fixture.Monitor();
    const string legacy = "独立网页窗口尚未建立可验证的渲染区域。";
    fixture.Handler = (_, _, _) => throw new TimeoutException(legacy);
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && monitor.Snapshot.LatestFailure == legacy, "Legacy failure fixture was not recorded.");
    await monitor.DisposeAsync();
    const string current = "new Web recording error";
    fixture.Handler = (_, _, _) => throw new TimeoutException(current);
    monitor = fixture.Monitor(); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2 && monitor.Snapshot.LatestFailure == current,
      "The legacy Web window failure did not get a fresh attempt on upgrade.");
    await monitor.DisposeAsync();
    fixture.Handler = null; monitor = fixture.Monitor(); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2 && monitor.Snapshot.LatestFailure == current,
      "Restart bypassed the backoff of an unrelated failure.");
    fixture.Clock.Advance(30); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 3 && monitor.Snapshot.CompletedCount == 1 && monitor.Snapshot.LatestFailure is null,
      "The Web retry did not recover after its normal delay.");
  }

  private static async Task SerialAsync(string root)
  {
    await using var fixture = new Fixture(root, "serial"); fixture.AddScene("1101"); fixture.AddScene("1102");
    var progress = new List<double>(); var emitted = 0; var monitor = fixture.Monitor(); IProgress<WallpaperAutoRenderProgress>? earlierReporter = null;
    monitor.StatusChanged += (_, state) => { if (state.Phase == WallpaperAutoRenderPhase.Generating) progress.Add(state.Progress); };
    monitor.StatusChanged += (_, _) => throw new InvalidOperationException("unrelated UI observer");
    monitor.ItemCompleted += (_, _) => throw new InvalidOperationException("unrelated completion observer");
    monitor.ItemCompleted += (_, _) => emitted++;
    fixture.Handler = (request, reporter, _) =>
    {
      if (earlierReporter is null) earlierReporter = reporter;
      else
      {
        earlierReporter.Report(new(98, "stale previous task"));
        Require(monitor.Snapshot.Progress == 0 && monitor.Snapshot.Stage != "stale previous task", "Late prior-task progress leaked into the next task.");
      }
      reporter.Report(new(50, "first stage")); reporter.Report(new(20, "late stage")); reporter.Report(new(100, "not yet committed"));
      return Task.FromResult(fixture.WriteProducts(request));
    };
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && progress.SequenceEqual(new[] { 0d, 50d, 50d, 99d }), "Progress regressed or claimed 100 before committing.");
    Require(monitor.Snapshot.Progress == 100 && monitor.Snapshot.QueuedCount == 1, "Completion or remaining queue count was wrong.");
    await Task.WhenAll(monitor.PollOnceAsync(), monitor.PollOnceAsync());
    Require(fixture.Requests.Count == 2 && fixture.MaximumConcurrent == 1 && emitted == 2, "Concurrent polling duplicated or overlapped work.");
    Require(monitor.Snapshot.CompletedCount == 2, "Observer failure turned successful work into a failure.");
  }

  private static async Task RestartFingerprintAsync(string root)
  {
    await using var fixture = new Fixture(root, "restart-fingerprint"); var item = fixture.AddScene("1151"); var monitor = fixture.Monitor();
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1, "The initial content-verification fixture did not render.");
    var first = fixture.Requests[^1].SourceFingerprint; await monitor.DisposeAsync();
    var bytes = File.ReadAllBytes(item.MediaPath); bytes[0] ^= 1; ReplaceSameMetadata(item.MediaPath, bytes);
    monitor = fixture.Monitor(); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2 && fixture.Requests[^1].SourceFingerprint != first && monitor.Snapshot.CompletedCount == 1,
      "Restart trusted changed source bytes with preserved size/mtime, or imposed an unnecessary second stability period.");
    var second = fixture.Requests[^1].SourceFingerprint; await monitor.DisposeAsync();
    var project = Path.Combine(item.ProjectDirectory, "project.json");
    ReplaceSameMetadata(project, Encoding.UTF8.GetBytes(File.ReadAllText(project).Replace("alpha", "bravo", StringComparison.Ordinal)));
    monitor = fixture.Monitor(); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 3 && fixture.Requests[^1].SourceFingerprint != second,
      "Restart failed to verify project.json content with unchanged size/mtime.");
    await monitor.PollOnceAsync(); Require(fixture.Requests.Count == 3, "An unchanged verified source was regenerated again.");
  }

  private static async Task SteamAsync(string root)
  {
    await using var fixture = new Fixture(root, "steam"); var item = fixture.AddScene("1201");
    fixture.SteamState(item, "old", "new"); var monitor = fixture.Monitor();
    await monitor.PollOnceAsync(); fixture.Clock.Advance(60); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 0 && monitor.Snapshot.WaitingCount == 1, "Steam's pending manifest was rendered.");
    fixture.SteamState(item, "new", "new"); await monitor.PollOnceAsync();
    fixture.Clock.Advance(19); await monitor.PollOnceAsync(); Require(fixture.Requests.Count == 0, "Steam completion skipped a fresh stability window.");
    fixture.Clock.Advance(1); await monitor.PollOnceAsync(); Require(fixture.Requests.Count == 1, "Installed Steam manifest never became eligible.");

    fixture.RewriteSource(item, "second revision");
    var download = Path.Combine(fixture.WorkshopDirectory, "downloads", "431960", item.WorkshopId);
    Directory.CreateDirectory(download); var part = Path.Combine(download, "download.part"); File.WriteAllText(part, "partial");
    await monitor.PollOnceAsync(); fixture.Clock.Advance(60); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1, "A Steam partial-download directory was ignored.");
    File.Delete(part); await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2, "A finished download stayed blocked.");

    fixture.RewriteSource(item, "third revision"); File.WriteAllText(fixture.SteamPath, "\"AppWorkshop\" { malformed");
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2 && monitor.Snapshot.LatestFailure?.Contains("Steam", StringComparison.Ordinal) == true,
      "Malformed Steam state was treated as a completed download.");
    fixture.SteamState(item, "new", "new"); fixture.Clock.Advance(10); await monitor.PollOnceAsync();
    fixture.Clock.Advance(20); await monitor.PollOnceAsync(); Require(fixture.Requests.Count == 3, "A repaired Steam state did not recover.");
  }

  private static async Task SteamRenderChecksAsync(string root)
  {
    await using var fixture = new Fixture(root, "steam-render-checks");
    var item = fixture.AddScene("1251");
    fixture.SteamState(item, "one", "one");
    var available = false;
    var monitor = fixture.Monitor(new(AutoCatalog: true), () => available);
    var announced = 0;
    monitor.ItemCompleted += (_, _) => announced++;
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(monitor.Snapshot.Phase == WallpaperAutoRenderPhase.WaitingConditions && fixture.Requests.Count == 0,
      "The project should be stable and waiting for its renderer.");
    available = true;
    void ChangeAfterScan(IReadOnlyList<WallpaperEngineItem> _) => fixture.SteamState(item, "one", "two");
    monitor.DownloadsReady += ChangeAfterScan;
    await monitor.PollOnceAsync();
    monitor.DownloadsReady -= ChangeAfterScan;
    Require(fixture.Requests.Count == 0 && monitor.Snapshot.WaitingCount == 1,
      "A stale scan started a job after Steam changed the project.");
    fixture.SteamState(item, "two", "two");
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20);
    fixture.Handler = (request, _, _) =>
    {
      fixture.SteamState(item, "two", "three");
      return Task.FromResult(fixture.WriteProducts(request));
    };
    await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && announced == 0 && monitor.Snapshot.CompletedCount == 0,
      "A Steam change during rendering published a stale result.");
    fixture.SteamState(item, "three", "three"); fixture.Handler = null;
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2 && announced == 1 && monitor.Snapshot.CompletedCount == 1,
      "Fresh scans failed to render the stable replacement exactly once.");
  }

  private static async Task RetryAndVideoAsync(string root)
  {
    await using var fixture = new Fixture(root, "retry"); fixture.AddScene("1301"); var monitor = fixture.Monitor();
    fixture.Handler = (request, _, _) => fixture.Requests.Count <= 2 ? Task.FromException<WallpaperAutoRenderResult>(new IOException("fixture encoder unavailable"))
      : Task.FromResult(fixture.WriteProducts(request));
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && monitor.Snapshot.NextAttemptUtc == fixture.Clock.UtcNow.AddSeconds(30), "Initial failure did not back off for 30 seconds.");
    fixture.Clock.Advance(29); await monitor.PollOnceAsync(); Require(fixture.Requests.Count == 1, "Retry ran before its scheduled time.");
    Require(monitor.Snapshot.Phase == WallpaperAutoRenderPhase.WaitingRetry && monitor.Snapshot.Stage.Contains("重试", StringComparison.Ordinal) &&
      !monitor.Snapshot.Stage.Contains("Steam", StringComparison.Ordinal) && monitor.Snapshot.NextAttemptUtc == fixture.Clock.UtcNow.AddSeconds(1),
      "Retry status was overwritten with a Steam download/stability explanation.");
    fixture.Clock.Advance(1); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2 && monitor.Snapshot.NextAttemptUtc == fixture.Clock.UtcNow.AddSeconds(60), "Repeated failure did not increase its delay.");
    fixture.Clock.Advance(59); await monitor.PollOnceAsync(); Require(fixture.Requests.Count == 2, "Second retry busy-looped.");
    fixture.Clock.Advance(1); await monitor.PollOnceAsync(); Require(fixture.Requests.Count == 3 && monitor.Snapshot.CompletedCount == 1, "Retriable failure never recovered.");

    await using var video = new Fixture(root, "video"); var source = video.AddVideo("1302"); var original = File.ReadAllBytes(source.MediaPath);
    var videoMonitor = video.Monitor(new(GenerateVideo: false)); await videoMonitor.PollOnceAsync(); video.Clock.Advance(20); await videoMonitor.PollOnceAsync();
    var preservedVideo = video.LastResult ?? throw new InvalidOperationException("The original video did not produce a result.");
    Require(video.Requests.Count == 1 && videoMonitor.Snapshot.CompletedCount == 1 && preservedVideo.Artifacts.Count == 1,
      "A preserved source video incorrectly required a fabricated poster.");
    Require(File.ReadAllBytes(preservedVideo.Artifacts[0].Path).SequenceEqual(original), "Original video bytes were reencoded or truncated.");
  }

  private static async Task SteamRevisionAsync(string root)
  {
    await using var fixture = new Fixture(root, "steam-revision"); var item = fixture.AddScene("1351");
    fixture.SteamState(item, "one", "one", latest: "one", otherManifest: "one"); var monitor = fixture.Monitor();
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1, "The initial Steam revision did not render."); var first = fixture.Requests[^1].SourceFingerprint;
    fixture.SteamState(item, "one", "one", latest: "one", otherManifest: "two"); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && monitor.Snapshot.CompletedCount == 1 && monitor.Snapshot.WaitingCount == 0,
      "An unrelated project's Steam update invalidated the current project.");

    var bytes = File.ReadAllBytes(item.MediaPath); bytes[0] ^= 2; ReplaceSameMetadata(item.MediaPath, bytes);
    fixture.SteamState(item, "one", "one", latest: "two", otherManifest: "two"); await monitor.PollOnceAsync();
    fixture.Clock.Advance(30); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && monitor.Snapshot.WaitingCount == 1, "A newer latest_manifest was ignored while Steam still had the old installed revision.");
    fixture.SteamState(item, "two", "two", latest: "two", otherManifest: "two"); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1, "An installed Steam revision bypassed file stability.");
    fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 2 && fixture.Requests[^1].SourceFingerprint != first && monitor.Snapshot.CompletedCount == 1,
      "A Steam source update with preserved size/mtime did not invalidate the completed record.");
    fixture.SteamState(item, "three", "three", otherManifest: "three"); await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 3, "Steam manifest fallback failed when latest_manifest was absent.");
  }

  private static async Task CancellationAsync(string root)
  {
    await using var fixture = new Fixture(root, "cancellation"); fixture.AddScene("1401"); var monitor = fixture.Monitor();
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20);
    var entered = Signal(); var canceled = Signal(); var cleanup = Signal();
    fixture.Handler = async (request, _, token) =>
    {
      fixture.WriteProducts(request with { GenerateVideo = false }); entered.TrySetResult();
      try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); throw new InvalidOperationException("Unexpected uncancelled fixture."); }
      catch (OperationCanceledException) { canceled.TrySetResult(); throw; }
      finally { await cleanup.Task.ConfigureAwait(false); }
    };
    try
    {
    var cycle = monitor.PollOnceAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    monitor.SetPaused(true); await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Require(!cycle.IsCompleted && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.Pausing, "Pause claimed completion before cleanup.");
    cleanup.TrySetResult(); await cycle;
    Require(monitor.Snapshot.Phase == WallpaperAutoRenderPhase.Paused && monitor.Snapshot.CompletedCount == 0, "Canceled work was marked complete.");
    Require(fixture.LastResult!.Artifacts.All(artifact => File.Exists(artifact.Path)), "Pause removed a successful partial product.");
    var discoverBefore = fixture.DiscoveryCalls; await monitor.PollOnceAsync();
    Require(fixture.DiscoveryCalls == discoverBefore, "Paused monitor continued scanning.");

    monitor.SetPaused(false); entered = Signal(); canceled = Signal(); cleanup = Signal();
    cycle = monitor.PollOnceAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    monitor.UpdateOptions(new(GenerateVideo: false, VideoSeconds: 15)); await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5)); cleanup.TrySetResult(); await cycle;
    fixture.Handler = null; await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 3 && !fixture.Requests[^1].GenerateVideo && fixture.Requests[^1].VideoSeconds == 15 && monitor.Snapshot.CompletedCount == 1,
      "Settings changes committed the canceled old request or failed to queue the replacement.");
    Require(monitor.Snapshot.LatestFailure is null, "Expected cancellation was recorded as an encoder failure.");

    fixture.RewriteSource(fixture.Items[0], "stop cleanup source"); await monitor.PollOnceAsync(); fixture.Clock.Advance(20);
    entered = Signal(); canceled = Signal(); cleanup = Signal();
    fixture.Handler = async (_, _, token) =>
    {
      entered.TrySetResult();
      try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); throw new InvalidOperationException(); }
      catch (OperationCanceledException) { canceled.TrySetResult(); throw; }
      finally { await cleanup.Task.ConfigureAwait(false); }
    };
    cycle = monitor.PollOnceAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); var stop = monitor.StopAsync();
    await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Require(!stop.IsCompleted && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.Stopping, "Stop returned before render cleanup.");
    cleanup.TrySetResult(); await Task.WhenAll(cycle, stop);
    Require(monitor.Snapshot.Phase == WallpaperAutoRenderPhase.Stopped && !fixture.Clock.DelayDurations.Any(), "Stop did not finish or deterministic tests used a timer.");
    }
    finally { cleanup.TrySetResult(); await monitor.StopAsync(); }
  }

  private static async Task CapacityAsync(string root)
  {
    await using var fixture = new Fixture(root, "capacity"); fixture.AddScene("1501"); Directory.CreateDirectory(fixture.Cache);
    var keep = Path.Combine(fixture.Cache, "existing-user-cache.bin"); File.WriteAllBytes(keep, new byte[2000]);
    var monitor = fixture.Monitor(new(CacheLimitBytes: 1024 * 1024)); await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 0 && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.CacheFull && !monitor.Snapshot.IsPaused,
      "Output reservation failed or cache pressure was misreported as a manual pause.");
    monitor.SetPaused(false); await monitor.PollOnceAsync(); Require(fixture.Requests.Count == 0, "Resume bypassed the cache ceiling.");
    monitor.UpdateOptions(new(CacheLimitBytes: 1024L * 1024 * 1024)); await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && File.Exists(keep) && new FileInfo(keep).Length == 2000, "Capacity recovery deleted files or never resumed.");

    await using var disabled = new Fixture(root, "disabled"); disabled.AddScene("1502"); var off = disabled.Monitor(new(Enabled: false));
    await off.PollOnceAsync(); Require(disabled.DiscoveryCalls == 0 && off.Snapshot.Phase == WallpaperAutoRenderPhase.Disabled, "Disabled monitor touched discovery.");
    off.UpdateOptions(new()); await off.PollOnceAsync(); disabled.Clock.Advance(20); await off.PollOnceAsync();
    Require(disabled.Requests.Count == 1, "Enabling monitoring missed already downloaded wallpapers.");
  }

  private static async Task MixedCapacityAsync(string root)
  {
    const long MiB = 1024L * 1024;
    var reads = 0;
    var budget = new WallpaperCacheBudget(1024 * MiB, 864 * MiB, () => { reads++; return 160 * MiB; });
    Require(!budget.CanStart(WallpaperKind.Scene, true) && !budget.CanStart(WallpaperKind.Image, true) &&
      budget.CanStart(WallpaperKind.Video, true) && budget.CanStart(WallpaperKind.Scene, false) &&
      budget.DeferredForCache == 2 && reads == 1, "160 MiB cache headroom or single disk probe not respected.");
    var disk = new WallpaperCacheBudget(1024 * MiB, 0, () => 160 * MiB - 1);
    Require(!disk.CanStart(WallpaperKind.Video, true) && disk.CanStart(WallpaperKind.Scene, false) &&
      disk.DeferredForDisk == 1, "Disk reservation failed to preserve its 32 MiB buffer.");
    var exact = new WallpaperCacheBudget(1024 * MiB, 832 * MiB, () => 224 * MiB);
    Require(exact.CanStart(WallpaperKind.Scene, true), "An exact-fit video scene was deferred.");

    await using var fixture = new Fixture(root, "mixed-capacity");
    var large = fixture.AddScene("1511");
    var monitor = fixture.Monitor(new(CacheLimitBytes: 160 * MiB));
    await monitor.PollOnceAsync();
    fixture.Clock.Advance(1);
    var small = fixture.AddVideo("1512");
    await monitor.PollOnceAsync();
    fixture.Clock.Advance(20);
    await monitor.PollOnceAsync();
    Require(fixture.Requests.Single().Item == small && monitor.Snapshot.CompletedCount == 1 &&
      monitor.Snapshot.QueuedCount == 1 && !monitor.Snapshot.IsPaused, "A 192 MiB scene blocked a 128 MiB original.");
    await monitor.PollOnceAsync();
    Require(fixture.Requests.Count == 1 && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.CacheFull &&
      monitor.Snapshot.LatestFailure is null && monitor.Snapshot.NextAttemptUtc == null,
      "Deferral became a failure, consumed retry budget or restarted a completed job.");
    var newer = fixture.AddVideo("1513"); await monitor.PollOnceAsync();
    fixture.Clock.Advance(20);
    monitor.UpdateOptions(new(CacheLimitBytes: 512 * MiB));
    await monitor.PollOnceAsync(); await monitor.PollOnceAsync();
    Require(fixture.Requests.Select(r => r.Item).SequenceEqual(new[] { small, large, newer }) &&
      monitor.Snapshot.CompletedCount == 3 && fixture.MaximumConcurrent == 1, "The oldest deferred scene lost priority after capacity returned.");
  }

  private static async Task SafetyAsync(string root)
  {
    foreach (var text in new[] { "{", "{\"Schema\":1,\"schema\":1,\"Jobs\":[]}", "{\"Schema\":1,\"Jobs\":[],\"Unexpected\":true}" })
    {
      await using var bad = new Fixture(root, "invalid-" + Guid.NewGuid().ToString("N")); bad.AddScene("1601"); Directory.CreateDirectory(bad.Cache);
      File.WriteAllText(bad.StatePath, text); var bytes = File.ReadAllBytes(bad.StatePath); var monitor = bad.Monitor();
      await monitor.PollOnceAsync(); bad.Clock.Advance(60); await monitor.PollOnceAsync();
      Require(monitor.Snapshot.Phase == WallpaperAutoRenderPhase.Failed && bad.Requests.Count == 0 && File.ReadAllBytes(bad.StatePath).SequenceEqual(bytes),
        "Invalid manifest was accepted or overwritten.");
    }
    await using (var huge = new Fixture(root, "oversized"))
    {
      Directory.CreateDirectory(huge.Cache); using (var stream = File.Create(huge.StatePath)) stream.SetLength(8L * 1024 * 1024 + 1);
      var monitor = huge.Monitor(); await monitor.PollOnceAsync();
      Require(monitor.Snapshot.Phase == WallpaperAutoRenderPhase.Failed && new FileInfo(huge.StatePath).Length == 8L * 1024 * 1024 + 1, "Oversized manifest was overwritten.");
    }
    await using (var external = new Fixture(root, "external"))
    {
      var item = external.AddScene("1602"); var first = external.Monitor(); await first.PollOnceAsync();
      var competing = external.Monitor(); await competing.PollOnceAsync();
      Require(competing.Snapshot.Phase == WallpaperAutoRenderPhase.Failed, "Two monitors acquired the same writable queue.");
      File.AppendAllText(external.StatePath, "\n"); var before = File.ReadAllBytes(external.StatePath); external.RewriteSource(item, "external edit trigger");
      await first.PollOnceAsync();
      Require(first.Snapshot.Phase == WallpaperAutoRenderPhase.Failed && external.Requests.Count == 0 && File.ReadAllBytes(external.StatePath).SequenceEqual(before),
        "A concurrent manifest edit was silently overwritten.");
    }
    await using (var outside = new Fixture(root, "outside"))
    {
      outside.AddScene("1603"); var path = Path.Combine(outside.Root, "unrelated.png"); File.WriteAllText(path, "unrelated private data"); var bytes = File.ReadAllBytes(path);
      outside.Handler = (_, _, _) => Task.FromResult(new WallpaperAutoRenderResult(new[] { Artifact(path) }));
      var monitor = outside.Monitor(new(GenerateVideo: false)); await monitor.PollOnceAsync(); outside.Clock.Advance(20); await monitor.PollOnceAsync();
      Require(monitor.Snapshot.CompletedCount == 0 && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.WaitingRetry && File.ReadAllBytes(path).SequenceEqual(bytes),
        "An artifact outside the cache was accepted or modified.");
    }
    await using (var link = new Fixture(root, "reparse"))
    {
      link.AddScene("1604"); Directory.CreateDirectory(link.Cache); var target = Path.Combine(link.Root, "outside"); Directory.CreateDirectory(target);
      var junction = Path.Combine(link.Cache, "redirect"); Directory.CreateSymbolicLink(junction, target);
      try
      {
        var monitor = link.Monitor(); await monitor.PollOnceAsync(); link.Clock.Advance(20); await monitor.PollOnceAsync();
        Require(link.Requests.Count == 0 && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.Failed, "Cache enumeration followed a redirected directory.");
      }
      finally { Directory.Delete(junction); }
    }
  }

  private static async Task SchedulingAsync(string root)
  {
    await using var fixture = new Fixture(root, "scheduling"); fixture.AddScene("1701"); var monitor = fixture.Monitor();
    var complete = Signal(); monitor.ItemCompleted += (_, _) => complete.TrySetResult(); monitor.Start();
    await fixture.Clock.FirstDelay.WaitAsync(TimeSpan.FromSeconds(5));
    Require(fixture.DiscoveryCalls == 1 && fixture.Requests.Count == 0 && fixture.Clock.DelayDurations[0] == TimeSpan.FromSeconds(30),
      "Startup did not discover existing files or used a busy polling interval.");
    fixture.Clock.Advance(20); Require(fixture.Requests.Count == 0, "The scheduler woke before its low-frequency interval.");
    fixture.Clock.Advance(10); await complete.Task.WaitAsync(TimeSpan.FromSeconds(5)); await monitor.StopAsync();
    Require(fixture.Requests.Count == 1 && fixture.MaximumConcurrent == 1 && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.Stopped,
      "Scheduled queue duplicated work or failed to stop its waiting clock.");
  }

  private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
  private static void ReplaceSameMetadata(string path, byte[] bytes)
  {
    var file = new FileInfo(path); var modified = file.LastWriteTimeUtc;
    Require(file.Length == bytes.LongLength, "Preserved-metadata fixture changed its source length.");
    File.WriteAllBytes(path, bytes); File.SetLastWriteTimeUtc(path, modified); file.Refresh();
    Require(file.Length == bytes.LongLength && file.LastWriteTimeUtc == modified, "Preserved-metadata fixture changed its source mtime.");
  }
  private static WallpaperAutoRenderArtifact Artifact(string path)
  { var bytes = File.ReadAllBytes(path); return new(path, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))); }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
  private static void DeleteFixture(string root)
  {
    var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (!Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(root).StartsWith("a9-auto-render-fixture-", StringComparison.Ordinal))
      throw new IOException("Unexpected auto-render fixture cleanup path.");
    var pending = new Stack<string>(); pending.Push(root);
    while (pending.Count > 0)
    {
      var directory = pending.Pop(); SettingsStore.EnsureNoReparsePoints(directory);
      foreach (var child in new DirectoryInfo(directory).EnumerateFileSystemInfos())
      { SettingsStore.EnsureNoReparsePoints(child.FullName); if ((child.Attributes & FileAttributes.Directory) != 0) pending.Push(child.FullName); }
    }
    Directory.Delete(root, recursive: true);
  }

  private sealed class FakeClock : IWallpaperAutoRenderClock
  {
    private readonly object _sync = new();
    private readonly List<PendingDelay> _pending = new();
    private readonly TaskCompletionSource _firstDelay = Signal();
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public DateTimeOffset UtcNow { get { lock (_sync) return _now; } }
    public Task FirstDelay => _firstDelay.Task;
    public List<TimeSpan> DelayDurations { get; } = new();
    public void Advance(int seconds)
    {
      lock (_sync)
      {
        _now = _now.AddSeconds(seconds);
        foreach (var delay in _pending.Where(delay => delay.Due <= _now)) delay.Completion.TrySetResult();
      }
    }
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
      PendingDelay pending;
      lock (_sync)
      {
        DelayDurations.Add(delay); pending = new(_now + delay, Signal()); _pending.Add(pending);
        _firstDelay.TrySetResult();
      }
      return WaitAsync(pending, cancellationToken);
    }
    private async Task WaitAsync(PendingDelay pending, CancellationToken token)
    {
      using var registration = token.Register(() => pending.Completion.TrySetCanceled(token));
      try { await pending.Completion.Task.ConfigureAwait(false); }
      finally { lock (_sync) _pending.Remove(pending); }
    }
    private sealed record PendingDelay(DateTimeOffset Due, TaskCompletionSource Completion);
  }
  private sealed class Fixture : IAsyncDisposable
  {
    public Fixture(string root, string name) { Root = Path.Combine(root, name); Directory.CreateDirectory(Root); }
    public string Root { get; }
    public string Cache => Path.Combine(Root, "native-wallpaper-cache");
    public string StatePath => Path.Combine(Cache, "auto-render-state.json");
    public string WorkshopDirectory => Path.Combine(Root, "steamapps", "workshop");
    public string SteamPath => Path.Combine(WorkshopDirectory, "appworkshop_431960.acf");
    public FakeClock Clock { get; } = new();
    public List<WallpaperEngineItem> Items { get; } = new();
    public List<WallpaperAutoRenderRequest> Requests { get; } = new();
    public WallpaperAutoRenderResult? LastResult { get; private set; }
    public Func<WallpaperAutoRenderRequest, IProgress<WallpaperAutoRenderProgress>, CancellationToken, Task<WallpaperAutoRenderResult>>? Handler { get; set; }
    public int DiscoveryCalls { get; private set; }
    public int MaximumConcurrent { get; private set; }
    private readonly List<WallpaperAutoRenderMonitor> _monitors = new();
    private int _active, _writes;
    public WallpaperEngineItem AddScene(string id) => Add(id, WallpaperKind.Scene, "scene.pkg");
    public WallpaperEngineItem AddVideo(string id) => Add(id, WallpaperKind.Video, "wallpaper.mp4");
    public WallpaperEngineItem AddWeb(string id)
    {
      var root = Path.Combine(WorkshopDirectory, "content", "431960");
      var folder = Path.Combine(root, id);
      Directory.CreateDirectory(folder);
      File.WriteAllText(Path.Combine(folder, "project.json"), "{\"type\":\"web\",\"file\":\"index.html\"}");
      File.WriteAllText(Path.Combine(folder, "index.html"), "private fixture");
      Require(WorkshopProjectedCover.TryRead(root, id, out var web), "Web fixture descriptor was not readable.");
      Items.Add(web.Item); return web.Item;
    }
    private WallpaperEngineItem Add(string id, WallpaperKind kind, string file)
    {
      var workshopRoot = Path.Combine(WorkshopDirectory, "content", "431960"); var project = Path.Combine(workshopRoot, id);
      Directory.CreateDirectory(project); var media = Path.Combine(project, file); File.WriteAllText(media, "private fixture source " + id);
      File.WriteAllText(Path.Combine(project, "project.json"), "{\"type\":\"" + (kind == WallpaperKind.Scene ? "scene" : "video") + "\",\"title\":\"alpha\"}");
      var item = new WallpaperEngineItem(id, "fixture " + id, workshopRoot, project, file, media, kind, new FileInfo(media).Length);
      Items.Add(item); return item;
    }
    public void RewriteSource(WallpaperEngineItem item, string content)
    { File.WriteAllText(item.MediaPath, content); File.SetLastWriteTimeUtc(item.MediaPath, DateTime.UtcNow.AddMinutes(++_writes)); }
    public void SteamState(WallpaperEngineItem item, string installed, string desired, string? latest = null, string? otherManifest = null)
    {
      var extra = otherManifest is null ? "" : $"\"9999\" {{ \"manifest\" \"{otherManifest}\" }}";
      var last = latest is null ? "" : $"\"latest_manifest\" \"{latest}\"";
      File.WriteAllText(SteamPath, $"\"AppWorkshop\" {{ \"WorkshopItemsInstalled\" {{ \"{item.WorkshopId}\" {{ \"manifest\" \"{installed}\" }} {extra} }} " +
        $"\"WorkshopItemDetails\" {{ \"{item.WorkshopId}\" {{ \"manifest\" \"{desired}\" {last} }} {extra} }} }}");
    }
    public WallpaperAutoRenderMonitor Monitor(WallpaperAutoRenderOptions? options = null, Func<bool>? engineRunning = null)
    {
      var monitor = new WallpaperAutoRenderMonitor(Cache, token =>
      { token.ThrowIfCancellationRequested(); DiscoveryCalls++; return Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(Items.ToArray()); },
      async (request, progress, token) =>
      {
        Requests.Add(request); MaximumConcurrent = Math.Max(MaximumConcurrent, Interlocked.Increment(ref _active));
        try { return Handler is { } handler ? await handler(request, progress, token).ConfigureAwait(false) : WriteProducts(request); }
        finally { Interlocked.Decrement(ref _active); }
      }, options, Clock, engineRunning: engineRunning);
      _monitors.Add(monitor); return monitor;
    }
    public WallpaperAutoRenderResult WriteProducts(WallpaperAutoRenderRequest request)
    {
      var directory = Path.Combine(Cache, "products"); Directory.CreateDirectory(directory); var artifacts = new List<WallpaperAutoRenderArtifact>();
      var stem = request.SourceFingerprint + "-" + request.VideoSeconds;
      if (request.Item.Kind == WallpaperKind.Scene)
      {
        var png = Path.Combine(directory, stem + ".png"); File.WriteAllBytes(png, Encoding.UTF8.GetBytes("private fake PNG " + request.SourceFingerprint)); artifacts.Add(Artifact(png));
      }
      if (request.Item.Kind == WallpaperKind.Video || request.GenerateVideo)
      {
        var video = Path.Combine(directory, stem + ".mp4");
        File.WriteAllBytes(video, request.Item.Kind == WallpaperKind.Video ? File.ReadAllBytes(request.Item.MediaPath) : Encoding.UTF8.GetBytes("private fake video " + stem));
        artifacts.Add(Artifact(video));
      }
      return LastResult = new(artifacts);
    }
    public async ValueTask DisposeAsync()
    { foreach (var monitor in _monitors) await monitor.DisposeAsync().ConfigureAwait(false); }
  }
}
