using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Every file and fake source belongs to a fresh private fixture. No Windows
// state probe, engine, real cache, input or application window is touched.
internal static class ManagerA12BackendSelfTest
{
  internal static void Run()
  {
    var root = Path.Combine(Path.GetTempPath(), "a12-backend-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root); SettingsStore.EnsureNoReparsePoints(root);
    var context = SynchronizationContext.Current; var report = new List<string>();
    SynchronizationContext.SetSynchronizationContext(null);
    try
    {
      Test("rule bounds, unknown-state conservatism, idle wrap and disabled-probe isolation", RulesAsync);
      Test("pre-job rules, live cancellation, awaited cleanup and independent manual pause", () => SchedulingAsync(root));
      Test("maintenance drains work without resuming manual pause", () => MaintenanceAsync(root));
      Test("owned-cache plan, hash/identity revalidation, protected files and cancellation", () => CacheAsync(root));
      Test("durable suppression, restart, explicit regeneration and source change", () => SuppressionAsync(root));
      Test("failed queue persistence leaves all planned files intact", () => FailedSaveAsync(root));
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a12-backend-self-test.log"), report);
    }
    catch (Exception error)
    { report.Add("FAIL " + error); File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a12-backend-self-test.log"), report); throw; }
    finally { SynchronizationContext.SetSynchronizationContext(context); }
    void Test(string name, Func<Task> action) { action().GetAwaiter().GetResult(); report.Add("PASS " + name); }
  }

  private static Task RulesAsync()
  {
    foreach (var invalid in new[] { 14, 3601 }) Reject(() => new WallpaperAutoRenderOptions(IdleSeconds: invalid).Validate());
    foreach (var valid in new[] { 15, 60, 3600 }) new WallpaperAutoRenderOptions(IdleSeconds: valid).Validate();
    var options = new WallpaperAutoRenderOptions(OnlyOnAcPower: true, OnlyWhenIdle: true, PauseWhenFullscreen: true);
    Require(WallpaperPerformancePolicy.Evaluate(options, new(true, TimeSpan.FromSeconds(60), false)) is null, "Eligible state was paused.");
    foreach (var state in new[] { new WallpaperPerformanceState(false, TimeSpan.FromHours(1), false),
      new WallpaperPerformanceState(null, TimeSpan.FromHours(1), false), new WallpaperPerformanceState(true, null, false),
      new WallpaperPerformanceState(true, TimeSpan.FromSeconds(59), false), new WallpaperPerformanceState(true, TimeSpan.FromHours(1), true),
      new WallpaperPerformanceState(true, TimeSpan.FromHours(1), null) })
      Require(WallpaperPerformancePolicy.Evaluate(options, state) is not null, "An enabled condition failed open.");
    Require(WallpaperPerformancePolicy.Evaluate(new(), new(null, null, null)) is null, "Disabled rules changed old behavior.");
    Require(WindowsWallpaperPerformanceProbe.IdleDuration(20, uint.MaxValue - 9).TotalMilliseconds == 30, "Tick wrap lost idle time.");
    Require(WindowsWallpaperPerformanceProbe.IdleDuration(20, 21) == TimeSpan.Zero, "Future input tick granted huge idle time.");
    return Task.CompletedTask;
  }

  private static async Task SchedulingAsync(string root)
  {
    await using var fixture = new Fixture(root, "rules");
    var options = new WallpaperAutoRenderOptions(OnlyOnAcPower: true, OnlyWhenIdle: true, PauseWhenFullscreen: true);
    fixture.Probe.Value = new(false, TimeSpan.FromMinutes(2), false);
    var monitor = fixture.Monitor(options);
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Starts == 0 && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.WaitingConditions && !monitor.Snapshot.IsPaused,
      "Power wait became manual pause or started rendering.");
    fixture.Probe.Value = new(true, TimeSpan.Zero, false); await monitor.PollOnceAsync();
    Require(fixture.Starts == 0 && monitor.Snapshot.Stage.Contains("空闲", StringComparison.Ordinal), "Idle rule was ignored.");
    fixture.Probe.Value = new(true, TimeSpan.FromMinutes(2), true); await monitor.PollOnceAsync();
    Require(fixture.Starts == 0 && monitor.Snapshot.Stage.Contains("全屏", StringComparison.Ordinal), "Fullscreen rule was ignored.");
    fixture.Probe.Value = new(true, TimeSpan.FromMinutes(2), false);
    var started = Signal(); var cleaning = Signal(); var allowCleanup = Signal();
    fixture.Process = async (request, token) =>
    {
      fixture.Write(request); started.TrySetResult();
      try { await Task.Delay(Timeout.Infinite, token); throw new InvalidOperationException("Unreachable"); }
      finally { cleaning.TrySetResult(); await allowCleanup.Task.ConfigureAwait(false); }
    };
    var poll = monitor.PollOnceAsync(); await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    fixture.Probe.Value = new(false, TimeSpan.FromMinutes(2), false); fixture.Clock.Advance(1);
    await cleaning.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Require(!poll.IsCompleted, "Condition pause did not await renderer cleanup.");
    monitor.SetPaused(true); allowCleanup.TrySetResult(); await poll;
    Require(monitor.Snapshot.IsPaused && monitor.Snapshot.LatestFailure is null && fixture.Outputs.All(File.Exists),
      "Automatic cancellation became failure, discarded output or lost manual pause.");
    using (var state = JsonDocument.Parse(File.ReadAllBytes(fixture.State)))
      Require(state.RootElement.GetProperty("Jobs")[0].GetProperty("Failures").GetInt32() == 0, "Rule cancellation counted as a retry failure.");
    fixture.Probe.Value = new(true, TimeSpan.FromMinutes(2), false);
    await monitor.PollOnceAsync(); Require(fixture.Starts == 1, "A satisfied rule resumed manual pause.");
    monitor.SetPaused(false); fixture.Process = null; await monitor.PollOnceAsync();
    Require(fixture.Starts == 2 && monitor.Snapshot.CompletedCount == 1, "Eligible work did not resume after manual release.");
    await monitor.DisposeAsync();
    await using var noRules = new Fixture(root, "no-rules"); noRules.Probe.ThrowIfRead = true;
    var unchanged = noRules.Monitor(); await unchanged.PollOnceAsync(); noRules.Clock.Advance(20); await unchanged.PollOnceAsync();
    Require(noRules.Starts == 1 && noRules.Probe.Reads == 0, "Disabled options consulted real/fake platform state.");
  }

  private static async Task MaintenanceAsync(string root)
  {
    await using var fixture = new Fixture(root, "maintenance"); var monitor = fixture.Monitor();
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20);
    var started = Signal(); var cleaning = Signal(); var release = Signal();
    fixture.Process = async (_, token) =>
    {
      started.TrySetResult();
      try { await Task.Delay(Timeout.Infinite, token); throw new InvalidOperationException("Unreachable"); }
      finally { cleaning.TrySetResult(); await release.Task.ConfigureAwait(false); }
    };
    var active = monitor.PollOnceAsync(); await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var waiting = monitor.PauseForMaintenanceAsync(); await cleaning.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Require(!waiting.IsCompleted, "Maintenance entered before renderer cleanup.");
    monitor.SetPaused(true); release.TrySetResult(); await active;
    await using (var lease = await waiting) { Require(monitor.Snapshot.IsPaused, "Maintenance erased manual pause."); }
    fixture.Process = null; await monitor.PollOnceAsync(); Require(fixture.Starts == 1 && monitor.Snapshot.IsPaused, "Maintenance resumed user-paused work.");
    monitor.SetPaused(false); await monitor.PollOnceAsync(); Require(fixture.Starts == 2, "Maintenance lease blocked later work.");
  }

  private static Task CacheAsync(string root)
  {
    var cacheRoot = Path.Combine(root, "cache"); var directory = Path.Combine(cacheRoot, "scene-renders"); Directory.CreateDirectory(directory);
    var keep = WriteMedia(directory, "protected", ".png"); var remove = WriteMedia(directory, "remove", ".png");
    var replace = WriteMedia(directory, "identity", ".mp4"); var corrupt = WriteMedia(directory, "original", ".mp4");
    var unknown = Path.Combine(directory, "private-note.txt"); File.WriteAllText(unknown, "retain unknown files");
    var temporary = Path.Combine(directory, ".render-" + Guid.NewGuid().ToString("N") + ".tmp.png"); File.WriteAllText(temporary, "abandoned own temp");
    var capture = Path.Combine(directory, ".capture-" + Guid.NewGuid().ToString("N") + ".tmp"); File.WriteAllText(capture, "abandoned own capture staging");
    var saved = Path.Combine(cacheRoot, "saved-scenes", "saved.json"); Directory.CreateDirectory(Path.GetDirectoryName(saved)!); File.WriteAllText(saved, "retain saved themes");
    var live = Path.Combine(cacheRoot, "wallpaper-" + Guid.NewGuid().ToString("N") + ".mp4"); File.WriteAllText(live, "retain live copy");
    var cache = new WallpaperCacheMaintenance(cacheRoot); var plan = cache.Inspect(new[] { keep }, CancellationToken.None);
    Require(plan.Entries.Count == 7 && plan.Entries.All(entry => Path.GetDirectoryName(entry.Path) == directory) &&
      plan.Snapshot.FileCount == 9 && plan.Snapshot.TotalBytes == plan.Entries.Sum(e => e.Length) +
      new FileInfo(live).Length + new FileInfo(saved).Length && plan.Snapshot.ReclaimableBytes > 0 &&
      plan.Snapshot.ImageBytes > 0 && plan.Snapshot.VideoBytes > 0,
      "The full cache count or the strictly managed cleanup plan was incorrect.");
    var prior = new FileInfo(replace); var modified = prior.LastWriteTimeUtc;
    var backup = replace + ".old"; File.Move(replace, backup); File.WriteAllBytes(replace, File.ReadAllBytes(backup)); File.SetLastWriteTimeUtc(replace, modified);
    File.WriteAllText(corrupt, "changed!");
    var result = cache.Delete(plan, CancellationToken.None);
    Require(result.DeletedFiles == 3 && !File.Exists(remove) && !File.Exists(temporary) && !File.Exists(capture), "Known unused products/temp were not deleted.");
    Require(new[] { keep, replace, corrupt, unknown, saved, live, backup }.All(File.Exists), "Protection, identity check or unmanaged retention failed.");
    var cancellation = new CancellationToken(true);
    RequireCanceled(() => cache.Delete(cache.Inspect(Array.Empty<string>(), CancellationToken.None), cancellation));
    var link = Path.Combine(directory, "blocked-link"); var outside = Path.Combine(root, "outside"); Directory.CreateDirectory(outside);
    Directory.CreateSymbolicLink(link, outside);
    try { Reject(() => cache.Inspect(Array.Empty<string>(), CancellationToken.None)); Require(Directory.Exists(outside), "Reparse inspection touched its target."); }
    finally { Directory.Delete(link); }
    return Task.CompletedTask;
  }

  private static async Task SuppressionAsync(string root)
  {
    await using var fixture = new Fixture(root, "suppression"); var monitor = fixture.Monitor();
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    await CleanAsync(fixture, monitor);
    Require(fixture.Outputs.All(path => !File.Exists(path)), "Unused output remained after clean.");
    await monitor.PollOnceAsync(); Require(fixture.Starts == 1 && monitor.Snapshot.SuppressedCount == 1, "Cleaning immediately regenerated cache.");
    await monitor.DisposeAsync(); monitor = fixture.Monitor(); await monitor.PollOnceAsync();
    Require(fixture.Starts == 1 && monitor.Snapshot.SuppressedCount == 1, "Restart lost cleanup suppression.");
    Require(await monitor.ResumeCleanedAsync() == 1, "Explicit regeneration did not clear suppression.");
    await monitor.PollOnceAsync(); Require(fixture.Starts == 2, "Explicit regeneration failed to resume work.");
    await CleanAsync(fixture, monitor);
    File.AppendAllText(fixture.Item.MediaPath, "new source"); File.SetLastWriteTimeUtc(fixture.Item.MediaPath, DateTime.UtcNow.AddMinutes(1));
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(fixture.Starts == 3, "A changed source remained suppressed by an old fingerprint.");
    await CleanAsync(fixture, monitor); monitor.UpdateOptions(new(GenerateVideo: false)); await monitor.PollOnceAsync();
    Require(fixture.Starts == 4, "Changed output options remained suppressed by an old request key.");
  }

  private static async Task FailedSaveAsync(string root)
  {
    await using var fixture = new Fixture(root, "failed-save"); var monitor = fixture.Monitor();
    await monitor.PollOnceAsync(); fixture.Clock.Advance(20); await monitor.PollOnceAsync();
    var bytes = File.ReadAllBytes(fixture.State); File.AppendAllText(fixture.State, " ");
    var failed = false;
    try { await CleanAsync(fixture, monitor); } catch (IOException) { failed = true; }
    Require(failed && fixture.Outputs.All(File.Exists) && File.ReadAllBytes(fixture.State).Length == bytes.Length + 1,
      "Failed suppression save deleted cache or overwrote external queue state.");
  }

  private static async Task CleanAsync(Fixture fixture, WallpaperAutoRenderMonitor monitor)
  {
    await using var lease = await monitor.PauseForMaintenanceAsync();
    var cache = new WallpaperCacheMaintenance(fixture.Cache); var plan = cache.Inspect(Array.Empty<string>(), CancellationToken.None);
    lease.SuppressBeforeDeletion(plan.Entries.Where(entry => entry.Reclaimable).Select(entry => entry.Path).ToArray(), plan.SourcePaths);
    var result = cache.Delete(plan, CancellationToken.None);
    Require(result.DeletedFiles > 0, "Fixture cache deletion did not succeed.");
  }

  private static string WriteMedia(string directory, string data, string extension)
  {
    var bytes = Encoding.UTF8.GetBytes(data); var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    var path = Path.Combine(directory, hash + extension); File.WriteAllBytes(path, bytes); return path;
  }
  private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
  private static void Reject(Action action)
  { try { action(); } catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException) { return; } throw new InvalidOperationException("Unsafe input was accepted."); }
  private static void RequireCanceled(Action action)
  { try { action(); } catch (OperationCanceledException) { return; } throw new InvalidOperationException("Cancellation was ignored."); }

  private sealed class Probe : IWallpaperPerformanceProbe
  {
    internal WallpaperPerformanceState Value = new(true, TimeSpan.FromHours(1), false);
    internal int Reads; internal bool ThrowIfRead;
    public WallpaperPerformanceState Capture() { Interlocked.Increment(ref Reads); if (ThrowIfRead) throw new InvalidOperationException("Probe must stay unused"); return Value; }
  }
  private sealed class Clock : IWallpaperAutoRenderClock
  {
    private readonly object _sync = new(); private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly List<(DateTimeOffset Due, TaskCompletionSource Signal)> _waiting = new();
    public DateTimeOffset UtcNow { get { lock (_sync) return _now; } }
    internal void Advance(int seconds)
    { lock (_sync) { _now = _now.AddSeconds(seconds); foreach (var wait in _waiting.Where(wait => wait.Due <= _now)) wait.Signal.TrySetResult(); } }
    public async Task DelayAsync(TimeSpan delay, CancellationToken token)
    {
      var signal = Signal(); (DateTimeOffset Due, TaskCompletionSource Signal) wait;
      lock (_sync) { wait = (_now + delay, signal); _waiting.Add(wait); }
      try { await signal.Task.WaitAsync(token).ConfigureAwait(false); }
      finally { lock (_sync) _waiting.Remove(wait); }
    }
  }
  private sealed class Fixture : IAsyncDisposable
  {
    private readonly List<WallpaperAutoRenderMonitor> _monitors = new();
    internal string Cache { get; } internal string State => Path.Combine(Cache, "auto-render-state.json");
    internal WallpaperEngineItem Item { get; } internal Clock Clock { get; } = new(); internal Probe Probe { get; } = new();
    internal int Starts; internal List<string> Outputs { get; } = new();
    internal Func<WallpaperAutoRenderRequest, CancellationToken, Task<WallpaperAutoRenderResult>>? Process;
    internal Fixture(string root, string name)
    {
      root = Path.Combine(root, name); Cache = Path.Combine(root, "cache");
      var workshop = Path.Combine(root, "steamapps", "workshop", "content", "431960"); var project = Path.Combine(workshop, "123456");
      Directory.CreateDirectory(project); var media = Path.Combine(project, "scene.pkg");
      File.WriteAllText(media, "private fixture scene source"); File.WriteAllText(Path.Combine(project, "project.json"), "{\"type\":\"scene\"}");
      Item = new("123456", "private fixture", workshop, project, "scene.pkg", media, WallpaperKind.Scene, new FileInfo(media).Length);
    }
    internal WallpaperAutoRenderMonitor Monitor(WallpaperAutoRenderOptions? options = null)
    {
      var monitor = new WallpaperAutoRenderMonitor(Cache, _ => Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(new[] { Item }),
        (request, _, token) => { Interlocked.Increment(ref Starts); return Process?.Invoke(request, token) ?? Task.FromResult(Write(request)); }, options, Clock, Probe);
      _monitors.Add(monitor); return monitor;
    }
    internal WallpaperAutoRenderResult Write(WallpaperAutoRenderRequest request)
    {
      var directory = Path.Combine(Cache, "scene-renders"); Directory.CreateDirectory(directory);
      var paths = new List<string> { WriteMedia(directory, "image " + request.SourceFingerprint, ".png") };
      if (request.GenerateVideo) paths.Add(WriteMedia(directory, "video " + request.SourceFingerprint + request.VideoSeconds, ".mp4"));
      Outputs.Clear(); Outputs.AddRange(paths);
      return new(paths.Select(path => new WallpaperAutoRenderArtifact(path, new FileInfo(path).Length, Path.GetFileNameWithoutExtension(path))).ToArray());
    }
    public async ValueTask DisposeAsync() { foreach (var monitor in _monitors) await monitor.DisposeAsync(); }
  }
}
