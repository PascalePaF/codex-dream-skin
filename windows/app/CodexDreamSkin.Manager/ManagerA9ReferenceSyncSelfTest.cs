using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using Imaging = System.Windows.Media.Imaging;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// Private valid PNGs, a private Workshop-shaped directory and fake native/process
// boundaries exercise the real settings transaction and completion callbacks.
internal static class ManagerA9ReferenceSyncSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var context = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var root = Path.Combine(Path.GetTempPath(), "codex-a9-reference-sync-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root); var report = new List<string>();
    try
    {
      CheckRetryWhileApplying(runtime, Path.Combine(root, "retry"), report);
      CheckRemovalAfterFailure(runtime, Path.Combine(root, "removed-after-failure"), report);
      CheckRemovalDuringRead(runtime, Path.Combine(root, "removed-during-read"), report);
      CheckTemporarilyUnreadableCache(runtime, Path.Combine(root, "unreadable-cache"), report);
      CheckSilentRefreshRetry(runtime, Path.Combine(root, "refresh-retry"), report);
      CheckCoalescedCompletion(runtime, Path.Combine(root, "coalesced"), report);
      CheckSquareCoverReplacement(runtime, Path.Combine(root, "square-cover"), report);
      report.Add("PASS no monitor, renderer, official client, desktop window, user media or real settings used");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a9-reference-sync-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(context);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(root).StartsWith("codex-a9-reference-sync-", StringComparison.Ordinal), "Unexpected fixture cleanup path.");
      SettingsStore.EnsureNoReparsePoints(root); Directory.Delete(root, recursive: true);
    }
  }

  private static void CheckRetryWhileApplying(RuntimeProvisioner runtime, string root, List<string> report)
  {
    using var fixture = new Fixture(runtime, root);
    var model = fixture.Model; var sceneCard = fixture.SceneCard;
    var groups = JsonSerializer.Serialize(fixture.ReadSettings().LibraryGroups);
    fixture.Host.Hold();
    var applying = model.ApplyAsync(); Pump(fixture.Host.Entered); Drain();
    model.RevealPercent = 41;
    model.ReportError(new IOException("保留用户当前的操作提示"));
    var baseline = UiState.Read(fixture);
    Require(model.IsApplying && model.ApplyProgress < 100, "The isolation fixture did not hold a real Apply operation.");
    var original = File.ReadAllBytes(fixture.Store.SettingsPath);
    try
    {
      using (new FileStream(fixture.Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        Pump(model.QueueGeneratedSceneSyncAsync(fixture.EngineItem));
      Require(fixture.ReadCount == 1 && model.GenerationHasError && model.GenerationLastError.Contains("等待同步") &&
        File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(original) &&
        fixture.ReadSettings().WallpaperEngineImports.Single().RenderedImageSha256 == fixture.Old.Sha256,
        "A failed completion write changed the old reference or lost its pending-sync error.");
      baseline.AssertUnchanged(fixture);
      Pump(model.RetryGeneratedSceneSyncAsync()); Pump(model.ThumbnailsReady);
      var saved = fixture.ReadSettings(); var reference = saved.WallpaperEngineImports.Single();
      Require(fixture.ReadCount == 2 && reference.RenderedImagePath == fixture.New.Path &&
        reference.RenderedImageSha256 == fixture.New.Sha256 && reference.RenderedWidth == fixture.New.PixelWidth &&
        reference.RenderedHeight == fixture.New.PixelHeight && !model.GenerationHasError &&
        ReferenceEquals(fixture.SceneCard, sceneCard) && fixture.SceneCard.Item.WallpaperEngineReference?.RenderedImageSha256 == fixture.New.Sha256,
        "Retry did not persist the current full-resolution PNG, clear its error or retain the existing card.");
      Require(JsonSerializer.Serialize(saved.LibraryGroups) == groups &&
        saved.ExtensionData?["fixtureUnrelated"].GetString() == "preserve" &&
        reference.ExtensionData?["fixtureReference"].GetString() == "preserve reference",
        "Reference retry lost group membership or unrelated settings/reference metadata.");
      baseline.AssertUnchanged(fixture);
      var committed = File.ReadAllBytes(fixture.Store.SettingsPath);
      Pump(model.RetryGeneratedSceneSyncAsync());
      Require(fixture.ReadCount == 2 && File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(committed),
        "An empty retry reread the image or rewrote the committed reference.");
      fixture.AssertMediaUnchanged();
      report.Add("PASS locked settings retain old reference and pending error / unlocked retry commits full PNG / card and groups retained / in-flight Apply, newer draft and user message unchanged");
    }
    finally { fixture.Host.Release(); Pump(applying); }
    Require(fixture.Host.ApplyCount == 1 && fixture.Host.Commits == 1, "Reference syncing introduced an extra Apply or prevented the explicit Apply.");
  }

  private static void CheckRemovalAfterFailure(RuntimeProvisioner runtime, string root, List<string> report)
  {
    using var fixture = new Fixture(runtime, root); var model = fixture.Model;
    using (new FileStream(fixture.Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
      Pump(model.QueueGeneratedSceneSyncAsync(fixture.EngineItem));
    Require(model.GenerationHasError && fixture.ReadCount == 1, "The removal fixture did not retain a failed pending synchronization.");
    Pump(model.RemoveLibraryItemAsync(fixture.SceneCard)); Pump(model.ThumbnailsReady);
    model.ReportError(new IOException("移除后保留这条提示")); var baseline = UiState.Read(fixture);
    Pump(model.RetryGeneratedSceneSyncAsync());
    Require(fixture.ReadCount == 1 && !model.GenerationHasError, "Removed pending references were reread or kept a stale sync error.");
    RequireRemoved(fixture); baseline.AssertUnchanged(fixture); fixture.AssertMediaUnchanged();
    report.Add("PASS removing a failed pending reference discards retry before image read, clears its sync error and never recreates the library entry");
  }

  private static void CheckRemovalDuringRead(RuntimeProvisioner runtime, string root, List<string> report)
  {
    using var fixture = new Fixture(runtime, root); var model = fixture.Model;
    var gate = new TaskCompletionSource<WallpaperRenderedScene?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Reader = (_, token) => gate.Task.WaitAsync(token);
    var synchronization = model.QueueGeneratedSceneSyncAsync(fixture.EngineItem);
    try
    {
      PumpUntil(() => fixture.ReadCount == 1);
      Require(!synchronization.IsCompleted, "The read-removal race did not suspend at the asynchronous cache read.");
      Pump(model.RemoveLibraryItemAsync(fixture.SceneCard)); Pump(model.ThumbnailsReady);
      model.ReportError(new IOException("异步读取期间已移除壁纸")); var baseline = UiState.Read(fixture);
      gate.SetResult(fixture.New); Pump(synchronization);
      RequireRemoved(fixture); baseline.AssertUnchanged(fixture);
      Pump(model.QueueGeneratedSceneSyncAsync(fixture.EngineItem)); Pump(model.RetryGeneratedSceneSyncAsync());
      Require(fixture.ReadCount == 1, "A later duplicate completion reread an unimported scene.");
      RequireRemoved(fixture); baseline.AssertUnchanged(fixture); fixture.AssertMediaUnchanged();
      report.Add("PASS removal while cache read is suspended survives late completion and duplicate events / no draft, Apply or user-message mutation");
    }
    finally { gate.TrySetResult(fixture.New); Pump(synchronization); }
  }

  private static void CheckTemporarilyUnreadableCache(RuntimeProvisioner runtime, string root, List<string> report)
  {
    using var fixture = new Fixture(runtime, root); var model = fixture.Model;
    fixture.Reader = (_, token) =>
    {
      token.ThrowIfCancellationRequested();
      return Task.FromResult<WallpaperRenderedScene?>(fixture.ReadCount == 1 ? null : fixture.New);
    };
    model.ReportError(new IOException("缓存暂不可读时保留用户提示")); var baseline = UiState.Read(fixture);
    var saved = File.ReadAllBytes(fixture.Store.SettingsPath);
    Pump(model.QueueGeneratedSceneSyncAsync(fixture.EngineItem));
    Require(fixture.ReadCount == 1 && model.GenerationHasError && model.GenerationLastError.Contains("等待同步") &&
      File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(saved) &&
      fixture.SceneCard.Item.WallpaperEngineReference?.RenderedImageSha256 == fixture.Old.Sha256,
      "A temporarily unreadable cache was treated as synchronized or changed the old reference.");
    baseline.AssertUnchanged(fixture);
    Pump(model.RetryGeneratedSceneSyncAsync()); Pump(model.ThumbnailsReady);
    Require(fixture.ReadCount == 2 && !model.GenerationHasError &&
      fixture.ReadSettings().WallpaperEngineImports.Single().RenderedImageSha256 == fixture.New.Sha256 &&
      fixture.SceneCard.Item.WallpaperEngineReference?.RenderedImageSha256 == fixture.New.Sha256,
      "A null cache result discarded its pending entry instead of retrying successfully.");
    baseline.AssertUnchanged(fixture); fixture.AssertMediaUnchanged();
    report.Add("PASS transient null cache keeps pending synchronization / retry updates settings and card / user message and draft remain unchanged");
  }

  private static void CheckSilentRefreshRetry(RuntimeProvisioner runtime, string root, List<string> report)
  {
    using var fixture = new Fixture(runtime, root); var model = fixture.Model;
    var card = fixture.SceneCard;
    var scans = fixture.ScanCount;
    fixture.NextScanError = new IOException("私有夹具：壁纸库暂时无法扫描。");
    model.ReportError(new IOException("后台刷新失败也保留用户当前提示")); var baseline = UiState.Read(fixture);
    Pump(model.QueueGeneratedSceneSyncAsync(fixture.EngineItem));
    Require(fixture.ReadCount == 1 && fixture.ScanCount == scans + 1 && model.GenerationHasError &&
      fixture.ReadSettings().WallpaperEngineImports.Single().RenderedImageSha256 == fixture.New.Sha256 &&
      ReferenceEquals(fixture.SceneCard, card) && card.Item.WallpaperEngineReference?.RenderedImageSha256 == fixture.Old.Sha256,
      "The fixture did not preserve a successful settings write plus failed card refresh for retry.");
    baseline.AssertUnchanged(fixture);
    var persisted = File.ReadAllBytes(fixture.Store.SettingsPath);
    var modified = File.GetLastWriteTimeUtc(fixture.Store.SettingsPath);
    // Already-committed settings must not be rewritten while retrying the UI
    // refresh. A real Windows sharing lock makes an accidental rewrite fail.
    using (new FileStream(fixture.Store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    { Pump(model.RetryGeneratedSceneSyncAsync()); Pump(model.ThumbnailsReady); }
    Require(fixture.ReadCount == 2 && fixture.ScanCount == scans + 2 && !model.GenerationHasError &&
      ReferenceEquals(fixture.SceneCard, card) && card.Item.WallpaperEngineReference?.RenderedImageSha256 == fixture.New.Sha256 &&
      File.ReadAllBytes(fixture.Store.SettingsPath).SequenceEqual(persisted) && File.GetLastWriteTimeUtc(fixture.Store.SettingsPath) == modified,
      "Silent refresh retry skipped the current-hash card refresh or rewrote already committed settings.");
    baseline.AssertUnchanged(fixture); fixture.AssertMediaUnchanged();
    report.Add("PASS settings save plus silent scan failure retains pending UI refresh / same-hash retry updates the existing card under a settings write lock / no global-message overwrite");
  }

  private static void CheckCoalescedCompletion(RuntimeProvisioner runtime, string root, List<string> report)
  {
    using var fixture = new Fixture(runtime, root); var model = fixture.Model;
    var newest = CreatePng(Path.Combine(root, "rendered"), 384, 216, 103);
    var gate = new TaskCompletionSource<WallpaperRenderedScene?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Reader = (_, token) => fixture.ReadCount == 1 ? gate.Task.WaitAsync(token) : Task.FromResult<WallpaperRenderedScene?>(newest);
    var first = model.QueueGeneratedSceneSyncAsync(fixture.EngineItem);
    try
    {
      PumpUntil(() => fixture.ReadCount == 1);
      var newerEvent = fixture.EngineItem with { Name = "同项目的新一次完成" };
      var queued = model.QueueGeneratedSceneSyncAsync(newerEvent);
      Require(ReferenceEquals(first, queued), "A duplicate project event started concurrent reference transactions.");
      model.ReportError(new IOException("合并队列时保留提示")); var baseline = UiState.Read(fixture);
      gate.SetResult(fixture.New); Pump(first); Pump(model.RetryGeneratedSceneSyncAsync()); Pump(model.ThumbnailsReady);
      Require(fixture.ReadCount == 2 && fixture.ReadSettings().WallpaperEngineImports.Single().RenderedImageSha256 == newest.Sha256 &&
        fixture.SceneCard.Item.WallpaperEngineReference?.RenderedImageSha256 == newest.Sha256 && !model.GenerationHasError,
        "An older completion removed a newer queued event or the newer original image was not synchronized.");
      baseline.AssertUnchanged(fixture); fixture.AssertMediaUnchanged();
      Require(Hash(newest.Path) == newest.Sha256, "Synchronizing a newer reference changed its PNG bytes.");
      report.Add("PASS same-project completion coalescing retains the newer pending event without concurrent reads or lost draft/message state");
    }
    finally { gate.TrySetResult(fixture.New); Pump(first); }
  }

  private static void CheckSquareCoverReplacement(RuntimeProvisioner runtime, string root, List<string> report)
  {
    using var fixture = new Fixture(runtime, root, startWithCover: true);
    var model = fixture.Model; var card = fixture.SceneCard;
    Require(card.Thumbnail is Imaging.BitmapSource { PixelWidth: 128, PixelHeight: 128 } &&
      card.Detail.Contains("完整预览待生成"), "The legacy square-cover fixture was not presented as a pending cover.");
    var baseline = UiState.Read(fixture);
    var unrelated = model.Wallpapers.Single(value => value != card);
    var unrelatedImage = unrelated.Thumbnail;
    Pump(model.QueueGeneratedSceneSyncAsync(fixture.EngineItem)); Pump(model.ThumbnailsReady);
    Require(ReferenceEquals(card, fixture.SceneCard) && ReferenceEquals(unrelated.Thumbnail, unrelatedImage) &&
      card.Thumbnail is Imaging.BitmapSource { PixelWidth: 512, PixelHeight: 288 } &&
      card.Detail.Contains("512 × 288") && !card.Detail.Contains("待生成"),
      "A complete widescreen image did not replace only its square cover while retaining original aspect and card identity.");
    var pixels = new byte[512 * 288 * 4];
    new Imaging.FormatConvertedBitmap((Imaging.BitmapSource)card.Thumbnail!, Media.PixelFormats.Bgra32, null, 0)
      .CopyPixels(pixels, 512 * 4, 0);
    Require(pixels[1] < 5 && pixels[(512 - 1) * 4 + 1] > 249,
      "The replacement thumbnail cropped either horizontal edge of the original composition.");
    baseline.AssertUnchanged(fixture); fixture.AssertMediaUnchanged();
    report.Add("PASS square Workshop cover upgrades to the full 16:9 composition including both edges; only its thumbnail changes; other cards, draft, selection and Apply remain intact");
  }

  private static void RequireRemoved(Fixture fixture)
  {
    var settings = fixture.ReadSettings();
    Require(settings.WallpaperEngineImports.Count == 0 && settings.ExcludedWallpaperKeys.Contains(fixture.EngineItem.MediaPath, StringComparer.OrdinalIgnoreCase) &&
      settings.LibraryGroups.All(group => !group.WallpaperKeys.Contains(fixture.EngineItem.MediaPath, StringComparer.OrdinalIgnoreCase)) &&
      fixture.Model.Wallpapers.All(card => !string.Equals(card.Item.Path, fixture.EngineItem.MediaPath, StringComparison.OrdinalIgnoreCase)),
      "A removed scene reference, exclusion or group membership was restored by background completion.");
  }

  private sealed record UiState(WallpaperCard? Selected, WallpaperPresentation Draft, WallpaperApplyState ApplyState,
    double Progress, bool IsApplying, string Message, bool IsError, int Commands, int HostTouches, int Applies, int Commits)
  {
    public static UiState Read(Fixture fixture) => new(fixture.Model.SelectedWallpaper, fixture.Model.DraftPresentation,
      fixture.Model.ApplyState, fixture.Model.ApplyProgress, fixture.Model.IsApplying, fixture.Model.Message, fixture.Model.IsErrorMessage,
      fixture.Commands.Count, fixture.Host.Touches, fixture.Host.ApplyCount, fixture.Host.Commits);
    public void AssertUnchanged(Fixture fixture)
    {
      var actual = Read(fixture);
      Require(ReferenceEquals(Selected, actual.Selected) && ReferenceEquals(Draft, actual.Draft) && this == actual,
        "Reference completion changed the current draft, Apply, user message or native/process boundary.");
    }
  }

  private sealed class Fixture : IDisposable
  {
    public SettingsStore Store { get; }
    public ManagerViewModel Model { get; }
    public FakeHost Host { get; } = new();
    public WallpaperRenderedScene Old { get; }
    public WallpaperRenderedScene New { get; }
    public WallpaperEngineItem EngineItem { get; }
    public List<string> Commands { get; } = new();
    public int ReadCount { get; private set; }
    public int ScanCount { get; private set; }
    public Exception? NextScanError { get; set; }
    public Func<string, CancellationToken, Task<WallpaperRenderedScene?>> Reader { get; set; }
    private readonly byte[] sourceBytes;
    private readonly int thread = Environment.CurrentManagedThreadId;
    public WallpaperCard SceneCard => Model.Wallpapers.Single(card => card.Item.Path == EngineItem.MediaPath);
    public AppSettings ReadSettings() => new SettingsStore(Store.SettingsPath).Load();
    public Fixture(RuntimeProvisioner runtime, string root, bool startWithCover = false)
    {
      Directory.CreateDirectory(root);
      var images = Path.Combine(root, "rendered"); Directory.CreateDirectory(images);
      Old = CreatePng(images, 256, 144, 15); New = CreatePng(images, 512, 288, 67);
      var workshop = Path.Combine(root, "Steam", "steamapps", "workshop", "content", "431960");
      var project = Path.Combine(workshop, "123456"); Directory.CreateDirectory(project);
      var source = Path.Combine(project, "scene.pkg"); sourceBytes = "Private source fixture, never render"u8.ToArray(); File.WriteAllBytes(source, sourceBytes);
      EngineItem = new WallpaperEngineItem("123456", "私有完整场景", workshop, project, "scene.pkg", source, WallpaperKind.Scene, sourceBytes.Length);
      var reference = new WallpaperEngineReference { WorkshopId = EngineItem.WorkshopId,
        WorkshopRoot = workshop, RelativePath = "scene.pkg", Name = EngineItem.Name,
        ExtensionData = new() { ["fixtureReference"] = JsonSerializer.SerializeToElement("preserve reference") } };
      if (startWithCover) File.Copy(CreatePng(images, 128, 128, 24).Path, Path.Combine(project, "preview.png"));
      else reference = RenderedSceneFiles.Attach(reference, Old);
      var library = Path.Combine(root, "library"); Directory.CreateDirectory(library);
      var local = Path.Combine(library, "正在编辑的壁纸.png"); File.Copy(Old.Path, local);
      var settings = new AppSettings { LibraryPath = library, LocalWallpaperPaths = new() { local }, WallpaperEngineImports = new() { reference },
        ExtensionData = new() { ["fixtureUnrelated"] = JsonSerializer.SerializeToElement("preserve") } };
      var group = WallpaperLibraryState.CreateGroup(settings, "保留分组");
      WallpaperLibraryState.AddToGroup(settings, group.Id, new WallpaperItem(source, reference.Name, ".PKG", WallpaperKind.Scene,
        sourceBytes.Length, File.GetLastWriteTime(source), WallpaperSource.WallpaperEngine, reference));
      Store = new SettingsStore(Path.Combine(root, "settings.json")); Store.Save(settings);
      Reader = (_, token) => { token.ThrowIfCancellationRequested(); return Task.FromResult<WallpaperRenderedScene?>(New); };
      var service = new DreamSkinService(runtime, (script, args, token) =>
      {
        token.ThrowIfCancellationRequested(); Require(script == runtime.ManagerCommandScript, "Unexpected lifecycle script.");
        var action = Argument(args, "-Action"); Commands.Add(action);
        object result = action switch
        {
          "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fake-official", "ChatGPT.exe") } },
          "SetWallpaper" => new { themeId = "private-reference-sync", name = "私有壁纸", mediaType = "image", mediaPath = Argument(args, "-Path") },
          "Pause" => new { paused = true },
          _ => throw new InvalidOperationException("Unexpected reference-sync command: " + action),
        };
        return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(result), ""));
      }, Host, Path.Combine(root, "native-cache"), () => true, (path, token) =>
      {
        Require(Environment.CurrentManagedThreadId == thread && path == EngineItem.MediaPath, "Reference read left the UI owner or read an unrelated source.");
        ReadCount++; return Reader(path, token);
      });
      Model = new ManagerViewModel(service, Store, enableStartupIntegration: false, loadLibrary: (directory, query, token) =>
      {
        ScanCount++;
        if (NextScanError is { } error)
        { NextScanError = null; return Task.FromException<IReadOnlyList<WallpaperItem>>(error); }
        return new WallpaperCatalog().LoadAsync(directory, query, token);
      });
      Pump(Model.InitializeAsync()); Pump(Model.ThumbnailsReady);
      Require(Model.Wallpapers.Count == 2 && Host.Touches == 1 && Commands.Count == 0, "Private fixture initialization changed live state.");
      Model.SelectedWallpaper = Model.Wallpapers.Single(card => card.Item.Path == local);
      Model.RevealPercent = 34; Model.FitMode = WallpaperFitMode.Center;
    }
    public void AssertMediaUnchanged()
    {
      Require(File.ReadAllBytes(EngineItem.MediaPath).SequenceEqual(sourceBytes) && Hash(Old.Path) == Old.Sha256 && Hash(New.Path) == New.Sha256,
        "Reference synchronization modified or deleted a source or rendered image.");
    }
    public void Dispose() { Host.Release(); Pump(Model.ThumbnailsReady); Model.Dispose(); Drain(); }
  }

  private sealed class FakeHost : IWallpaperHost
  {
    private TaskCompletionSource? release;
    private TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Entered => entered.Task;
    public int Touches { get; private set; }
    public int ApplyCount { get; private set; }
    public int Commits { get; private set; }
    public bool IsActive { get; private set; }
    public bool IsPaused => false;
    public int RevealPercent { get; private set; } = 25;
    public WallpaperPresentation Presentation { get; private set; } = WallpaperPresentation.Default;
    public long ActiveGeneration => Commits;
    public void Hold() { release = new(TaskCreationOptions.RunContinuationsAsynchronously); entered = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public void Release() => release?.TrySetResult();
    public async Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> executables,
      CancellationToken token, WallpaperPresentation? presentation = null)
    {
      Touches++; ApplyCount++; Require(kind == WallpaperKind.Image && executables.Count == 1, "Fake host received an unexpected media/client set.");
      entered.TrySetResult(); if (release is not null) await release.Task.WaitAsync(token);
      token.ThrowIfCancellationRequested(); Presentation = presentation ?? WallpaperPresentation.Default;
      RevealPercent = Presentation.RevealPercent; Commits++; IsActive = true;
    }
    public void SetReveal(int percent) { Touches++; RevealPercent = percent; }
    public void Pause() { Touches++; IsActive = false; }
    public void Resume() { Touches++; }
    public void Remove() { Touches++; IsActive = false; }
    public void Dispose() { Release(); }
  }

  private static WallpaperRenderedScene CreatePng(string directory, int width, int height, byte tint)
  {
    var pixels = new byte[width * height * 4];
    for (var offset = 0; offset < pixels.Length; offset += 4)
    { pixels[offset] = tint; pixels[offset + 1] = (byte)(offset / 4 % width * 255L / width); pixels[offset + 2] = 180; pixels[offset + 3] = 255; }
    var bitmap = Imaging.BitmapSource.Create(width, height, 96, 96, Media.PixelFormats.Bgra32, null, pixels, width * 4); bitmap.Freeze();
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
    using (var file = File.Create(temporary)) encoder.Save(file);
    var digest = Hash(temporary); var path = Path.Combine(directory, digest + ".png"); File.Move(temporary, path);
    var result = new WallpaperRenderedScene(path, width, height, digest); RenderedSceneFiles.Validate(result); return result;
  }
  private static string Argument(IReadOnlyList<string> args, string name)
  { var index = args.ToList().IndexOf(name); return index >= 0 && index + 1 < args.Count ? args[index + 1] : throw new InvalidOperationException("Missing private command argument."); }
  private static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant(); }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("A9 reference sync: " + message); }
  private static void Pump(Task task) { PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
  private static void PumpUntil(Func<bool> condition)
  {
    var timer = Stopwatch.StartNew();
    while (!condition()) { if (timer.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("A9 reference synchronization fixture timed out."); Drain(); Thread.Sleep(2); }
  }
  private static void Drain()
  {
    var frame = new DispatcherFrame();
    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame);
  }
}
