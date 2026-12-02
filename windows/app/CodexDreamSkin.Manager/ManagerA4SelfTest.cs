using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal static class ManagerA4SelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var directory = Path.Combine(Path.GetTempPath(), "codex-a4-self-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var previousContext = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(null);
      ApplyTransactionsAsync(runtime, directory).GetAwaiter().GetResult();
      Geometry();
      File.WriteAllText(Path.Combine(Path.GetTempPath(), "codex-a4-self-test.log"),
        "PASS explicit apply snapshots, cancellation, removal, restore, saved preview and image fit\r\n");
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previousContext);
      if (!Path.GetFullPath(directory).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(directory).StartsWith("codex-a4-self-test-", StringComparison.Ordinal) ||
          (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        throw new IOException("Unexpected A4 fixture directory.");
      Directory.Delete(directory, recursive: true);
    }
  }

  private static async Task ApplyTransactionsAsync(RuntimeProvisioner runtime, string root)
  {
    var paths = new[] { Path.Combine(root, "first.png"), Path.Combine(root, "second.png") };
    foreach (var path in paths) File.WriteAllText(path, "private fixture handled by a fake media host");
    WallpaperItem Item(int index) => new(paths[index], "Wallpaper " + index, ".PNG", WallpaperKind.Image, 10, DateTime.UtcNow);
    var commands = new List<string>();
    var host = new DelayedHost();
    var nativeRoot = Path.Combine(root, "native");
    using var service = new DreamSkinService(runtime, (_, args, _) =>
    {
      var action = args[args.ToList().IndexOf("-Action") + 1];
      commands.Add(action);
      object response = action switch
      {
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "app", "ChatGPT.exe") } },
        "SetWallpaper" => new { themeId = "fixture", name = "Stored fixture", mediaType = "image", mediaPath = args[args.ToList().IndexOf("-Path") + 1] },
        "ReadTheme" => new { themeId = "saved", name = "Saved fixture", mediaType = "image", mediaPath = paths[1] },
        "Pause" => new { paused = true },
        _ => throw new InvalidOperationException("Unexpected service action: " + action),
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(response), ""));
    }, host, nativeRoot);

    var draft = new WallpaperPresentation(17, WallpaperFitMode.Fit);
    Require(host.Applications == 0 && commands.Count == 0, "Creating a draft touched the client.");
    await service.ApplySelectionAsync(Item(0), draft);
    Require(host.Applications == 1 && host.RevealPercent == 17 && host.FitMode == WallpaperFitMode.Fit &&
      service.GetStatus().ActiveTheme == "Wallpaper 0", "Explicit apply did not commit the selected image and settings together.");
    var firstPreferences = File.ReadAllBytes(Path.Combine(nativeRoot, "preferences.json"));

    host.HoldNext();
    var applying = service.ApplySelectionAsync(Item(1), draft);
    await host.Entered;
    draft = new WallpaperPresentation(43, WallpaperFitMode.Fill);
    Require(host.Media == paths[0] && host.RevealPercent == 17,
      "Pending preparation or editing the next draft changed the active wallpaper.");
    await ThrowsAsync<InvalidOperationException>(() => service.ApplySelectionAsync(Item(0), draft));
    host.Release();
    await applying;
    Require(host.Media == paths[1] && host.RevealPercent == 17 && host.FitMode == WallpaperFitMode.Fit,
      "An in-flight apply used the newer unsent draft.");

    host.Fail = true;
    await ThrowsAsync<IOException>(() => service.ApplySelectionAsync(Item(0), draft));
    host.Fail = false;
    Require(host.Media == paths[1] && host.RevealPercent == 17 &&
      firstPreferences.SequenceEqual(File.ReadAllBytes(Path.Combine(nativeRoot, "preferences.json"))),
      "Failed media preparation committed pending settings.");

    host.HoldNext();
    applying = service.ApplySelectionAsync(Item(0), draft);
    await host.Entered;
    await service.SetPausedAsync(true);
    await ThrowsAsync<OperationCanceledException>(() => applying);
    Require(host.IsPaused && host.Media == paths[1] && host.RevealPercent == 17,
      "Pause did not cancel the incoming wallpaper while preserving the previous one.");
    await service.SetPausedAsync(false);

    host.HoldNext();
    applying = service.ApplySelectionAsync(Item(0), draft);
    await host.Entered;
    await service.RemoveWallpaperAsync();
    await ThrowsAsync<OperationCanceledException>(() => applying);
    Require(!host.IsActive && host.Media is null && service.GetStatus().ActiveTheme is null,
      "A cancelled apply resurrected wallpaper after Remove.");

    await service.ApplySelectionAsync(Item(0), draft);
    host.HoldNext();
    applying = service.ApplySelectionAsync(Item(1), new(35, WallpaperFitMode.Fit));
    await host.Entered;
    await service.RestoreOriginalAsync();
    await ThrowsAsync<OperationCanceledException>(() => applying);
    Require(!host.IsActive && service.GetPresentation() == WallpaperPresentation.Default,
      "Restore did not cancel the pending apply and reset wallpaper settings.");
    using (var restoredService = new DreamSkinService(runtime, (_, _, _) =>
      throw new InvalidOperationException("Preference loading ran a command."), new DelayedHost(), nativeRoot))
      Require(restoredService.GetPresentation() == WallpaperPresentation.Default, "Restore preferences were not persisted.");

    var count = commands.Count;
    var preview = await service.GetSavedThemeWallpaperAsync(new SavedTheme("saved", "Saved fixture", WallpaperKind.Image));
    Require(preview.Path == paths[1] && commands.Skip(count).SequenceEqual(new[] { "ReadTheme" }) && !host.IsActive,
      "Selecting a saved theme changed active wallpaper rather than only reading its preview.");
    Require(commands.All(command => command is "NativeClientInfo" or "SetWallpaper" or "ReadTheme" or "Pause"),
      "The A4 workflow started or restarted the official client.");
  }

  private static void Geometry()
  {
    var fit = NativeWallpaperHost.PresentationRectangle(new(400, 800), new(1000, 500), WallpaperFitMode.Fit);
    var fill = NativeWallpaperHost.PresentationRectangle(new(400, 800), new(1000, 500), WallpaperFitMode.Fill);
    Require(fit == new RectangleF(375, 0, 250, 500), "Fit cropped a portrait image.");
    Require(fill == new RectangleF(0, -750, 1000, 2000), "Fill left uncovered image bounds.");
  }

  private sealed class DelayedHost : IWallpaperHost
  {
    private TaskCompletionSource? _gate;
    private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Entered => _entered.Task;
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    public int RevealPercent { get; private set; } = 25;
    public WallpaperFitMode FitMode { get; private set; }
    public long ActiveGeneration { get; private set; }
    public string? Media { get; private set; }
    public int Applications { get; private set; }
    public bool Fail { get; set; }
    public void HoldNext()
    {
      _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
      _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public void Release() => _gate!.TrySetResult();
    public async Task ApplyAsync(string mediaPath, WallpaperKind kind,
      IReadOnlyCollection<string> officialExecutables, CancellationToken cancellationToken,
      WallpaperPresentation? presentation = null)
    {
      var gate = _gate;
      _entered.TrySetResult();
      try { if (gate is not null) await gate.Task.WaitAsync(cancellationToken); }
      finally { if (ReferenceEquals(_gate, gate)) _gate = null; }
      cancellationToken.ThrowIfCancellationRequested();
      if (Fail) throw new IOException("Fixture video failed while loading.");
      var options = presentation ?? new WallpaperPresentation(RevealPercent, FitMode);
      options.Validate();
      Media = mediaPath; RevealPercent = options.RevealPercent; FitMode = options.Fit;
      IsActive = true; IsPaused = false; ActiveGeneration++; Applications++;
    }
    public void SetReveal(int percent) => RevealPercent = percent;
    public void Pause() { IsActive = false; IsPaused = Media is not null; }
    public void Resume() { IsActive = Media is not null; IsPaused = false; }
    public void Remove() { IsActive = IsPaused = false; Media = null; ActiveGeneration = 0; }
    public void Dispose() => Remove();
  }

  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException(message); }

  private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
  {
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
  }
}
