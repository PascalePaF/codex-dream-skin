using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexDreamSkin.Manager;

internal static class ManagerA13SteamSelfTest
{
  internal static void Run()
  {
    var root = Path.Combine(Path.GetTempPath(), "a13-steam-fixture-" + Guid.NewGuid().ToString("N"));
    SettingsStore.EnsureNoReparsePoints(root); Directory.CreateDirectory(root);
    var context = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null); var report = new List<string>();
    try
    {
      Snapshot(Path.Combine(root, "snapshot"));
      report.Add("PASS real Steam-style writer sharing / exclusive lock deferral / same-metadata mutation and file identity replacement / deletion / bounded reads / cancellation");
      WaitAndRecover(root).GetAwaiter().GetResult();
      report.Add("PASS locked or temporarily missing Steam manifest waits without persistent failure / no rendering until fresh stable observations / complete cache survives and is reused");
      IndependentLibraries(root).GetAwaiter().GetResult();
      report.Add("PASS one exclusively locked Steam library does not block a stable project in another library");
      SharedLibrary(root).GetAwaiter().GetResult();
      report.Add("PASS a shared manifest retains per-project requirements regardless of lookup order");
      RemovedProjects(root).GetAwaiter().GetResult();
      report.Add("PASS removed projects stop affecting status, preserve history across restart and retry after stable rediscovery");
      MalformedAndDiscovery(root).GetAwaiter().GetResult();
      report.Add("PASS malformed, duplicate and invalid-UTF8 Steam data fail closed / empty rebuilding manifest waits / verified repair clears only resolved source errors / discovery recovery clears its own error");
      PersistedRecovery(root).GetAwaiter().GetResult();
      report.Add("PASS A12 persisted sharing error revalidated with matching source and cached hashes / no forced regeneration / atomic persisted clear / unrelated renderer failure survives / independent workshop roots");
      report.Add("PASS private source/state/artifact fixtures only; no Steam or desktop process, real library or user state modified");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(context);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a13-steam-self-test.log"), report);
      var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root).StartsWith("a13-steam-fixture-"), "Unexpected private fixture root.");
      foreach (var file in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(file);
      Directory.Delete(root, recursive: true);
    }
  }
  private static void Snapshot(string root)
  {
    Directory.CreateDirectory(root); var path = Path.Combine(root, "appworkshop_431960.acf");
    var bytes = Encoding.UTF8.GetBytes("\"AppWorkshop\" { \"value\" \"alpha\" }"); File.WriteAllBytes(path, bytes);
    using (var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete))
    {
      var reproduced = false;
      try { using var old = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
      catch (IOException error) when ((error.HResult & 0xffff) == 32) { reproduced = true; }
      Require(reproduced, "The private fixture did not reproduce the old Windows sharing violation.");
      Require(SteamWorkshopSnapshot.ReadIfPresent(path, true, default)!.SequenceEqual(bytes), "The shared writer prevented a verified read.");
    }
    using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      Busy(() => SteamWorkshopSnapshot.ReadIfPresent(path, true, default));
    var modified = File.GetLastWriteTimeUtc(path);
    Busy(() => SteamWorkshopSnapshot.ReadIfPresent(path, true, default, () =>
    { File.WriteAllBytes(path, Encoding.UTF8.GetBytes("\"AppWorkshop\" { \"value\" \"bravo\" }")); File.SetLastWriteTimeUtc(path, modified); }));
    File.WriteAllBytes(path, bytes); modified = File.GetLastWriteTimeUtc(path);
    var renamed = Path.Combine(root, "prior.acf");
    Busy(() => SteamWorkshopSnapshot.ReadIfPresent(path, true, default, () =>
    { File.Move(path, renamed); File.WriteAllBytes(path, bytes); File.SetLastWriteTimeUtc(path, modified); }));
    Require(File.ReadAllBytes(renamed).SequenceEqual(bytes), "Snapshot validation changed the old manifest.");
    Busy(() => SteamWorkshopSnapshot.ReadIfPresent(path, true, default, () => File.Delete(path)));
    Require(SteamWorkshopSnapshot.ReadIfPresent(path, false, default) is null, "An initially absent optional manifest was fabricated.");
    Busy(() => SteamWorkshopSnapshot.ReadIfPresent(path, true, default));
    File.WriteAllBytes(path, Array.Empty<byte>()); Busy(() => SteamWorkshopSnapshot.ReadIfPresent(path, true, default));
    using (var file = File.OpenWrite(path)) file.SetLength(SteamWorkshopSnapshot.Limit + 1L);
    Rejected<InvalidDataException>(() => SteamWorkshopSnapshot.ReadIfPresent(path, true, default));
    File.WriteAllBytes(path, bytes);
    using var cancellation = new CancellationTokenSource();
    Rejected<OperationCanceledException>(() => SteamWorkshopSnapshot.ReadIfPresent(path, true, cancellation.Token, cancellation.Cancel));
    Rejected<OperationCanceledException>(() => SteamWorkshopSnapshot.ReadIfPresent(path, true, cancellation.Token));
  }
  private static async Task WaitAndRecover(string root)
  {
    await using var f = new Fixture(root, "waiting"); var item = f.Add("one", "12001"); f.WriteManifests(); var monitor = f.Monitor();
    using (new FileStream(f.Manifest(item), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
      for (var count = 0; count < 3; count++) { await monitor.PollOnceAsync(); f.Clock.Advance(30); }
      Require(f.Requests.Count == 0 && monitor.Snapshot.LatestFailure is null && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.WaitingStable &&
        monitor.Snapshot.WaitingCount == 1, "Steam lock became a generation failure or allowed rendering.");
      Require(f.Job(item)["Failures"]!.GetValue<int>() == 0 && f.Job(item)["LastFailure"] is null, "Transient lock persisted a failure.");
    }
    await monitor.PollOnceAsync(); Require(f.Requests.Count == 0, "Unlock bypassed a fresh stable observation.");
    f.Clock.Advance(20); await monitor.PollOnceAsync(); Require(f.Requests.Count == 1, "Unlocked Steam source did not recover.");
    var before = f.ArtifactHashes(); var original = f.Manifest(item); var temporary = original + ".moving"; File.Move(original, temporary);
    await monitor.PollOnceAsync(); f.Clock.Advance(60); await monitor.PollOnceAsync();
    Require(f.Requests.Count == 1 && monitor.Snapshot.CompletedCount == 1 && monitor.Snapshot.LatestFailure is null && monitor.Snapshot.WaitingCount == 1,
      "A formerly present manifest disappeared and was treated as confirmed download completion.");
    File.Move(temporary, original); await monitor.PollOnceAsync(); f.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(f.Requests.Count == 1 && monitor.Snapshot.Phase == WallpaperAutoRenderPhase.Idle && monitor.Snapshot.LatestFailure is null &&
      f.ArtifactHashes() == before, "Manifest restoration regenerated or damaged complete cache.");
  }
  private static async Task MalformedAndDiscovery(string root)
  {
    await using var f = new Fixture(root, "invalid"); var item = f.Add("one", "13001"); f.WriteManifests(); var monitor = f.Monitor();
    await monitor.PollOnceAsync(); f.Clock.Advance(20); await monitor.PollOnceAsync(); var before = f.ArtifactHashes();
    foreach (var invalid in new[] { Encoding.UTF8.GetBytes("\"AppWorkshop\" { malformed"),
      Encoding.UTF8.GetBytes("\"AppWorkshop\" {} \"AppWorkshop\" {}"), new byte[] { 0xff, 0xfe, 0xff } })
    {
      File.WriteAllBytes(f.Manifest(item), invalid); await monitor.PollOnceAsync();
      Require(f.Requests.Count == 1 && monitor.Snapshot.LatestFailure?.Contains("Steam", StringComparison.Ordinal) == true,
        "Invalid Steam bytes were accepted or their diagnostic disappeared before verification.");
      f.WriteManifests(); await monitor.PollOnceAsync();
      Require(monitor.Snapshot.LatestFailure is null && f.Job(item)["LastFailure"] is null && f.Requests.Count == 1 && f.ArtifactHashes() == before,
        "Verified manifest repair failed to clear its own error without rerendering.");
    }
    foreach (var incomplete in new[] { "\"AppWorkshop\" {}",
      $"\"AppWorkshop\" {{ \"WorkshopItemsInstalled\" {{ \"{item.WorkshopId}\" {{ }} }} }}",
      $"\"AppWorkshop\" {{ \"WorkshopItemsInstalled\" {{ \"{item.WorkshopId}\" {{ \"manifest\" \"0\" }} }} }}",
      $"\"AppWorkshop\" {{ \"WorkshopItemsInstalled\" {{ \"{item.WorkshopId}\" {{ \"manifest\" \"123456\" }} }} \"WorkshopItemDetails\" {{ \"{item.WorkshopId}\" {{ }} }} }}" })
    {
      File.WriteAllText(f.Manifest(item), incomplete); await monitor.PollOnceAsync();
      Require(f.Requests.Count == 1 && monitor.Snapshot.CompletedCount == 1 && monitor.Snapshot.LatestFailure is null &&
        monitor.Snapshot.Phase == WallpaperAutoRenderPhase.WaitingStable && f.ArtifactHashes() == before,
        "A rebuilding or incomplete manifest was taken as a complete project, invalidated cache or became a permanent failure.");
    }
    f.WriteManifests(); await monitor.PollOnceAsync(); f.Clock.Advance(20); await monitor.PollOnceAsync();
    f.DiscoveryFailure = new IOException("private discovery unavailable"); await monitor.PollOnceAsync();
    Require(monitor.Snapshot.LatestFailure == "private discovery unavailable", "Discovery failure was not shown.");
    f.DiscoveryFailure = null; f.Clock.Advance(30); await monitor.PollOnceAsync();
    Require(monitor.Snapshot.LatestFailure is null && f.Requests.Count == 1, "Recovered discovery retained a stale global failure.");
  }
  private static async Task IndependentLibraries(string root)
  {
    await using var f = new Fixture(root, "independent"); var held = f.Add("held", "13501"); var available = f.Add("available", "13502");
    f.WriteManifests(); var monitor = f.Monitor();
    using (new FileStream(f.Manifest(held), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
      await monitor.PollOnceAsync(); f.Clock.Advance(20); await monitor.PollOnceAsync();
      Require(f.Requests.Count == 1 && f.Requests[0].Item.WorkshopId == available.WorkshopId && monitor.Snapshot.CompletedCount == 1 &&
        monitor.Snapshot.LatestFailure is null, "One locked Steam manifest blocked another library or produced a permanent error.");
    }
    await monitor.PollOnceAsync(); f.Clock.Advance(20); await monitor.PollOnceAsync();
    Require(f.Requests.Count == 2 && monitor.Snapshot.CompletedCount == 2 && monitor.Snapshot.LatestFailure is null,
      "Previously locked library failed to resume independently.");
  }
  private static async Task PersistedRecovery(string root)
  {
    await using var f = new Fixture(root, "persisted"); var good = f.Add("first-steam-library", "14001");
    var unrelated = f.Add("second-steam-library", "14002"); f.WriteManifests(); f.FailProject = unrelated.WorkshopId;
    var monitor = f.Monitor(); await monitor.PollOnceAsync(); f.Clock.Advance(20);
    await monitor.PollOnceAsync(); await monitor.PollOnceAsync();
    Require(f.Requests.Count == 2 && monitor.Snapshot.CompletedCount == 1, "Recovery fixture did not create both independent outcomes.");
    var before = f.ArtifactHashes(); await monitor.DisposeAsync();
    var state = f.State(); var job = Jobs(state).Single(job => job["SourcePath"]!.GetValue<string>() == good.MediaPath);
    var originalKey = job["CompletedKey"]!.GetValue<string>(); var originalFingerprint = job["SourceFingerprint"]!.GetValue<string>();
    job["LastFailure"] = $"The process cannot access the file '{f.Manifest(good)}' because it is being used by another process.";
    job["Failures"] = 1; job["FailedAtUtc"] = f.Clock.UtcNow; job["NextAttemptUtc"] = f.Clock.UtcNow.AddMinutes(20);
    job.Remove("FailureStage"); job.Remove("SteamManifestObserved");
    File.WriteAllText(f.StatePath, state.ToJsonString());
    monitor = f.Monitor();
    using (new FileStream(f.Manifest(good), FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete))
      await monitor.PollOnceAsync();
    var saved = f.Job(good); var failed = f.Job(unrelated);
    Require(saved["LastFailure"] is null && saved["Failures"]!.GetValue<int>() == 0 && saved["CompletedKey"]!.GetValue<string>() == originalKey &&
      saved["SourceFingerprint"]!.GetValue<string>() == originalFingerprint && f.Requests.Count == 2 && f.ArtifactHashes() == before,
      "A12 stale sharing failure was not safely revalidated and persisted, or cache regenerated.");
    Require(failed["LastFailure"]!.GetValue<string>() == "private renderer failed" && monitor.Snapshot.LatestFailure == "private renderer failed",
      "Clearing one recovered Steam error hid an unrelated workshop renderer failure.");
    await monitor.DisposeAsync(); monitor = f.Monitor(); await monitor.PollOnceAsync();
    Require(f.Job(good)["LastFailure"] is null && f.Requests.Count == 2 && monitor.Snapshot.LatestFailure == "private renderer failed",
      "Restart resurrected the cleared error or reset unrelated generation backoff.");
    f.FailProject = null; f.Clock.Advance(30); await monitor.PollOnceAsync();
    Require(monitor.Snapshot.CompletedCount == 2 && monitor.Snapshot.LatestFailure is null && f.Requests.Count == 3,
      "The independent real failure was not cleared after its own successful retry.");
  }
  private static async Task SharedLibrary(string root)
  {
    await using var f = new Fixture(root, "mixed-history");
    var existing = f.Add("library", "15001");
    f.WriteManifests();
    var monitor = f.Monitor();
    await monitor.PollOnceAsync();
    File.Delete(f.Manifest(existing));
    var added = f.Add("library", "15002");
    f.Clock.Advance(30); await monitor.PollOnceAsync();
    f.Items.Reverse();
    f.Clock.Advance(30); await monitor.PollOnceAsync();
    Require(f.Requests.Count == 1 && f.Requests[0].Item == added && monitor.Snapshot.WaitingCount == 1 &&
      monitor.Snapshot.LatestFailure == null && f.Job(existing)["SteamManifestObserved"]!.GetValue<bool>(),
      "An optional missing manifest must not allow the previously verified Steam project to render.");
    f.WriteManifests();
    await monitor.PollOnceAsync(); f.Clock.Advance(20);
    await monitor.PollOnceAsync(); await monitor.PollOnceAsync();
    Require(monitor.Snapshot.CompletedCount == 2 && monitor.Snapshot.WaitingCount == 0,
      "The next scan did not pick up the repaired manifest for both projects.");
  }
  private static async Task RemovedProjects(string root)
  {
    await using var f = new Fixture(root, "removed");
    var good = f.Add("library", "16001"); var failed = f.Add("library", "16002");
    f.WriteManifests(); f.FailProject = failed.WorkshopId;
    var monitor = f.Monitor();
    await monitor.PollOnceAsync(); f.Clock.Advance(20);
    await monitor.PollOnceAsync(); await monitor.PollOnceAsync();
    const string failure = "private renderer failed";
    Require(monitor.Snapshot is { LatestFailure: failure, CompletedCount: 1, QueuedCount: 1 },
      "The private renderer failure was not visible.");
    var hashes = f.ArtifactHashes();
    f.Items.Remove(failed); await monitor.PollOnceAsync();
    Require(monitor.Snapshot is { LatestFailure: null, CompletedCount: 1, QueuedCount: 0 } &&
      f.Job(failed)["LastFailure"]!.GetValue<string>() == failure, "Removing a job erased history or left a stale failure.");
    f.Items.Clear(); await monitor.PollOnceAsync();
    Require(monitor.Snapshot is { LatestFailure: null, CompletedCount: 0, WaitingCount: 0 } &&
      f.Job(good)["CompletedKey"]!.GetValue<string>().Length > 0 && f.ArtifactHashes() == hashes,
      "The empty current queue still counted a removed project or deleted its product.");
    await monitor.DisposeAsync(); monitor = f.Monitor(); await monitor.PollOnceAsync();
    Require(monitor.Snapshot is { LatestFailure: null, CompletedCount: 0, QueuedCount: 0 },
      "Restart resurrected an absent project.");
    f.Items.Add(failed); f.Items.Add(good); await monitor.PollOnceAsync();
    Require(monitor.Snapshot.LatestFailure == failure && f.Requests.Count == 2,
      "Returning before the retry deadline hid a real failure or bypassed retry backoff.");
    f.FailProject = null;
    f.Clock.Advance(30); await monitor.PollOnceAsync();
    Require(f.Requests.Count == 2, "The returned source was trusted without fresh stable observations.");
    f.Clock.Advance(20); await monitor.PollOnceAsync(); await monitor.PollOnceAsync();
    Require(monitor.Snapshot is { LatestFailure: null, CompletedCount: 2, QueuedCount: 0 } &&
      f.Requests.Count == 3 && f.Requests[^1].Item == failed, "Only the returned failed project should have regenerated.");
    monitor.UpdateOptions(new(Enabled: false, GenerateVideo: false, AutoCatalog: true));
    f.Items.Clear(); await monitor.PollOnceAsync();
    Require(monitor.Snapshot is { Phase: WallpaperAutoRenderPhase.Disabled, CompletedCount: 0, LatestFailure: null },
      "Catalog-only scans retained old queue counts.");
  }
  private sealed class Clock : IWallpaperAutoRenderClock
  {
    public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UtcNow;
    public void Advance(int seconds) => UtcNow = UtcNow.AddSeconds(seconds);
    public Task DelayAsync(TimeSpan time, CancellationToken token) => Task.Delay(time, token);
  }
  private sealed class Fixture : IAsyncDisposable
  {
    public Fixture(string root, string name) { Root = Path.Combine(root, name); Directory.CreateDirectory(Root); }
    public string Root { get; } public string Cache => Path.Combine(Root, "cache"); public string StatePath => Path.Combine(Cache, "auto-render-state.json");
    public Clock Clock { get; } = new(); public List<WallpaperEngineItem> Items { get; } = new();
    public List<WallpaperAutoRenderRequest> Requests { get; } = new(); private readonly List<WallpaperAutoRenderMonitor> _monitors = new();
    public Exception? DiscoveryFailure { get; set; } public string? FailProject { get; set; }
    public WallpaperEngineItem Add(string steam, string id)
    {
      var workshop = Path.Combine(Root, steam, "steamapps", "workshop", "content", "431960"); var project = Path.Combine(workshop, id);
      Directory.CreateDirectory(project); var media = Path.Combine(project, "scene.pkg"); File.WriteAllText(media, "private source " + id);
      File.WriteAllText(Path.Combine(project, "project.json"), "{\"type\":\"scene\"}");
      var item = new WallpaperEngineItem(id, "private " + id, workshop, project, "scene.pkg", media, WallpaperKind.Scene, new FileInfo(media).Length);
      Items.Add(item); return item;
    }
    public string Manifest(WallpaperEngineItem item) => Path.Combine(Directory.GetParent(item.WorkshopRoot)!.Parent!.FullName, "appworkshop_431960.acf");
    public void WriteManifests()
    {
      foreach (var group in Items.GroupBy(Manifest))
      {
        var entries = string.Join(" ", group.Select(item => $"\"{item.WorkshopId}\" {{ \"manifest\" \"123456\" }}"));
        File.WriteAllText(group.Key, $"\"AppWorkshop\" {{ \"WorkshopItemsInstalled\" {{ {entries} }} \"WorkshopItemDetails\" {{ {entries} }} }}");
      }
    }
    public WallpaperAutoRenderMonitor Monitor()
    {
      var monitor = new WallpaperAutoRenderMonitor(Cache, token =>
      { token.ThrowIfCancellationRequested(); return DiscoveryFailure is null ? Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(Items) : Task.FromException<IReadOnlyList<WallpaperEngineItem>>(DiscoveryFailure); },
      (request, _, token) =>
      {
        token.ThrowIfCancellationRequested(); Requests.Add(request);
        if (request.Item.WorkshopId == FailProject) throw new IOException("private renderer failed");
        var output = Path.Combine(Cache, request.SourceFingerprint + ".png");
        // Private fake renderer bytes only exercise the durable queue's exact
        // artifact hash contract; they are never decoded or presented as media.
        var bytes = Encoding.UTF8.GetBytes("private generated fixture " + request.SourceFingerprint); File.WriteAllBytes(output, bytes);
        return Task.FromResult(new WallpaperAutoRenderResult(new[] { new WallpaperAutoRenderArtifact(output, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))) }));
      }, new(GenerateVideo: false), Clock); _monitors.Add(monitor); return monitor;
    }
    public JsonNode State() => JsonNode.Parse(File.ReadAllBytes(StatePath))!;
    public JsonObject Job(WallpaperEngineItem item) => Jobs(State()).Single(job => job["SourcePath"]!.GetValue<string>() == item.MediaPath);
    public string ArtifactHashes() => string.Join("|", Directory.GetFiles(Cache, "*.png").Order().Select(file => Path.GetFileName(file) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))));
    public async ValueTask DisposeAsync() { foreach (var monitor in _monitors) await monitor.DisposeAsync(); }
  }
  private static IEnumerable<JsonObject> Jobs(JsonNode state) => state["Jobs"]!.AsArray().Select(job => job!.AsObject());
  private static void Busy(Action action) => Rejected<SteamWorkshopBusyException>(action);
  private static void Rejected<T>(Action action) where T : Exception
  { try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected refusal: " + typeof(T).Name); }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
