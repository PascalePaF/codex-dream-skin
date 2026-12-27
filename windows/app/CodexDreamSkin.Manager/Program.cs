using System.Reflection;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace CodexDreamSkin.Manager;

internal static class Program
{
  private const string MutexName = @"Local\CodexDreamSkin.Manager";
  private const string ShowEventName = @"Local\CodexDreamSkin.Manager.Show";
  private const string ProductName = BrandResources.Name;

  [STAThread]
  private static int Main(string[] args)
  {
    if (NativeWallpaperHost.TryRunGuard(args, out var guardExitCode)) return guardExitCode;
    if (ManagerA8BorderSelfTest.TryRunWorker(args, out var borderWorkerExitCode)) return borderWorkerExitCode;
    if (ManagerA12PresentationSelfTest.TryRunNativeWorker(args, out var opacityWorkerExitCode)) return opacityWorkerExitCode;
    // An upgrade helper only requests a normal exit from this same installed
    // manager. It must never enter the single-instance UI/runtime startup path.
    if (args.Length > 0 && args[0] == "--request-exit")
      return args.Length == 2 ? ManagerShutdownIpc.RequestExitAsync(args[1]).GetAwaiter().GetResult() : 2;
    // PerMonitorV2 must be active before the first window (including the
    // single-instance notice below) so text and layout render natively at any
    // DPI. The application manifest is the primary declaration; this call is
    // the fallback when the manifest is stripped or the host ignores it.
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    Application.EnableVisualStyles();
    Application.SetCompatibleTextRenderingDefault(false);

    if (args is ["--measure-video-standby"]) return ManagerStandbyProbe.Run();
    if (args.Length == 2 && args[0] == "--wallpaper-restore-self-test")
      return ManagerWallpaperRestoreSelfTest.Run(args[1]);
    if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase)) return SelfTest.Run();
    var nativeSmoke = args.Length is 2 or 3 &&
      args[0] is "--native-wallpaper-smoke" or "--native-wallpaper-guard-smoke";
    var recycleSmoke = args.Length == 2 && args[0] == "--recycle-project-smoke";
    var previewSmoke = args.Length == 2 && args[0] == "--official-preview-smoke";
    var borderSmoke = args.Length == 2 && args[0] == "--native-border-smoke";
    var opacitySmoke = args.Length == 2 && args[0] == "--a12-native-opacity-self-test";
    var captureSmoke = args.Length == 2 && args[0] == "--a9-capture-self-test";
    var renderSmoke = args.Length is 3 or 4 && args[0] == "--a9-render-scene";
    var videoSmoke = args.Length is 4 or 5 && args[0] == "--a9-render-video";
    var codecSmoke = args.Length == 2 && args[0] == "--a9-video-codec-self-test";
    using var mutex = new Mutex(true, MutexName, out var createdNew);
    if (!createdNew && !nativeSmoke && !recycleSmoke && !previewSmoke && !borderSmoke && !captureSmoke && !renderSmoke && !videoSmoke && !codecSmoke && !opacitySmoke)
    {
      for (var attempt = 0; attempt < 20; attempt++)
      {
        if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existing))
        {
          using (existing) existing.Set();
          return 0;
        }
        Thread.Sleep(100);
      }
      if (!ManagerDialogs.TryShowMessage("已经在运行", $"{ProductName} 已经在运行，请查看任务栏托盘。", false, out var displayError) &&
          displayError is not null) AppendErrorLog(displayError);
      return 0;
    }

    var enteredRun = false;
    var mainWindowClosed = false;
    try
    {
      var runtime = new RuntimeProvisioner();
      runtime.EnsureExtracted();
      if (recycleSmoke)
      {
        var receipt = ManagerA6LibrarySelfTest.RunRecycleSmoke(args[1]);
        File.WriteAllText(Path.Combine(args[1], "result.json"), System.Text.Json.JsonSerializer.Serialize(
          new { exitCode = 0, receipt, userMediaTouched = false, otherRecycleItemsTouched = false }));
        return 0;
      }
      if (previewSmoke) return ManagerA7PreviewSelfTest.RunNativeProbe(args[1]);
      if (borderSmoke) return ManagerA8BorderSelfTest.RunNative(args[1]);
      if (opacitySmoke) return ManagerA12PresentationSelfTest.RunNative(args[1]);
      if (captureSmoke) return ManagerA9CaptureSelfTest.RunNative(args[1]);
      if (codecSmoke)
      {
        if (!Path.IsPathFullyQualified(args[1])) throw new ArgumentException("A private absolute output directory is required.");
        SettingsStore.EnsureNoReparsePoints(args[1]); Directory.CreateDirectory(args[1]);
        try { ManagerA9VideoSelfTest.Run(); File.WriteAllText(Path.Combine(args[1], "codec-result.json"), "{\"passed\":true}"); return 0; }
        catch (Exception error) { File.WriteAllText(Path.Combine(args[1], "codec-error.log"), error.ToString()); return 1; }
      }
      if (videoSmoke)
        return ManagerA9VideoSelfTest.RunRealAsync(args[1], args[2],
          int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture),
          args.Length == 5 ? int.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 0).GetAwaiter().GetResult();
      if (renderSmoke)
      {
        if (!Path.IsPathFullyQualified(args[2])) throw new ArgumentException("A private absolute output directory is required.");
        var output = Path.GetFullPath(args[2]);
        SettingsStore.EnsureNoReparsePoints(output); Directory.CreateDirectory(output);
        try
        {
          var cancelAfter = args.Length == 4 ? int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 120000;
          if (cancelAfter is < 1 or > 120000) throw new ArgumentOutOfRangeException("cancelAfterMilliseconds");
          using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(cancelAfter));
          var scene = new WallpaperSceneRenderer(output).RenderAsync(args[1], cancellation.Token).GetAwaiter().GetResult();
          File.WriteAllText(Path.Combine(output, "render-result.json"), System.Text.Json.JsonSerializer.Serialize(scene));
          return 0;
        }
        catch (Exception error)
        { File.WriteAllText(Path.Combine(output, "render-error.log"), error.ToString()); return 1; }
      }
      if (nativeSmoke)
        return NativeWallpaperSmoke.Run(runtime, args[1], args.Length == 3 ? args[2] : null,
          args[0] == "--native-wallpaper-guard-smoke");
      // A2 could route user shortcuts through the manager. Upgrade only
      // restores those exact saved shortcuts; there is no routing opt-in.
      LegacyLauncherMigration.RestoreForCurrentUser();
      using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
      var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnMainWindowClose };
      SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
      var settings = new SettingsStore();
      var service = new DreamSkinService(runtime);
      var minimized = args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
      using var model = new ManagerViewModel(service, settings, enableAutoRender: true, enableImportQueue: true)
      {
        UpgradeVideoDigest = args.FirstOrDefault(a => a.StartsWith("--resume-video=", StringComparison.Ordinal))?["--resume-video=".Length..],
        UpgradePlaybackToken = args.FirstOrDefault(a => a.StartsWith("--resume-update=", StringComparison.Ordinal))?["--resume-update=".Length..]
      };
      var window = new ManagerWindow(model, minimized);
      window.StartAutomaticUpdates();
      window.Closed += (_, _) => mainWindowClosed = true;
      using var control = ManagerShutdownIpc.Start(
        () => window.Dispatcher.BeginInvoke(new Action(window.RequestExit)), error => AppendErrorLog(error));
      // Another invocation signals the existing manager. Idle sessions should
      // not wake the UI thread four times a second just to check that signal.
      var showWait = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) =>
      {
        if (!window.Dispatcher.HasShutdownStarted) window.Dispatcher.BeginInvoke(new Action(window.ShowManager));
      }, null, Timeout.Infinite, executeOnlyOnce: false);
      app.SessionEnding += (_, _) => window.RequestExit();
      try { enteredRun = true; app.Run(window); }
      finally { showWait.Unregister(null); }
      return 0;
    }
    catch (Exception exception)
    {
      var logPath = AppendErrorLog(exception);

      if (nativeSmoke || recycleSmoke || borderSmoke || previewSmoke || captureSmoke || renderSmoke || videoSmoke || codecSmoke || opacitySmoke) return 1;
      // WPF can throw this framework null-reference after a window has already
      // closed during tablet teardown. Preserve it in the log and return a
      // failure exit code; do not resurrect a blocking dialog during shutdown.
      if (mainWindowClosed && IsKnownStylusShutdownFailure(exception)) return 1;
      var title = enteredRun ? "程序遇到问题" : "启动失败";
      if (!ManagerDialogs.TryShowMessage(title, $"{exception.Message}\r\n\r\n日志：{logPath}", true, out var displayError) &&
          displayError is not null) AppendErrorLog(displayError);
      return 1;
    }
  }

  internal static bool IsKnownStylusShutdownFailure(Exception exception) =>
    exception is NullReferenceException && exception.StackTrace is { } stack &&
    stack.Contains("System.Windows.Input.StylusWisp", StringComparison.Ordinal) &&
    stack.Contains("DisposeTablets", StringComparison.Ordinal);

  internal static string AppendErrorLog(Exception exception)
  {
    var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "CodexDreamSkin", "manager-error.log");
    try
    {
      Directory.CreateDirectory(Path.GetDirectoryName(path)!);
      File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {exception}\r\n");
    }
    catch { /* Keep the original failure and exit code if logging also fails. */ }
    return path;
  }
}

// No process-name-based shutdown and no force-kill fallback. The helper and
// server verify each other's kernel-reported pipe PID and exact executable,
// with CurrentUserOnly ACLs plus a user/session/install-specific pipe name.
internal static class ManagerShutdownIpc
{
  private static readonly byte[] ExitRequest = Encoding.ASCII.GetBytes("EXIT\n");
  private static readonly byte[] Accepted = Encoding.ASCII.GetBytes("OK\n");

  public static IDisposable Start(Action requestExit, Action<Exception> reportError) => new Listener(requestExit, reportError);

  public static async Task<int> RequestExitAsync(string expectedExecutable)
  {
    try
    {
      var expected = CanonicalExecutable(expectedExecutable);
      if (!SameExecutable(expected, CurrentExecutable())) return 2;
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
      using var client = new NamedPipeClientStream(".", PipeName(expected), PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
      try { await client.ConnectAsync(1000, timeout.Token).ConfigureAwait(false); }
      catch (TimeoutException) { return HasPeerAtPath(expected) ? 3 : 0; }
      if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var processId)) return 2;
      using var peer = VerifyPeer(processId, expected);
      await client.WriteAsync(ExitRequest, timeout.Token).ConfigureAwait(false);
      await client.FlushAsync(timeout.Token).ConfigureAwait(false);
      var response = new byte[Accepted.Length];
      await client.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
      if (!response.AsSpan().SequenceEqual(Accepted)) return 2;
      await peer.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
      return 0;
    }
    catch (OperationCanceledException) { return 3; }
    catch (Exception error) { Program.AppendErrorLog(error); return 2; }
  }

  internal static string MakePipeName(string executable, string userSid, int sessionId)
  {
    var identity = Path.GetFullPath(executable).ToUpperInvariant() + "\n" + userSid + "\n" + sessionId;
    return "CodexDreamSkin.Manager.Control." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
  }

  internal static bool SameExecutable(string left, string right) =>
    string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

  private static string PipeName(string executable)
  {
    using var identity = WindowsIdentity.GetCurrent();
    var sid = identity.User?.Value ?? throw new InvalidOperationException("无法确认当前用户，未请求退出。");
    using var process = Process.GetCurrentProcess();
    return MakePipeName(executable, sid, process.SessionId);
  }

  private static string CurrentExecutable() => CanonicalExecutable(Environment.ProcessPath
    ?? throw new InvalidOperationException("无法确认当前管理器路径。"));

  private static string CanonicalExecutable(string path)
  {
    if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException("管理器退出请求需要完整可执行文件路径。");
    var full = Path.GetFullPath(path);
    SettingsStore.EnsureNoReparsePoints(full);
    if (!File.Exists(full)) throw new FileNotFoundException("管理器可执行文件不存在。", full);
    return full;
  }

  private static Process VerifyPeer(uint processId, string expected)
  {
    if (processId == 0 || processId == Environment.ProcessId || processId > int.MaxValue)
      throw new UnauthorizedAccessException("管理器控制通道身份无效。");
    var peer = Process.GetProcessById((int)processId);
    try
    {
      using var current = Process.GetCurrentProcess();
      // Retain a process handle so PID reuse cannot change the process awaited.
      _ = peer.SafeHandle;
      if (peer.HasExited || peer.SessionId != current.SessionId ||
          peer.MainModule?.FileName is not { } path || !SameExecutable(CanonicalExecutable(path), expected))
        throw new UnauthorizedAccessException("控制通道来自其他用户会话或安装位置，未请求退出。");
      return peer;
    }
    catch { peer.Dispose(); throw; }
  }

  private static bool HasPeerAtPath(string expected)
  {
    using var current = Process.GetCurrentProcess();
    foreach (var peer in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(expected)))
    {
      using (peer)
      {
        if (peer.Id == Environment.ProcessId) continue;
        try
        {
          if (peer.SessionId == current.SessionId && !peer.HasExited &&
              peer.MainModule?.FileName is { } path && SameExecutable(path, expected)) return true;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
          // A matching name that cannot be inspected is not evidence that it
          // is safe to replace this executable. Fail closed and let Setup stop.
          return true;
        }
      }
    }
    return false;
  }

  private sealed class Listener : IDisposable
  {
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    public Listener(Action requestExit, Action<Exception> reportError)
    {
      var executable = CurrentExecutable();
      var name = PipeName(executable);
      _worker = Task.Run(async () =>
      {
        while (!_stop.IsCancellationRequested)
        {
          try
          {
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
              PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientId)) continue;
            using var client = VerifyPeer(clientId, executable);
            var request = new byte[ExitRequest.Length];
            await pipe.ReadExactlyAsync(request, deadline.Token).ConfigureAwait(false);
            if (!request.AsSpan().SequenceEqual(ExitRequest)) continue;
            await pipe.WriteAsync(Accepted, deadline.Token).ConfigureAwait(false);
            await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
            requestExit();
            return;
          }
          catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
          catch (OperationCanceledException) { }
          catch (Exception error)
          {
            reportError(error);
            try { await Task.Delay(250, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
          }
        }
      });
    }
    public void Dispose()
    {
      _stop.Cancel();
      _ = _worker.ContinueWith(_ => _stop.Dispose(), CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
  }

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
}

internal static class SelfTest
{
  public static int Run()
  {
    try
    {
      using var session = new ManagerSelfTestSession();
      var runtime = session.Runtime;
      session.Run("Extract and validate private runtime", runtime.EnsureExtracted);
      if (!session.Check(nameof(WallpaperCatalog), () => WallpaperCatalog.IsSupported("sample.mp4") &&
          WallpaperCatalog.IsSupported("sample.webp") && !WallpaperCatalog.IsSupported("sample.exe")))
      {
        return 2;
      }

      if (!session.Check("Assembly version", () => Assembly.GetExecutingAssembly().GetName().Version is not null))
      {
        return 3;
      }
      if (!session.Check(nameof(WallpaperEngineImportAndPreviewWork), () => WallpaperEngineImportAndPreviewWork(runtime)))
      {
        return 6;
      }
      session.Run(ManagerA2SelfTest.Run);
      session.Run(ManagerA4SelfTest.Run);
      session.Run(ManagerLibrarySelfTest.Run);
      session.Run(ManagerOpacitySelfTest.Run);
      session.Run(ManagerA5PresentationSelfTest.Run);
      session.Run(ManagerA5UiSelfTest.Run);
      session.Run(ManagerA6LibrarySelfTest.Run);
      session.Run(ManagerA6UiSelfTest.Run);
      session.Run(ManagerA7StateSelfTest.Run);
      session.Run(ManagerA7PreviewSelfTest.Run);
      session.Run(ManagerA7PresentationSelfTest.Run);
      session.Run(ManagerA7UiSelfTest.Run);
      session.Run(ManagerA10ImageEffectsSelfTest.Run);
      session.Run(ManagerA10ControlsSelfTest.Run);
      session.Run(ManagerA11StateSelfTest.Run);
      session.Run(ManagerA11ControlsSelfTest.Run);
      session.Run(ManagerA11ThemeSelfTest.Run);
      session.Run(ManagerA12PresentationSelfTest.Run);
      session.Run(ManagerA12LibrarySelfTest.Run);
      session.Run(ManagerA12UpdateSelfTest.Run);
      session.Run(ManagerA12ImportSelfTest.Run);
      session.Run(ManagerA12BackendSelfTest.Run);
      session.Run(ManagerA12CacheServiceSelfTest.Run);
      session.Run(ManagerA12LifecycleSelfTest.Run);
      session.Run(ManagerPlaybackHandoffSelfTest.Run);
      session.Run(ManagerWallpaperHealthSelfTest.Run);
      session.Run(ManagerWallpaperLooksSelfTest.Run);
      session.Run(ManagerAdaptivePlaybackSelfTest.Run);
      session.Run(ManagerPlaybackStabilitySelfTest.Run);
      session.Run(ManagerWallpaperScheduleSelfTest.Run);
      session.Run(ManagerMigrationSelfTest.Run);
      session.Run(ManagerCacheReviewSelfTest.Run);
      session.Run(ManagerA13SteamSelfTest.Run);
      session.Run(ManagerA13SettingsSelfTest.Run);
      session.Run(ManagerA13ThumbnailSelfTest.Run);
      session.Run(ManagerA14ParametersSelfTest.Run);
      session.Run(ManagerA14LibrarySelfTest.Run);
      session.Run(ManagerA14PlaylistSelfTest.Run);
      session.Run(ManagerA14WorkshopMediaSelfTest.Run);
      session.Run(ManagerA14DownloadCatalogSelfTest.Run);
      session.Run(ManagerA14OriginalStreamSelfTest.Run);
      session.Run(ManagerA14WebRecordingSelfTest.Run);
      session.Run(ManagerA15AppearanceSelfTest.Run);
      session.Run(ManagerA15PlaylistSelfTest.Run);
      session.Run(ManagerEditorMemorySelfTest.Run);
      session.Run(ManagerPlaylistOrderSelfTest.Run);
      session.Run(ManagerBatchColorSelfTest.Run);
      session.Run(ManagerA15PreviewSelfTest.Run);
      session.Run(ManagerA15ResourceSelfTest.Run);
      session.Run(ManagerA16StatusbarSelfTest.Run);
      session.Run(ManagerV101A1AppearanceSelfTest.Run);
      session.Run(ManagerA17ComposerLocatorSelfTest.Run);
      session.Run(ManagerA17MetricsSelfTest.Run);
      session.Run(ManagerA6PriceCatalogSelfTest.Run);
      session.Run(ManagerA6PriceFeedSelfTest.Run);
      session.Run(ManagerA17ConversationRouteSelfTest.Run);
      session.Run(ManagerA17ConversationRouteSelfTest.DesktopRoutes);
      session.Run(ManagerA17ConversationRouteSelfTest.CachedReadings);
      session.Run(ManagerA17StatusbarViewSelfTest.Run);
      session.Run(ManagerA16PerformanceSelfTest.Run);
      session.Run(ManagerA8ChromeSelfTest.Run);
      session.Run(ManagerA8BorderSelfTest.Run);
      session.Run(ManagerA8UiSelfTest.Run);
      session.Run(ManagerA9LibrarySelfTest.Run);
      session.Run(ManagerA9ImportSelfTest.Run);
      session.Run(ManagerA9SceneSourceSelfTest.Run);
      session.Run(ManagerA9CaptureSelfTest.Run);
      session.Run(ManagerA9SceneIntegrationSelfTest.Run);
      session.Run(ManagerA9RendererSelfTest.Run);
      session.Run(ManagerA9VideoPreservationSelfTest.Run);
      session.Run(ManagerA9AutoRenderSelfTest.Run);
      session.Run(ManagerA9MonitorUiSelfTest.Run);
      session.Run(ManagerA9ReferenceSyncSelfTest.Run);
      session.Run(ManagerA9VideoSelfTest.Run);
      return session.Check(nameof(RunnerReturnsAfterParentExit), () => RunnerReturnsAfterParentExit(runtime)) ? 0 : 5;
    }
    catch (Exception exception)
    {
      File.WriteAllText(Path.Combine(Path.GetTempPath(), "codex-manager-self-test-error.log"), exception.ToString());
      return 4;
    }
  }

  private static bool WallpaperEngineImportAndPreviewWork(RuntimeProvisioner runtime)
  {
    var temporary = Path.Combine(Path.GetTempPath(), "codex-wallpaper-test-" + Guid.NewGuid().ToString("N"));
    var workshopRoot = Path.Combine(temporary, "steamapps", "workshop", "content", "431960");
    var projectDirectory = Path.Combine(workshopRoot, "1001");
    Directory.CreateDirectory(projectDirectory);
    try
    {
      var scenePath = Path.Combine(projectDirectory, "scene.pkg");
      var videoPath = Path.Combine(projectDirectory, "video.mp4");
      File.WriteAllText(scenePath, "test scene");
      File.WriteAllText(videoPath, "test video");
      var scene = new WallpaperEngineItem("1001", "Test scene", workshopRoot, projectDirectory,
        "scene.pkg", scenePath, WallpaperKind.Scene, 10);
      var video = new WallpaperEngineItem("1001", "Test video", workshopRoot, projectDirectory,
        "video.mp4", videoPath, WallpaperKind.Video, 10);
      using (var service = new DreamSkinService(runtime,
        (_, _, _) => throw new InvalidOperationException("The offline import dialog requested an external command."),
        nativeDataRoot: Path.Combine(temporary, "native"), clientRunningProbe: () => false))
      using (var dialog = new WallpaperEngineDialog(service, CancellationToken.None))
      {
        var layout = dialog.Controls.OfType<TableLayoutPanel>().Single();
        var list = layout.Controls.OfType<ListBox>().Single();
        var buttons = layout.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().ToArray();
        var selectedButton = buttons.Single(button => button.Text == "导入到主页");
        var allButton = buttons.Single(button => button.Text == "一键导入全部");
        if (selectedButton.Enabled || allButton.Enabled)
        {
          return false;
        }
        list.Items.AddRange(new object[] { scene, video });
        list.SelectedIndex = 0;
        list.ClearSelected();
        if (!selectedButton.Enabled || !allButton.Enabled)
        {
          return false;
        }
        var click = typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        click.Invoke(selectedButton, new object[] { EventArgs.Empty });
        if (dialog.DialogResult != DialogResult.None || dialog.ImportedItems.Count != 0 ||
            !layout.Controls.OfType<Label>().Any(label => label.Text.StartsWith("请先点击列表")))
        {
          return false;
        }
        click.Invoke(allButton, new object[] { EventArgs.Empty });
        if (dialog.DialogResult != DialogResult.OK || dialog.ImportedItems.Count != 2)
        {
          return false;
        }
      }
      var imports = new List<WallpaperEngineReference>();
      if (WallpaperEngineReferenceCatalog.AddImports(imports, new[] { scene }) != 1 ||
          WallpaperEngineReferenceCatalog.AddImports(imports, new[] { scene, video }) != 1 ||
          WallpaperEngineReferenceCatalog.AddImports(imports, new[] { scene, video }) != 0 ||
          WallpaperEngineReferenceCatalog.ResolveAndPrune(imports, null, out var changed).Count != 2 || changed)
      {
        return false;
      }
      if (WallpaperEngineReferenceCatalog.FindScenePreviewPath(scenePath) is not null)
      {
        return false;
      }
      var gif = Path.Combine(projectDirectory, "preview.GIF");
      using (var bitmap = new Bitmap(2, 2))
      {
        bitmap.SetPixel(0, 0, Color.Red);
        bitmap.Save(gif, System.Drawing.Imaging.ImageFormat.Gif);
      }
      var original = File.ReadAllBytes(gif);
      if (WallpaperEngineReferenceCatalog.FindScenePreviewPath(scenePath) != gif)
      {
        return false;
      }
      var png = DreamSkinService.PrepareStaticPreview(gif, temporary);
      using (var preview = Image.FromFile(png))
      {
        if (preview.RawFormat.Guid != System.Drawing.Imaging.ImageFormat.Png.Guid ||
            preview.Width != 2 || preview.Height != 2)
        {
          return false;
        }
      }
      if (!original.SequenceEqual(File.ReadAllBytes(gif)) ||
          DreamSkinService.PrepareStaticPreview(png, temporary) != png)
      {
        return false;
      }
      File.WriteAllText(gif, "invalid image");
      var filesBefore = Directory.GetFiles(temporary, "scene-preview-*.png").Length;
      try
      {
        DreamSkinService.PrepareStaticPreview(gif, temporary);
        return false;
      }
      catch (Exception exception) when (exception is ArgumentException or
        System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
      {
        return Directory.GetFiles(temporary, "scene-preview-*.png").Length == filesBefore;
      }
    }
    finally
    {
      Directory.Delete(temporary, true);
    }
  }

  private static bool RunnerReturnsAfterParentExit(RuntimeProvisioner runtime)
  {
    var temporary = Path.Combine(
      Path.GetTempPath(),
      "codex-dream-skin-runner-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(temporary);
    var script = Path.Combine(temporary, "parent-exits-first.ps1");
    try
    {
      File.WriteAllText(
        script,
        """
        $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $stdout = Join-Path $PSScriptRoot 'child-stdout.log'
        $stderr = Join-Path $PSScriptRoot 'child-stderr.log'
        $pidFile = Join-Path $PSScriptRoot 'child.pid'
        $child = Start-Process -FilePath $powershell -ArgumentList @(
          '-NoProfile', '-Command', 'Start-Sleep -Seconds 5'
        ) -WindowStyle Hidden -PassThru `
          -RedirectStandardOutput $stdout -RedirectStandardError $stderr
        Set-Content -LiteralPath $pidFile -Value $child.Id -Encoding Ascii
        """,
        new System.Text.UTF8Encoding(false));

      using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(8));
      var stopwatch = System.Diagnostics.Stopwatch.StartNew();
      var result = new PowerShellRunner(runtime)
        .RunScriptAsync(
          script,
          Array.Empty<string>(),
          cancellation.Token,
          captureOutput: false)
        .GetAwaiter()
        .GetResult();
      stopwatch.Stop();

      var pidFile = Path.Combine(temporary, "child.pid");
      return result.ExitCode == 0 &&
        File.Exists(pidFile) &&
        int.TryParse(File.ReadAllText(pidFile).Trim(), out var childId) && childId > 0 &&
        stopwatch.Elapsed < TimeSpan.FromSeconds(3);
    }
    finally
    {
      // The five-second fixture exits on its own. Its log handles can outlive the parent.
      var cleanup = System.Diagnostics.Stopwatch.StartNew();
      while (true)
      {
        try
        {
          Directory.Delete(temporary, true);
          break;
        }
        catch (IOException) when (cleanup.Elapsed < TimeSpan.FromSeconds(8))
        {
          System.Threading.Thread.Sleep(100);
        }
      }
    }
  }
}
