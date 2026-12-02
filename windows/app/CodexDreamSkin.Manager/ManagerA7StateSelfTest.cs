using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal static class ManagerA7StateSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a7-state-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var previous = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(null);
      Storage();
      Transactions(runtime, root).GetAwaiter().GetResult();
      File.WriteAllText(Path.Combine(Path.GetTempPath(), "codex-a7-state-self-test.log"),
        "PASS A6 migration, all advanced preference ranges, atomic persistence, immutable apply/preview drafts, " +
        "single monotonic progress, preview query isolation, failure state, automatic/manual pause and restore cancellation\r\n");
    }
    finally
    {
      SynchronizationContext.SetSynchronizationContext(previous);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (!Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(root).StartsWith("codex-a7-state-", StringComparison.Ordinal))
        throw new IOException("Unexpected A7 fixture directory.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(path);
      Directory.Delete(root, recursive: true);
    }
  }

  private static WallpaperPresentation Example() => new(60, WallpaperFitMode.Tile)
  {
    ZoomPercent = 175, OffsetXPercent = -24, OffsetYPercent = 37, Brightness = 21,
    Contrast = -13, Saturation = 45, Hue = 68, Gamma = 1.4, PlaybackSpeed = 1.75,
    IsMuted = false, PauseOnBattery = true, PauseWhenFullscreen = true,
  };

  private static WallpaperPresentation Parse(string text)
  { using var json = JsonDocument.Parse(text); return WallpaperPresentationStorage.Read(json.RootElement); }

  private static void Storage()
  {
    var expected = Example();
    Require(Parse(WallpaperPresentationStorage.Serialize(expected)) == expected, "Advanced options did not round trip.");
    Require(Parse("{\"schemaVersion\":1,\"revealPercent\":40,\"fit\":\"Fit\"}") ==
      WallpaperPresentation.Default with { RevealPercent = 40, Fit = WallpaperFitMode.Fit }, "A6 preferences did not retain old values/defaults.");
    Require(Parse("{\"schemaVersion\":1,\"revealPercent\":60}").RevealPercent == 60, "60% cannot be restored.");
    Require(Parse("{\"schemaVersion\":1,\"revealPercent\":61}").RevealPercent == 25, "Out-of-range reveal was restored.");
    Require(Parse("{\"schemaVersion\":99,\"revealPercent\":60}") == WallpaperPresentation.Default,
      "Unknown schema became active preferences.");
    var fields = new Dictionary<string, object>
    {
      ["zoomPercent"] = 301, ["offsetXPercent"] = -101, ["offsetYPercent"] = 101,
      ["brightness"] = 101, ["contrast"] = -101, ["saturation"] = 101, ["hue"] = 181,
      ["gamma"] = 0.1, ["playbackSpeed"] = 0, ["isMuted"] = "false",
      ["pauseOnBattery"] = 1, ["pauseWhenFullscreen"] = "true",
    };
    foreach (var (name, invalid) in fields)
    {
      var json = new Dictionary<string, object> { ["schemaVersion"] = 1, ["revealPercent"] = 25, [name] = invalid };
      Require(Parse(JsonSerializer.Serialize(json)) == WallpaperPresentation.Default, "Malformed stored field was accepted: " + name);
    }
    Require(WallpaperPresentationStorage.Serialize(expected).Length < 2048, "Advanced preferences exceed the compatible file bound.");
  }

  private static async Task Transactions(RuntimeProvisioner runtime, string root)
  {
    var mediaRoot = Path.Combine(root, "media"); Directory.CreateDirectory(mediaRoot);
    for (var index = 0; index < 2; index++)
    {
      using var image = new Bitmap(96, 48);
      using var canvas = Graphics.FromImage(image); canvas.Clear(index == 0 ? Color.CornflowerBlue : Color.IndianRed);
      image.Save(Path.Combine(mediaRoot, index + ".png"), System.Drawing.Imaging.ImageFormat.Png);
    }
    var store = new SettingsStore(Path.Combine(root, "settings.json"));
    store.Save(new AppSettings { LibraryPath = mediaRoot });
    var nativeRoot = Path.Combine(root, "native");
    var calls = new List<string>(); var host = new HeldHost();
    Task<ProcessResult> Execute(string script, IReadOnlyList<string> arguments, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      var action = arguments[arguments.ToList().IndexOf("-Action") + 1];
      lock (calls) calls.Add(action);
      object result = action switch
      {
        "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "app", "ChatGPT.exe") } },
        "SetWallpaper" => new { themeId = "a7", name = "A7 fixture", mediaType = "image", mediaPath = arguments[arguments.ToList().IndexOf("-Path") + 1] },
        "Pause" => new { paused = true },
        _ => throw new InvalidOperationException("Unexpected fixture command: " + action),
      };
      return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(result), ""));
    }
    using var service = new DreamSkinService(runtime, Execute, host, nativeRoot);
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false);
    await model.InitializeAsync(); await model.ThumbnailsReady;
    model.SelectedWallpaper = model.Wallpapers[0];
    SetAdvanced(model);
    var snapshot = Example();
    Require(model.DraftPresentation == snapshot && host.Requests == 0 && calls.Count == 0,
      "Editing advanced preview applied to the client or changed its snapshot.");
    var originalDraft = model.DraftPresentation;
    model.Gamma = double.NaN; model.ZoomPercent = 301;
    Require(model.DraftPresentation == originalDraft && model.IsErrorMessage, "Invalid advanced inputs changed the draft.");

    var progress = new List<double>();
    model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ManagerViewModel.ApplyProgress)) progress.Add(model.ApplyProgress); };
    host.Hold(); var applying = model.ApplyAsync(); await host.Entered.WaitAsync(TimeSpan.FromSeconds(12));
    Require(model.IsApplying && !model.CanApply && model.CanPause && host.Requested == snapshot,
      "Apply did not capture all advanced values or disabled pause.");
    model.ZoomPercent = 140; model.Brightness = -5; model.SelectedWallpaper = model.Wallpapers[1];
    var pendingDraft = model.DraftPresentation;
    var beforePreview = progress.ToArray();
    var officialPaths = await model.GetOfficialPreviewExecutablesAsync();
    Require(officialPaths.Count == 1 && progress.SequenceEqual(beforePreview) && host.Requests == 1,
      "Reading official preview paths advanced/restarted the active apply.");
    host.Release(); await applying;
    Require(host.Presentation == snapshot && model.DraftPresentation == pendingDraft &&
      model.ApplyState == WallpaperApplyState.Succeeded && model.ApplyProgress == 100 && !model.WallpaperHasError,
      "Applying used newer unsent preview edits or did not settle success.");
    Require(progress.SequenceEqual(progress.OrderBy(value => value)) && progress.Count(value => value == 0) <= 1,
      "One application reset its overall progress between stages.");
    var preferenceFile = Path.Combine(nativeRoot, "preferences.json");
    Require(Parse(File.ReadAllText(preferenceFile)) == snapshot, "All advanced values were not persisted with apply.");
    using (var reloaded = new DreamSkinService(runtime, Execute, new HeldHost(), nativeRoot))
      Require(reloaded.GetPresentation() == snapshot, "Advanced applied settings did not survive restart.");
    await service.SetRevealAsync(54);
    Require(Parse(File.ReadAllText(preferenceFile)) == snapshot with { RevealPercent = 54 },
      "Changing reveal erased other advanced preferences.");
    var preferenceBytes = File.ReadAllBytes(preferenceFile);
    host.Fail = true; await model.ApplyAsync(); host.Fail = false;
    Require(model.ApplyState == WallpaperApplyState.Failed && model.WallpaperHasError &&
      File.ReadAllBytes(preferenceFile).SequenceEqual(preferenceBytes) && model.DraftPresentation == pendingDraft,
      "Failed apply hid its error, overwrote preferences or discarded the next draft.");
    await model.RemoveAsync();
    Require(!model.WallpaperHasError && model.ApplyState == WallpaperApplyState.Idle && !host.IsActive,
      "Removing wallpaper retained a stale failed-apply status.");
    await model.ApplyAsync();
    host.AutomaticPauseReason = "电池供电"; model.RefreshStatus();
    Require(model.WallpaperAutomaticallyPaused && !model.IsPaused && model.WallpaperStatus.Contains("电池供电") && !model.WallpaperHasError,
      "Automatic pause was treated as manual pause or an error.");
    await model.TogglePauseAsync();
    Require(model.IsPaused && host.IsPaused, "Manual pause was lost during automatic suspension.");
    host.AutomaticPauseReason = null; model.RefreshStatus();
    Require(model.IsPaused && !model.WallpaperAutomaticallyPaused, "Ending the auto condition resumed a manual pause.");
    await model.TogglePauseAsync();
    host.LastError = "fixture playback error"; model.RefreshStatus();
    Require(model.WallpaperHasError && model.ApplyState == WallpaperApplyState.Failed,
      "Late media failure left a successful/green application state.");
    host.LastError = null; await model.ApplyAsync();
    Require(!model.WallpaperHasError, "A successful retry retained a stale failure.");
    model.ResetAdvancedSettings();
    Require(model.DraftPresentation == WallpaperPresentation.Default with { RevealPercent = model.RevealPercent, Fit = model.FitMode } &&
      host.Presentation == pendingDraft, "Advanced reset applied live or changed ordinary options.");
    SetAdvanced(model); host.Hold(); applying = model.ApplyAsync(); await host.Entered.WaitAsync(TimeSpan.FromSeconds(12));
    await model.RestoreAsync(); await applying;
    Require(model.ApplyState == WallpaperApplyState.Cancelled && !host.IsActive &&
      model.DraftPresentation == WallpaperPresentation.Default && Parse(File.ReadAllText(preferenceFile)) == WallpaperPresentation.Default,
      "Restore failed to cancel advanced application or reset saved settings.");
    model.SelectedWallpaper = model.Wallpapers[0]; host.Fail = true; await model.ApplyAsync(); host.Fail = false;
    await model.RestoreAsync();
    Require(!model.WallpaperHasError && model.ApplyState == WallpaperApplyState.Idle && !host.IsActive,
      "Restoring original appearance retained a stale failed-apply status.");
    Require(calls.All(action => action is "NativeClientInfo" or "SetWallpaper" or "Pause"), "A7 requested client restart or injection.");
  }

  private static void SetAdvanced(ManagerViewModel model)
  {
    var example = Example();
    model.RevealPercent = example.RevealPercent; model.FitMode = example.Fit;
    model.ZoomPercent = example.ZoomPercent; model.OffsetXPercent = example.OffsetXPercent; model.OffsetYPercent = example.OffsetYPercent;
    model.Brightness = example.Brightness; model.Contrast = example.Contrast; model.Saturation = example.Saturation; model.Hue = example.Hue;
    model.Gamma = example.Gamma; model.PlaybackSpeed = example.PlaybackSpeed; model.IsMuted = example.IsMuted;
    model.PauseOnBattery = example.PauseOnBattery; model.PauseWhenFullscreen = example.PauseWhenFullscreen;
  }

  private sealed class HeldHost : IWallpaperHost
  {
    private TaskCompletionSource? _gate;
    private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Entered => _entered.Task;
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    public WallpaperPresentation Presentation { get; private set; } = WallpaperPresentation.Default;
    public WallpaperPresentation? Requested { get; private set; }
    public int RevealPercent => Presentation.RevealPercent;
    public WallpaperFitMode FitMode => Presentation.Fit;
    public long ActiveGeneration { get; private set; }
    public string? AutomaticPauseReason { get; set; }
    public string? LastError { get; set; }
    public int Requests { get; private set; }
    public bool Fail { get; set; }
    public void Hold() { _gate = new(TaskCreationOptions.RunContinuationsAsynchronously); _entered = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public void Release() => _gate!.TrySetResult();
    public async Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> executables,
      CancellationToken token, WallpaperPresentation? presentation = null)
    {
      Requested = presentation; Requests++; _entered.TrySetResult();
      var gate = _gate;
      try { if (gate is not null) await gate.Task.WaitAsync(token); }
      finally { if (ReferenceEquals(gate, _gate)) _gate = null; }
      token.ThrowIfCancellationRequested();
      if (Fail) throw new IOException("Fixture apply failure.");
      Presentation = presentation!; IsActive = true; IsPaused = false; ActiveGeneration++;
    }
    public void SetReveal(int percent) => Presentation = Presentation with { RevealPercent = percent };
    public void Pause() { IsPaused = IsActive || IsPaused; IsActive = false; }
    public void Resume() { IsActive = IsPaused; IsPaused = false; }
    public void Remove() { IsActive = IsPaused = false; ActiveGeneration = 0; LastError = null; }
    public void Dispose() => Remove();
  }

  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A7 state fixture: " + message); }
}
