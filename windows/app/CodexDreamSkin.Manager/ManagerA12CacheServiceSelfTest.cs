using System.Security.Cryptography;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal static class ManagerA12CacheServiceSelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "a12-cache-service-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root); SettingsStore.EnsureNoReparsePoints(root);
    var context = SynchronizationContext.Current; SynchronizationContext.SetSynchronizationContext(null);
    try
    {
      VerifyAsync(runtime, root).GetAwaiter().GetResult();
      File.WriteAllText(Path.Combine(Path.GetTempPath(), "codex-a12-cache-service-self-test.log"),
        "PASS asynchronous preparation/inspection/source-video gate, exact byte preservation, active/fallback/saved protection, awaited shutdown cancellation\r\n" +
        "PASS held native Apply permits background cache reads; cleanup queued before pin registration protects loaded source; cancelled Apply releases only its loading pin\r\n");
    }
    finally { SynchronizationContext.SetSynchronizationContext(context); }
  }

  private static async Task VerifyAsync(RuntimeProvisioner runtime, string root)
  {
    var native = Path.Combine(root, "native"); var media = Path.Combine(native, "scene-renders"); Directory.CreateDirectory(media);
    var first = Image(media, 20); var second = Image(media, 80); var unused = Image(media, 140); var saved = Image(media, 220);
    var store = new NativeSceneThemeStore(Path.Combine(native, "saved-scenes")); store.Save("private saved fixture", saved);
    var entered = Signal(); var finish = Signal(); var host = new Host();
    using var service = new DreamSkinService(runtime, (_, args, _) =>
    {
      var action = args[args.ToList().IndexOf("-Action") + 1];
      object result = action switch
      {
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "fake", "ChatGPT.exe") } },
        "SetWallpaper" => new { themeId = "fixture", name = "fixture", mediaType = "image", mediaPath = args[args.ToList().IndexOf("-Path") + 1] },
        "Pause" => new { paused = true },
        _ => throw new InvalidOperationException("Unexpected process command in cache fixture: " + action),
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(result), ""));
    }, host, native, () => false, async (_, token) =>
    { entered.TrySetResult(); await finish.Task.WaitAsync(token); return first; });

    var reading = service.ReadGeneratedImageAsync("private sentinel", CancellationToken.None);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var inspection = service.InspectCacheAsync(Array.Empty<string>());
    Require(!inspection.IsCompleted, "Cache inspection ran during a tracked preparation.");
    var source = VideoSource(root);
    var preserved = service.GenerateWallpaperMediaAsync(new(source, new string('a', 64), true, 10), new Progress<WallpaperAutoRenderProgress>(), CancellationToken.None);
    Require(!preserved.IsCompleted && !Directory.Exists(Path.Combine(native, "source-videos")), "Source-video preservation bypassed the maintenance gate.");
    finish.TrySetResult(); await reading; await inspection;
    var original = await preserved;
    Require(original.Artifacts.Count == 1 && File.ReadAllBytes(source.MediaPath).SequenceEqual(File.ReadAllBytes(original.Artifacts[0].Path)),
      "Gated original-video preparation changed source bytes.");
    await service.ApplySelectionAsync(Item(first), new(25, WallpaperFitMode.Fill));
    await service.ApplySelectionAsync(Item(second), new(25, WallpaperFitMode.Fill));

    // Queue cleanup while Apply is itself waiting for the cache gate. Its
    // protection must be sampled after it acquires that gate, otherwise it
    // misses the pin which the preceding Apply waiter is about to register.
    var loading = Image(media, 160);
    entered = Signal(); finish = Signal();
    reading = service.ReadGeneratedImageAsync("hold before apply", CancellationToken.None);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    host.Hold(); var applying = service.ApplySelectionAsync(Item(loading), new(25, WallpaperFitMode.Fill));
    var cleaning = service.CleanCacheAsync(Array.Empty<string>(), null);
    Require(!cleaning.IsCompleted, "Cleanup bypassed the existing preparation gate.");
    finish.TrySetResult(); await reading; await host.Entered.WaitAsync(TimeSpan.FromSeconds(5));
    try
    {
      var backgroundRead = await service.ReadGeneratedImageAsync("sync during native loading", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
      Require(backgroundRead == first && !applying.IsCompleted, "Native loading still blocked background cache synchronization.");
      var duringApply = await cleaning.WaitAsync(TimeSpan.FromSeconds(5));
      Require(File.Exists(loading.Path) && !duringApply.DeletedPaths.Contains(loading.Path), "Queued cleanup missed the newly registered loading pin.");
    }
    finally { host.Release(); await applying; }
    var clean = await cleaning;
    Require(File.Exists(first.Path) && File.Exists(second.Path) && File.Exists(saved.Path) && !File.Exists(unused.Path) &&
      clean.DeletedPaths.Contains(unused.Path), "Service failed to protect current, fallback or saved-theme media.");
    Require(File.Exists(source.MediaPath), "Maintenance deleted a source project video.");

    var cancelledImage = Image(media, 190);
    using (var cancellation = new CancellationTokenSource())
    {
      host.Hold(); applying = service.ApplySelectionAsync(Item(cancelledImage), new(25, WallpaperFitMode.Fill), cancellation.Token);
      await host.Entered.WaitAsync(TimeSpan.FromSeconds(5));
      var whileLoading = await service.CleanCacheAsync(Array.Empty<string>(), null).WaitAsync(TimeSpan.FromSeconds(5));
      Require(File.Exists(cancelledImage.Path) && !whileLoading.DeletedPaths.Contains(cancelledImage.Path), "Cleanup removed a pending native load.");
      cancellation.Cancel(); await Cancelled(applying);
    }
    var afterCancellation = await service.CleanCacheAsync(Array.Empty<string>(), null);
    Require(!File.Exists(cancelledImage.Path) && afterCancellation.DeletedPaths.Contains(cancelledImage.Path) &&
      File.Exists(loading.Path) && File.Exists(second.Path) && File.Exists(saved.Path),
      "Cancelled native loading retained its pin or lost active/fallback/saved protection.");

    // A queued operation must honor cancellation while waiting for the gate.
    entered = Signal(); finish = Signal();
    var pending = service.ReadGeneratedImageAsync("second sentinel", CancellationToken.None); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var queued = service.InspectCacheAsync(Array.Empty<string>());
    await service.ShutdownMediaPreparationAsync().WaitAsync(TimeSpan.FromSeconds(5));
    await Cancelled(pending); await Cancelled(queued);
  }
  private static WallpaperItem Item(WallpaperRenderedScene scene) => new(scene.Path, "private", ".PNG", WallpaperKind.Image,
    new FileInfo(scene.Path).Length, DateTime.UtcNow);
  private static WallpaperRenderedScene Image(string root, int value)
  {
    var temporary = Path.Combine(root, Guid.NewGuid().ToString("N") + ".png");
    using (var bitmap = new Bitmap(8, 6))
    { using var graphics = Graphics.FromImage(bitmap); graphics.Clear(Color.FromArgb(value, 30, 240 - value)); bitmap.Save(temporary, System.Drawing.Imaging.ImageFormat.Png); }
    var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(temporary))).ToLowerInvariant();
    var path = Path.Combine(root, hash + ".png"); File.Move(temporary, path); return new(path, 8, 6, hash);
  }
  private static WallpaperEngineItem VideoSource(string root)
  {
    var workshop = Path.Combine(root, "steamapps", "workshop", "content", "431960"); var project = Path.Combine(workshop, "123456");
    Directory.CreateDirectory(project); var path = Path.Combine(project, "source.mp4");
    var bytes = new byte[32]; "ftyp"u8.CopyTo(bytes.AsSpan(4)); File.WriteAllBytes(path, bytes);
    return new("123456", "private", workshop, project, "source.mp4", path, WallpaperKind.Video, bytes.Length);
  }
  private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
  private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
  private static async Task Cancelled(Task task)
  { try { await task; } catch (OperationCanceledException) { return; } throw new InvalidOperationException("Cancelled cache preparation completed successfully."); }
  private sealed class Host : IWallpaperHost
  {
    private TaskCompletionSource? _hold;
    private TaskCompletionSource _entered = Signal();
    internal Task Entered => _entered.Task;
    internal void Hold() { _hold = Signal(); _entered = Signal(); }
    internal void Release() => _hold?.TrySetResult();
    public bool IsActive { get; private set; } public bool IsPaused { get; private set; }
    public int RevealPercent { get; private set; } public long ActiveGeneration { get; private set; } public long FallbackGeneration { get; private set; }
    public async Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> clients, CancellationToken token, WallpaperPresentation? presentation = null)
    {
      var held = _hold; _entered.TrySetResult();
      try { if (held is not null) await held.Task.WaitAsync(token); }
      finally { if (ReferenceEquals(held, _hold)) _hold = null; }
      token.ThrowIfCancellationRequested(); FallbackGeneration = ActiveGeneration; ActiveGeneration++; IsActive = true;
    }
    public void SetReveal(int value) => RevealPercent = value;
    public void Pause() { IsPaused = true; IsActive = false; }
    public void Resume() { IsPaused = false; IsActive = true; }
    public void Remove() { IsPaused = IsActive = false; }
    public void Dispose() => Remove();
  }
}
