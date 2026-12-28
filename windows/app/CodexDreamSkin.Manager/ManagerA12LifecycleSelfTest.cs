using System.Security.Cryptography;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// These tests hold the real service cache semaphore through its existing
// injected image reader. They never construct a window, render a scene,
// encode video, contact a network or launch a process.
internal static class ManagerA12LifecycleSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a12-lifecycle-" + Guid.NewGuid().ToString("N"));
    if (!string.Equals(Path.GetPathRoot(root), @"D:\", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
      throw new IOException("Local lifecycle fixtures must stay on D:.");
    Directory.CreateDirectory(root); var context = SynchronizationContext.Current; var report = new List<string>();
    try
    {
      SynchronizationContext.SetSynchronizationContext(null);
      ManagerModuleSelfTest.RunAsync(Path.Combine(root, "modules")).GetAwaiter().GetResult();
      report.Add("PASS settings rollback, isolated listings, statusbar ownership and playback outcomes");
      ManagerLibraryScanSelfTest.Run(runtime, Path.Combine(root, "paired-scans"));
      report.Add("PASS indexed group switching, independent filtered editor, expiry, edits, failure fallback and superseded requests");
      StablePoll(runtime, Path.Combine(root, "stable-status"));
      report.Add("PASS stable playback polls emit no property changes or library scans");
      MissingVideo(runtime, Path.Combine(root, "missing-video")).GetAwaiter().GetResult();
      report.Add("PASS held generated-video lookup blocks cleanup and update reservation / no scan or deletion / missing result releases guards / later real private-cache cleanup succeeds");
      CancelledPreview(runtime, Path.Combine(root, "preview-cancel")).GetAwaiter().GetResult();
      report.Add("PASS queued preview cancellation releases library-operation guard without releasing somebody else's cache gate / holder failure releases the real semaphore");
      Shutdown(runtime, Path.Combine(root, "shutdown")).GetAwaiter().GetResult();
      report.Add("PASS shutdown cancels held reader and queued video/cache operations, awaits reader finally and never deadlocks / no native calls or media deletion");
      SavedThemeRequests(runtime, Path.Combine(root, "saved-theme")).GetAwaiter().GetResult();
      report.Add("PASS concurrent saved-theme reads block maintenance/update until both finish / old completion cannot replace latest selection / latest success and failure release guard / no Apply");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(context);
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a12-lifecycle-self-test.log"), report);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(root).StartsWith("codex-a12-lifecycle-", StringComparison.Ordinal), "Unexpected lifecycle cleanup root.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void StablePoll(RuntimeProvisioner runtime, string root)
  {
    using var fixture = new Fixture(runtime, root);
    var model = fixture.Model;
    model.RefreshStatus();
    var changes = new List<string?>();
    model.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
    for (int i = 0; i < 10; i++) model.RefreshStatus();
    Require(changes.Count == 0 && fixture.Scans == 0, "Redundant status polling: " + string.Join(", ", changes));
    fixture.AssertSettings(); fixture.AssertNoNativeCalls();
  }

  private static async Task MissingVideo(RuntimeProvisioner runtime, string root)
  {
    using var fixture = new Fixture(runtime, root);
    var model = fixture.Model; var before = model.DraftPresentation;
    var held = fixture.Service.ReadGeneratedImageAsync(fixture.Scene.Item.Path, CancellationToken.None);
    await fixture.Reader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    var importing = model.ImportGeneratedVideoAsync(fixture.Scene);
    try
    {
      Require(!importing.IsCompleted && !model.CanManageCache && !model.CanReserveUpdate && !model.ReserveUpdate(),
        "In-flight generated-video lookup did not block cache maintenance/update reservation.");
      var scans = fixture.Scans; var message = model.Message; var summary = model.CacheResult;
      await model.CleanCacheAsync().WaitAsync(TimeSpan.FromSeconds(3));
      Require(fixture.Scans == scans && model.CacheResult == summary && !model.IsCacheBusy && model.Message == message,
        "Blocked cleanup still entered the library scan or changed user status.");
      fixture.AssertCache(); fixture.AssertSettings(); fixture.AssertNoNativeCalls();
      fixture.Reader.Release(); await held.WaitAsync(TimeSpan.FromSeconds(3)); await importing.WaitAsync(TimeSpan.FromSeconds(5));
      Require(model.CanManageCache && model.CanReserveUpdate && !model.IsUpdateReserved && model.Message.Contains("尚未生成", StringComparison.Ordinal) &&
        !model.IsErrorMessage && model.DraftPresentation == before, "Missing cached video leaked its operation guard or changed the draft.");
      fixture.AssertCache(); fixture.AssertSettings(); fixture.AssertNoNativeCalls();
      // This file really is reclaimable. Its earlier survival must result from
      // the guard, not from accidentally building a permanently protected file.
      await model.RefreshCacheAsync().WaitAsync(TimeSpan.FromSeconds(5));
      Require(model.HasCleanupPreview && File.Exists(fixture.CacheFile), "Cleanup preview deleted data or offered no confirmation.");
      await model.CleanCacheAsync().WaitAsync(TimeSpan.FromSeconds(5));
      Require(!File.Exists(fixture.CacheFile) && fixture.Scans == scans + 2 && !model.IsCacheBusy,
        "Cleanup remained blocked after the lookup finished, or fixture media was not a real candidate.");
      fixture.AssertSettings(); fixture.AssertNoNativeCalls();
    }
    finally { fixture.Reader.Release(); await Finish(held); await Finish(importing); }
  }

  private static async Task CancelledPreview(RuntimeProvisioner runtime, string root)
  {
    using var fixture = new Fixture(runtime, root);
    var held = fixture.Service.ReadGeneratedImageAsync(fixture.Scene.Item.Path, CancellationToken.None);
    await fixture.Reader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    using var cancellation = new CancellationTokenSource();
    var preview = fixture.Model.ResolvePreviewSourceAsync(fixture.Scene.Item, cancellation.Token);
    Require(!preview.IsCompleted && !fixture.Model.CanManageCache && !fixture.Model.CanReserveUpdate,
      "Queued preview lookup was not tracked as a library operation.");
    cancellation.Cancel(); await Cancelled(preview);
    Require(fixture.Model.CanManageCache && fixture.Model.CanReserveUpdate && !held.IsCompleted,
      "Cancelled preview retained a guard or incorrectly completed the separate cache holder.");
    fixture.Reader.Fail(new IOException("private-reader-failure"));
    try { await held.WaitAsync(TimeSpan.FromSeconds(3)); throw new InvalidOperationException("Reader failure was swallowed."); }
    catch (IOException error) { Require(error.Message == "private-reader-failure", "Unexpected reader error."); }
    Require(await fixture.Service.ReadGeneratedVideoPathAsync(fixture.Scene.Item.Path, 10, CancellationToken.None)
      .WaitAsync(TimeSpan.FromSeconds(3)) is null, "Failed cache holder stranded the real semaphore.");
    await fixture.Service.ShutdownMediaPreparationAsync().WaitAsync(TimeSpan.FromSeconds(3));
    Require(fixture.Reader.FinallyCount == 1, "Failed reader did not run its cleanup exactly once.");
    fixture.AssertCache(); fixture.AssertSettings(); fixture.AssertNoNativeCalls();
  }

  private static async Task Shutdown(RuntimeProvisioner runtime, string root)
  {
    using var fixture = new Fixture(runtime, root);
    var held = fixture.Service.ReadGeneratedImageAsync(fixture.Scene.Item.Path, CancellationToken.None);
    await fixture.Reader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    var importing = fixture.Model.ImportGeneratedVideoAsync(fixture.Scene);
    var inspection = fixture.Service.InspectCacheAsync(Array.Empty<string>());
    Require(!importing.IsCompleted && !inspection.IsCompleted, "Shutdown fixture did not queue behind the held cache gate.");
    await fixture.Model.StopAutoRenderAsync().WaitAsync(TimeSpan.FromSeconds(5));
    await importing.WaitAsync(TimeSpan.FromSeconds(3)); await Cancelled(held); await Cancelled(inspection);
    Require(fixture.Reader.FinallyCount == 1 && !fixture.Model.IsCacheBusy && !fixture.Model.IsUpdateReserved,
      "Shutdown returned before reader cleanup or left a reservation behind.");
    await Cancelled(fixture.Service.ReadGeneratedImageAsync(fixture.Scene.Item.Path, CancellationToken.None));
    Require(fixture.Reader.Calls == 1, "Shutdown allowed a new cache operation to start.");
    fixture.AssertCache(); fixture.AssertSettings(); fixture.AssertNoNativeCalls();
  }

  private static async Task SavedThemeRequests(RuntimeProvisioner runtime, string root)
  {
    using var fixture = new Fixture(runtime, root);
    var first = fixture.HoldTheme("first"); var latest = fixture.HoldTheme("latest");
    var one = fixture.Model.SelectSavedThemeAsync(new SavedTheme("first", "first", WallpaperKind.Image));
    var two = fixture.Model.SelectSavedThemeAsync(new SavedTheme("latest", "latest", WallpaperKind.Image));
    Require(!one.IsCompleted && !two.IsCompleted && !fixture.Model.CanManageCache && !fixture.Model.CanReserveUpdate,
      "Saved-theme reads did not block cleanup/update.");
    var scans = fixture.Scans; await fixture.Model.CleanCacheAsync();
    Require(scans == fixture.Scans, "Saved-theme lookup did not prevent maintenance scan."); fixture.AssertCache();
    first.SetResult(fixture.ThemeResult("first")); await one.WaitAsync(TimeSpan.FromSeconds(3));
    Require(fixture.Model.SelectedWallpaper is null && !fixture.Model.CanManageCache && !fixture.Model.CanReserveUpdate,
      "Old saved-theme response replaced the latest request or released its guard.");
    latest.SetResult(fixture.ThemeResult("latest")); await two.WaitAsync(TimeSpan.FromSeconds(3));
    Require(fixture.Model.SelectedWallpaper?.Name == "latest" && fixture.Model.CanManageCache && fixture.Model.CanReserveUpdate,
      "Latest saved-theme result was not selected or leaked a library operation.");
    await Until(() => fixture.Model.SelectedWallpaper?.Thumbnail is not null);
    var selection = fixture.Model.SelectedWallpaper; var draft = fixture.Model.DraftPresentation;
    var failed = fixture.HoldTheme("failed"); var failure = fixture.Model.SelectSavedThemeAsync(new SavedTheme("failed", "failed", WallpaperKind.Image));
    Require(!fixture.Model.CanManageCache && !fixture.Model.CanReserveUpdate, "Failing saved-theme operation was not reserved while pending.");
    failed.SetException(new IOException("private saved theme read failed")); await failure.WaitAsync(TimeSpan.FromSeconds(3));
    Require(fixture.Model.CanManageCache && fixture.Model.CanReserveUpdate && ReferenceEquals(fixture.Model.SelectedWallpaper, selection) &&
      fixture.Model.DraftPresentation == draft && fixture.Model.IsErrorMessage && fixture.Model.Message.Contains("private saved theme", StringComparison.Ordinal),
      "Saved-theme failure leaked a guard or replaced the current draft.");
    fixture.AssertCache(); fixture.AssertSettings(); fixture.AssertNoNativeCalls();
  }

  private sealed class ReadGate
  {
    public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<WallpaperRenderedScene?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Calls, FinallyCount;
    public async Task<WallpaperRenderedScene?> Read(string path, CancellationToken token)
    {
      Interlocked.Increment(ref Calls); Entered.TrySetResult();
      try { return await _completion.Task.WaitAsync(token).ConfigureAwait(false); }
      finally { Interlocked.Increment(ref FinallyCount); }
    }
    public void Release() => _completion.TrySetResult(null);
    public void Fail(Exception error) => _completion.TrySetException(error);
  }
  private sealed class Fixture : IDisposable
  {
    public readonly ReadGate Reader = new();
    public readonly FakeHost Host = new();
    public readonly DreamSkinService Service;
    public readonly ManagerViewModel Model;
    public readonly SettingsStore Store;
    public readonly WallpaperCard Scene;
    public readonly string CacheFile;
    public int Scans;
    private readonly byte[] _cacheBytes, _settingsBytes;
    private readonly string _themeImage;
    private readonly Dictionary<string, TaskCompletionSource<ProcessResult>> _themes = new(StringComparer.Ordinal);
    private readonly List<string> _commands = new();
    public Fixture(RuntimeProvisioner runtime, string root)
    {
      Directory.CreateDirectory(root); var cache = Path.Combine(root, "native-cache");
      Directory.CreateDirectory(Path.Combine(cache, "scene-renders")); var library = Path.Combine(root, "library"); Directory.CreateDirectory(library);
      _themeImage = Path.Combine(root, "private-theme.png");
      using (var image = new System.Drawing.Bitmap(32, 18))
      {
        using var graphics = System.Drawing.Graphics.FromImage(image); graphics.Clear(System.Drawing.Color.Teal);
        image.Save(_themeImage, System.Drawing.Imaging.ImageFormat.Png);
      }
      _cacheBytes = File.ReadAllBytes(_themeImage);
      CacheFile = Path.Combine(cache, "scene-renders", ".render-" + Guid.NewGuid().ToString("N") + ".tmp.png");
      File.WriteAllBytes(CacheFile, _cacheBytes); File.SetLastWriteTimeUtc(CacheFile, DateTime.UtcNow.AddDays(-3));
      var workshop = Path.Combine(root, "Steam", "steamapps", "workshop", "content", "431960");
      var source = Path.Combine(workshop, "123456", "scene.pkg");
      Scene = new WallpaperCard(new WallpaperItem(source, "private scene", ".PKG", WallpaperKind.Scene, 0, DateTime.UtcNow,
        WallpaperSource.WallpaperEngine, new WallpaperEngineReference { WorkshopId = "123456", WorkshopRoot = workshop, RelativePath = "scene.pkg", Name = "private scene" }));
      Store = new SettingsStore(Path.Combine(root, "settings.json")); Store.Save(new AppSettings { LibraryPath = library });
      _settingsBytes = File.ReadAllBytes(Store.SettingsPath);
      Service = new DreamSkinService(runtime, (script, arguments, token) =>
      {
        Require(script == runtime.ManagerCommandScript, "Lifecycle fixture attempted a launcher or renderer script.");
        var action = Argument(arguments, "-Action"); _commands.Add(action);
        Require(action == "ReadTheme", "Lifecycle fixture attempted a non-read command: " + action);
        var id = Argument(arguments, "-ThemeId");
        Require(_themes.TryGetValue(id, out var completion), "Unexpected saved theme in lifecycle fixture.");
        return completion!.Task.WaitAsync(token);
      }, Host, cache, () => false, Reader.Read);
      Model = new ManagerViewModel(Service, Store, enableStartupIntegration: false,
        loadLibrary: (_, _, token) =>
        {
          token.ThrowIfCancellationRequested(); Interlocked.Increment(ref Scans);
          return Task.FromResult<IReadOnlyList<WallpaperItem>>(Array.Empty<WallpaperItem>());
        });
      Require(Host.RevealCalls == 1 && Model.CanManageCache && Model.CanReserveUpdate, "Fixture began with a live operation or unavailable lifecycle guard.");
    }
    public TaskCompletionSource<ProcessResult> HoldTheme(string id)
    { var gate = new TaskCompletionSource<ProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously); _themes.Add(id, gate); return gate; }
    public ProcessResult ThemeResult(string id) => new(0, JsonSerializer.Serialize(new { themeId = id, name = id, mediaType = "image", mediaPath = _themeImage }), "");
    public void AssertCache() => Require(File.Exists(CacheFile) && File.ReadAllBytes(CacheFile).SequenceEqual(_cacheBytes), "A protected in-flight operation lost its cache file.");
    public void AssertSettings() => Require(File.ReadAllBytes(Store.SettingsPath).SequenceEqual(_settingsBytes), "Read-only/failed operation changed library settings.");
    public void AssertNoNativeCalls() => Require(Host.RevealCalls == 1 && Host.LiveCalls == 0 && _commands.All(command => command == "ReadTheme"),
      "Lifecycle operation applied wallpaper, changed native state or invoked a real integration.");
    public void Dispose()
    {
      Reader.Release(); foreach (var item in _themes.Values) item.TrySetCanceled();
      try { Service.ShutdownMediaPreparationAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
      catch (OperationCanceledException) { }
      Model.Dispose();
    }
  }
  private sealed class FakeHost : IWallpaperHost
  {
    public int RevealCalls, LiveCalls;
    public bool IsActive => false;
    public bool IsPaused => false;
    public int RevealPercent { get; private set; } = 25;
    public Task ApplyAsync(string mediaPath, WallpaperKind kind, IReadOnlyCollection<string> officialExecutables, CancellationToken token,
      WallpaperPresentation? presentation = null) { LiveCalls++; throw new InvalidOperationException("Lifecycle fixture must never apply."); }
    public void SetReveal(int percent) { RevealCalls++; RevealPercent = percent; }
    public void Pause() { LiveCalls++; }
    public void Resume() { LiveCalls++; }
    public void Remove() { LiveCalls++; }
    public void Dispose() { }
  }
  private static string Argument(IReadOnlyList<string> arguments, string name)
  { for (var index = 0; index + 1 < arguments.Count; index++) if (arguments[index] == name) return arguments[index + 1]; throw new InvalidOperationException("Missing fixture argument: " + name); }
  private static async Task Cancelled(Task task)
  { try { await task.WaitAsync(TimeSpan.FromSeconds(3)); } catch (OperationCanceledException) { return; } throw new InvalidOperationException("Expected lifecycle cancellation was not observed."); }
  private static async Task Finish(Task task)
  { try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { } }
  private static async Task Until(Func<bool> condition)
  { var end = DateTime.UtcNow.AddSeconds(10); while (!condition()) { if (DateTime.UtcNow >= end) throw new TimeoutException("Private lifecycle thumbnail did not finish."); await Task.Delay(10); } }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
