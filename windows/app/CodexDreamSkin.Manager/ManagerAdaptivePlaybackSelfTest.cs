using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal static class ManagerAdaptivePlaybackSelfTest
{
  private static readonly Size Large = new(1920, 1080), Small = new(1280, 720);
  private static readonly AutomaticPauseEnvironment Foreground = new(false, false);
  private static readonly WallpaperPlaybackDiagnostics Original = new(new(3840, 2160), new(3840, 2160), new(3840, 2160),
    false, false, true, false, "");

  internal static void Run(RuntimeProvisioner runtime)
  {
    var parent = Path.GetFullPath(Path.GetTempPath());
    SettingsStore.EnsureNoReparsePoints(parent);
    var root = Directory.CreateTempSubdirectory("a11-ap-").FullName;
    SettingsStore.EnsureNoReparsePoints(root);
    try
    {
      TestNativeSidebarMigration(root);
      DesktopThemeSelfTest.Run(root);
      TestPressure();
      TestEnvironment();
      TestSettings(runtime, root);
      var result = Exercise(root, Large);
      File.WriteAllLines(Path.Combine(parent, "codex-adaptive-playback-self-test.log"),
      [
        "PASS sustained load, hysteresis, cooldown, duplicate/missing/stale counters",
        "PASS power, foreground, cross-monitor display scaling, zoom and pause precedence",
        "PASS opt-in persistence, manual override, resource-card reuse and decode diagnostics",
        "PASS shared tray GPU feedback, foreground restore, pause, static wallpaper and disabled monitoring",
        result
      ]);
    }
    finally
    {
      Require(Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(parent) &&
        Path.GetFileName(root).StartsWith("a11-ap-", StringComparison.Ordinal), "Unexpected adaptive fixture root.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var file in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)) SettingsStore.EnsureNoReparsePoints(file);
      Directory.Delete(root, true);
    }
  }

  private static void TestPressure()
  {
    var tray = new WallpaperAdaptivePlayback();
    var interval = (int)ManagerResourceMonitor.Interval(ResourceSamplingMode.AdaptiveGpu).TotalMilliseconds;
    Require(interval == 6000 && ManagerResourceMonitor.Interval(ResourceSamplingMode.Visible).TotalMilliseconds == 3000,
      "The foreground and tray sampling intervals changed unexpectedly.");
    for (int now = 0; now <= 120000; now += now < 6000 ? 3000 : interval)
    {
      tray.ObserveGpu(30, now);
      tray.Update(now, Large, WallpaperPresentation.Default, Original, Foreground);
      if (now >= 6000) Require(tray.Reduced && tray.HasGpuReading(now + interval - 1), "Tray sampling lost pressure between readings.");
    }
    var policy = new WallpaperAdaptivePlayback();
    void Tick(long milliseconds, double? sample)
    {
      policy.ObserveGpu(sample, milliseconds);
      policy.Update(milliseconds, Large, WallpaperPresentation.Default, Original, Foreground);
    }
    foreach (var missing in new double?[] { null, double.NaN, double.PositiveInfinity, -1, 101 })
    {
      Tick(0, missing);
      Require(!policy.HasGpuReading(0) && !policy.Reduced, "An unavailable GPU reading forced a reduction.");
    }
    Tick(1000, 49); Tick(1001, 49); Tick(1002, 49); Tick(4000, 24);
    Require(!policy.Reduced, "One burst or duplicate sample triggered a transcode.");
    Tick(7000, 17); Tick(10000, 23); Tick(13000, 21);
    Require(!policy.Reduced, "Discontinuous pressure was treated as persistent.");
    Tick(16000, 20);
    Require(policy.Reduced && policy.Reason.Contains("GPU"), "Sustained pressure did not lower the decoding budget.");
    for (int t = 19; t <= 34; t += 3) Tick(t * 1000, t == 25 ? 14 : 9);
    Require(policy.Reduced && policy.Reason.Contains("GPU"), "The pressure latch cleared in the dead band.");
    for (int t = 37; t < 106; t += 3) Tick(t * 1000, 10);
    Require(policy.Reduced, "The quality cooldown was skipped.");
    Tick(106000, 10);
    Require(!policy.Reduced, "A stable recovery did not restore on-demand quality.");
    Tick(109000, 23); Tick(112000, 23);
    Tick(130000, 24);
    Require(!policy.Reduced && !policy.HasGpuReading(141000), "A stale interval was counted after monitoring stopped.");
  }

  private static void TestEnvironment()
  {
    var p = new WallpaperAdaptivePlayback();
    var muted = WallpaperPresentation.Default;
    p.Update(0, Large, muted, Original, Foreground);
    // The large and small displays have different physical client dimensions.
    for (int i = 1; i <= 10; i++) p.Update(i * 1000, i % 2 == 1 ? Small : Large, muted, Original, Foreground);
    Require(!p.Reduced, "A short drag across displays switched quality.");
    p.Update(11000, Small, muted, Original, Foreground);
    p.Update(14000, Small, muted, Original, Foreground);
    Require(p.Reduced && p.Reason.Contains("小窗口"), "A stable small display did not reduce decoding.");
    p.Update(60000, new(1360, 765), muted, Original, Foreground);
    p.Update(80000, new(1360, 765), muted, Original, Foreground);
    Require(p.Reduced, "A small border adjustment undid the reduced size.");
    p.Update(81000, Small, muted with { ZoomPercent = 160 }, Original, Foreground);
    p.Update(96000, Small, muted with { ZoomPercent = 160 }, Original, Foreground);
    Require(!p.Reduced, "Projected zoom was ignored.");
    p.Restart(false);
    var background = new AutomaticPauseEnvironment(false, false, false);
    p.Update(0, Large, muted, Original, background);
    p.Update(9900, Large, muted, Original, background);
    Require(!p.Reduced, "A transient focus change switched quality.");
    p.Update(10000, Large, muted, Original, background);
    Require(p.Reduced && p.Reason.Contains("后台"), "Hidden-manager fallback depended on GPU samples.");
    var battery = new AutomaticPauseEnvironment(true, false);
    var full = new AutomaticPauseEnvironment(false, true, false);
    foreach (var env in new[] { battery, full, new(true, true, false) })
    {
      p.Restart(false);
      p.Update(0, Large, muted with { PauseOnBattery = true, PauseWhenFullscreen = true }, Original, env);
      Require(!p.Reduced && p.Reason.Contains("暂停"), "A per-wallpaper pause was overridden.");
      p.Update(1000, Large, muted, Original, env, "手动暂停");
      Require(!p.Reduced && p.Reason.Contains("手动暂停"), "Manual pause was overridden.");
      p.Update(2000, Large, muted, Original, env);
      Require(p.Reduced, "Power or full-screen rules relied on the manager being visible.");
      p.Update(3000, Large, muted with { IsMuted = false }, Original, env);
      Require(!p.Reduced && p.Reason.Contains("音轨"), "An audible video was demoted.");
      foreach (var fit in new[] { WallpaperFitMode.Center, WallpaperFitMode.Tile })
      {
        p.Update(4000, Small, muted with { Fit = fit }, Original, env);
        Require(!p.Reduced, "A native-size presentation accepted a downsampled candidate.");
      }
    }
  }

  private static void TestNativeSidebarMigration(string root)
  {
    const string key = "ThemedConversationScroll";
    foreach (var overlay in new bool?[] { true, false, null })
    foreach (var match in new[] { true, false })
    {
      var store = new SettingsStore(Path.Combine(root, $"sidebar-{overlay}-{match}.json"));
      var fields = new Dictionary<string, object>
      {
        ["MatchDesktopColors"] = match, ["LowGpuPlayback"] = true, ["futureSetting"] = "keep"
      };
      if (overlay.HasValue) fields[key] = overlay.Value;
      var original = JsonSerializer.SerializeToUtf8Bytes(fields);
      File.WriteAllBytes(store.SettingsPath, original);
      var session = new ManagerSettingsSession(store, null);
      Require(File.ReadAllBytes(store.SettingsPath).SequenceEqual(original) &&
        session.Current.ExtensionData?.ContainsKey(key) == false && session.Current.MatchDesktopColors == match,
        "Reading legacy settings rewrote the file, retained the overlay or changed desktop color consent.");
      foreach (var low in new[] { false, true })
      {
        session.Save(s => s.LowGpuPlayback = low);
        session.Reload();
        using var saved = JsonDocument.Parse(File.ReadAllBytes(store.SettingsPath));
        Require(!saved.RootElement.TryGetProperty(key, out _) && session.Current.LowGpuPlayback == low &&
          session.Current.MatchDesktopColors == match && session.Current.ExtensionData?["futureSetting"].GetString() == "keep",
          "An ordinary settings update revived the overlay or lost an unrelated preference.");
      }
    }

    var invalid = new SettingsStore(Path.Combine(root, "invalid-sidebar.json"));
    const string malformed = "{\"ThemedConversationScroll\":\"false\"}";
    File.WriteAllText(invalid.SettingsPath, malformed);
    try { invalid.Load(); throw new InvalidOperationException("Accepted a malformed legacy preference."); }
    catch (InvalidDataException) { }
    Require(File.ReadAllText(invalid.SettingsPath) == malformed, "Migration overwrote invalid settings.");
  }

  private static void TestSettings(RuntimeProvisioner runtime, string root)
  {
    var store = new SettingsStore(Path.Combine(root, "settings.json"));
    File.WriteAllText(store.SettingsPath, "{\"LowGpuPlayback\":true}");
    var host = new FixtureHost();
    var service = new DreamSkinService(runtime, (_, _, _) => throw new InvalidOperationException("Unexpected script."),
      host, root, () => false, engineRunningProbe: () => throw new InvalidOperationException("Unexpected engine query."));
    using var model = new ManagerViewModel(service, store, enableStartupIntegration: false);
    model.InitializePlaybackPolicy();
    Require(!model.MatchDesktopColors, "Desktop colors must be opt-in.");
    model.MatchDesktopColors = true;
    Require(store.Load().MatchDesktopColors && model.DesktopColorExport(false) == null, "Do not color a draft.");
    model.MatchDesktopColors = false;
    Require(!store.Load().MatchDesktopColors, "Desktop color opt-out was not persisted.");
    Require(!model.AdaptivePlayback && model.LowGpuPlayback && model.EffectiveLowGpuPlayback && host.Low && !host.Adaptive,
      "A legacy low-GPU preference changed behavior.");
    model.AdaptivePlayback = true;
    model.LowGpuPlayback = false;
    Require(host.Adaptive && model.LowGpuPlayback && !model.CanSetManualPlayback && store.Load().AdaptivePlayback,
      "Opting in erased the manual preference.");
    using var card = new ManagerResourceStatus { DataContext = model };
    host.Status = new(true, "小窗口", true, Original with { DecodedSize = Small, IsProxy = true });
    card.Present(new(null, 23.5, null, false));
    Require(!card.HasSamplingSession && host.Gpu == 23.5 && model.EffectiveLowGpuPlayback &&
      model.PlaybackDecision.Contains("1280 × 720") && model.PlaybackDecision.Contains("3840 × 2160"), "Actual decoder feedback or sample reuse failed.");
    host.Status = new(false, "客户端前台", false, Original with { TargetSize = Small, IsPreparing = true });
    model.ShowManagerResourceUsage = false;
    card.Present(new(null, 99, null, false));
    Require(host.Gpu == null && !model.EffectiveLowGpuPlayback && model.PlaybackDecision.Contains("暂无读数") &&
      model.PlaybackDecision.Contains("正在准备 1280 × 720"), "An opt-out leaked a GPU reading, or a pending target was labeled as decoded.");
    model.AdaptivePlayback = false;
    Require(!host.Adaptive && host.Low && model.EffectiveLowGpuPlayback && !store.Load().AdaptivePlayback,
      "Leaving adaptive playback did not restore the prior manual setting.");
    model.LowGpuPlayback = false;
    Require(!host.Low && !model.EffectiveLowGpuPlayback, "The manual on-demand mode was lost.");
    TestTrayFeedback(model, host);
  }

  private sealed class ProbeSampler(Action released) : IManagerResourceSampler
  {
    public ManagerResourceReading Read(bool gpuOnly) => gpuOnly ? new(null, 31, null, false) : new(1, 25, 4096, true);
    public void Dispose() => released();
  }

  private static void TestTrayFeedback(ManagerViewModel model, FixtureHost host)
  {
    int created = 0, released = 0;
    using var card = new ManagerResourceStatus(() =>
    {
      Interlocked.Increment(ref created);
      return new ProbeSampler(() => Interlocked.Increment(ref released));
    }) { DataContext = model };
    var window = new System.Windows.Window { Width = 180, Height = 90, Left = -30000, Top = -30000, Content = card,
      WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, WindowStyle = System.Windows.WindowStyle.None,
      ShowInTaskbar = false, ShowActivated = false };
    static void Wait(Func<bool> done) => ManagerA15ResourceSelfTest.WaitUntil(done);
    void Playing(bool active)
    {
      host.Status = new(false, "", true, Original) { IsPlaying = active };
      model.RefreshPlaybackDecision();
    }
    try
    {
      model.ShowManagerResourceUsage = true;
      model.AdaptivePlayback = true;
      Playing(true);
      window.Show();
      Wait(() => card.SamplingMode == ResourceSamplingMode.Visible && host.Gpu == 25);
      window.Hide();
      Wait(() => card.SamplingMode == ResourceSamplingMode.AdaptiveGpu && host.Gpu == 31);
      window.Show();
      Wait(() => card.SamplingMode == ResourceSamplingMode.Visible && host.Gpu == 25);
      window.WindowState = System.Windows.WindowState.Minimized;
      Wait(() => card.SamplingMode == ResourceSamplingMode.AdaptiveGpu);
      Require(created == 1 && released == 0, "A tray transition opened a second GPU counter.");
      Playing(false);
      Wait(() => !card.HasSamplingSession && host.Gpu == null);
      Playing(true);
      Wait(() => host.Gpu == 31);
      model.ShowManagerResourceUsage = false;
      Wait(() => !card.HasSamplingSession && host.Gpu == null);
      host.Status = new(false, "", false, null);
      model.RefreshPlaybackDecision();
      model.ShowManagerResourceUsage = true;
      Require(card.SamplingMode == ResourceSamplingMode.Off, "A static wallpaper enabled tray sampling.");
      Playing(true);
      Wait(() => host.Gpu == 31);
      model.AdaptivePlayback = false;
      Wait(() => !card.HasSamplingSession);
      Require(created == released, "A background GPU sampler leaked after disabling adaptive playback.");
      model.AdaptivePlayback = true;
      Wait(() => host.Gpu == 31);
      card.Dispose();
      Wait(() => !card.HasSamplingSession);
      model.ShowManagerResourceUsage = false;
      model.ShowManagerResourceUsage = true;
      Require(created == released && card.SamplingMode == ResourceSamplingMode.Off,
        "A disposed resource monitor must not resume or retain its sampler.");
    }
    finally { window.Close(); }
  }

  private static string Exercise(string root, Size original)
  {
    var previous = SynchronizationContext.Current;
    try
    {
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
      var task = MediaAsync(root, original).WaitAsync(TimeSpan.FromSeconds(90));
      if (!task.IsCompleted)
      {
        var frame = new DispatcherFrame();
        task.GetAwaiter().OnCompleted(() => frame.Continue = false);
        Dispatcher.PushFrame(frame);
      }
      return task.GetAwaiter().GetResult();
    }
    finally { SynchronizationContext.SetSynchronizationContext(previous); }
  }

  private static async Task<string> MediaAsync(string root, Size original)
  {
    var path = Path.Combine(root, "audio.mp4");
    var folder = Path.Combine(root, "playback-proxies");
    await Task.Run(() => WallpaperVideoEncoder.EncodeAudioFixture(path, original.Width, original.Height));
    var digest = SHA256.HashData(File.ReadAllBytes(path));
    var policy = new WallpaperAdaptivePlayback();
    var presentation = WallpaperPresentation.Default;
    using var surface = new WallpaperPreviewSurface(root);
    surface.SetPlaybackViewport(Large);
    surface.SetPlaybackPolicy(false, true);
    surface.SetPresentation(presentation);
    await surface.LoadAsync(path, WallpaperKind.Video);
    await surface.ConfirmPlaybackAsync(default);
    surface.Play();
    var originalRef = new WeakReference(surface.SharePlayingVideo()!.CurrentPlayer);
    void Apply(long time, AutomaticPauseEnvironment env)
    {
      policy.Update(time, Large, presentation, surface.PlaybackDiagnostics!, env);
      surface.SetPlaybackPolicy(policy.Reduced, true);
    }
    for (int i = 0; i < 3; i++) { policy.ObserveGpu(25, i * 3000); Apply(i * 3000, Foreground); }
    Require(surface.PlaybackDiagnostics is { SourceHasAudio: true, IsPreparing: true }, "The smart pressure signal did not reach the surface.");
    surface.SetPlaybackViewport(new Size(800, 450));
    surface.SetPlaybackViewport(Large);
    surface.Pause();
    Apply(9000, new(true, false));
    Require(!surface.IsPlaying && surface.PlaybackDiagnostics is { IsPreparing: false } &&
      !Directory.Exists(folder), "Pause was bypassed or a transient resize started an encoder.");
    var watch = Stopwatch.StartNew();
    surface.Play();
    await AwaitReady(surface);
    var first = watch.ElapsedMilliseconds;
    Require(surface.ActualIsMuted && surface.PlaybackDiagnostics is { IsProxy: true, SourceHasAudio: true } reduced &&
      reduced.DecodedSize == Small, "A stable pressure reduction failed: " + surface.PlaybackDiagnostics);
    var proxyRef = new WeakReference(surface.SharePlayingVideo()!.CurrentPlayer);
    var copy = Directory.EnumerateFiles(folder, "*.mp4").Single();
    // Cache hits intentionally refresh last-write time. Keep the actual file
    // pinned against replacement and validate its creation time and contents.
    using var lease = File.OpenRead(copy);
    var copyTime = File.GetCreationTimeUtc(copy);
    var fingerprint = SHA256.HashData(lease);
    presentation = presentation with { IsMuted = false };
    watch.Restart();
    surface.SetPresentation(presentation);
    Apply(12000, new(true, false));
    await AwaitReady(surface);
    var audio = watch.ElapsedMilliseconds;
    Require(!surface.ActualIsMuted && surface.PlaybackDiagnostics is { IsProxy: false } restored &&
      restored.DecodedSize == original && surface.SharePlayingVideo()?.CurrentPlayer.HasAudio == true, "Unmute lost the original audio or frame dimensions.");
    await VerifyAdvancing(surface);
    presentation = presentation with { IsMuted = true };
    surface.SetPresentation(presentation);
    watch.Restart();
    Apply(16000, new(true, false));
    await AwaitReady(surface);
    Require(surface.PlaybackDiagnostics?.IsProxy == true && Directory.EnumerateFiles(folder, "*.mp4").Single() == copy &&
      File.GetCreationTimeUtc(copy) == copyTime && fingerprint.SequenceEqual(SHA256.HashData(File.ReadAllBytes(copy))) &&
      digest.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))),
      "A subsequent power change re-encoded the same target or modified the original.");
    var reused = watch.ElapsedMilliseconds;
    // Start the handover with less than a quarter of a second left on
    // a short, accelerated loop. The final decoder must actually advance.
    presentation = presentation with { PlaybackSpeed = 1.5 };
    surface.SetPresentation(presentation);
    var player = surface.SharePlayingVideo()!.CurrentPlayer;
    player.Position = player.NaturalDuration.TimeSpan * .88;
    await Task.Delay(60);
    surface.SetPresentation(presentation with { IsMuted = false });
    await AwaitReady(surface);
    Require(!surface.ActualIsMuted && surface.ActualPlaybackSpeed == 1.5 &&
      surface.PlaybackDiagnostics is { IsProxy: false } end && end.DecodedSize == original &&
      surface.SharePlayingVideo()?.CurrentPlayer.HasAudio == true,
      "Sound, speed or size changed during a loop-edge handover.");
    await VerifyAdvancing(surface);
    // Collect in this isolated self-test only. A reference held by the event
    // handlers of the current player used to retain every previous decoder.
    for (var i = 0; i < 6 && (originalRef.IsAlive || proxyRef.IsAlive); i++)
    {
      await Task.Delay(150);
      GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
    }
    Require(!originalRef.IsAlive && !proxyRef.IsAlive && surface.IsPlaying,
      "Playback event handlers retained a previous decoder.");
    await VerifyAdvancing(surface);
    return $"PASS H.264 + silent AAC {original.Width}x{original.Height} to 1280x720 in {first} ms, audio restored in {audio} ms, same copy reused in {reused} ms, 1.5x loop and retirement verified";
  }

  private static async Task VerifyAdvancing(WallpaperPreviewSurface surface)
  {
    var current = surface.SharePlayingVideo()!.CurrentPlayer;
    var previous = current.Position;
    var advancing = 0;
    var watch = Stopwatch.StartNew();
    while (advancing < 2 && watch.Elapsed < TimeSpan.FromSeconds(3))
    {
      await Task.Delay(40);
      surface.ThrowIfFailed();
      var now = current.Position;
      if ((now - previous).TotalMilliseconds > 1) advancing++;
      previous = now;
    }
    Require(advancing >= 2 && current == surface.SharePlayingVideo()?.CurrentPlayer, "Playhead froze after switching audio.");
  }

  private static async Task AwaitReady(WallpaperPreviewSurface surface)
  {
    var timer = Stopwatch.StartNew();
    while (surface.PlaybackDiagnostics?.IsPreparing == true && timer.Elapsed < TimeSpan.FromSeconds(45)) await Task.Delay(50);
    surface.ThrowIfFailed();
    Require(surface.IsPlaying && surface.PlaybackDiagnostics is { IsPreparing: false }, "Smart playback handover timed out.");
  }

  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException(message); }

  private sealed class FixtureHost : IWallpaperHost
  {
    internal bool Low, Adaptive;
    internal double? Gpu;
    internal WallpaperAdaptiveStatus? Status;
    public WallpaperAdaptiveStatus? PlaybackStatus => Status;
    public void SetPlaybackPolicy(bool lowGpu, bool adaptive) { Low = lowGpu; Adaptive = adaptive; }
    public void ObservePlaybackGpu(double? percentage) => Gpu = percentage;
    public bool IsActive => false;
    public bool IsPaused => false;
    public int RevealPercent => 0;
    public void SetReveal(int _) { }
    public void Pause() => throw new InvalidOperationException("Unexpected pause.");
    public void Resume() => throw new InvalidOperationException("Unexpected resume.");
    public void Remove() { }
    public void Dispose() { }
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> clients, CancellationToken token,
      WallpaperPresentation? presentation = null) => throw new InvalidOperationException("Unexpected apply.");
  }
}
