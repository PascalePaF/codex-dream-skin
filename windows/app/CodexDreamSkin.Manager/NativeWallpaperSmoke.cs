using System.Runtime.InteropServices;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// An opt-in diagnostic for this local build. It changes only wallpaper and
// opacity, never reads text, captures screenshots, sends input or moves the app.
internal static class NativeWallpaperSmoke
{
  internal sealed record OpacityState(bool Layered, long ExStyle, uint ColorKey, byte Alpha, uint Flags);

  public static int Run(RuntimeProvisioner runtime, string outputDirectory, string? video, bool holdForGuard)
  {
    var output = Path.GetFullPath(outputDirectory);
    Directory.CreateDirectory(output);
    var application = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
    using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
    var started = false;
    var exitCode = 1;
    async void Begin(object? sender, EventArgs args)
    {
      if (started) return;
      started = true;
      application.Startup -= Begin;
      var checks = new List<string>();
      NativeWallpaperHost? host = null;
      NativeWallpaperTarget? target = null;
      OpacityState? original = null;
      var restored = false;
      string? error = null;
      var colorSamples = new Dictionary<string, int[]>();
      try
      {
        var discovery = await new PowerShellRunner(runtime).RunScriptAsync(runtime.ManagerCommandScript,
          new[] { "-Action", "NativeClientInfo" }, lifetime.Token);
        discovery.ThrowIfFailed("识别实机验证窗口");
        using var info = JsonDocument.Parse(discovery.StandardOutput);
        var paths = info.RootElement.GetProperty("executables").EnumerateArray().Select(item => item.GetString()!).ToArray();
        target = NativeWallpaperTarget.Find(paths);
        original = Capture(target.Handle);
        var originalClientBounds = target.GetClientBounds(true);
        var foreground = NativeWallpaperWindows.GetForegroundWindow();
        var red = Path.Combine(output, "red.png");
        var blue = Path.Combine(output, "blue.png");
        foreach (var entry in new[] { (red, Color.Red), (blue, Color.Blue) })
        {
          using var bitmap = new Bitmap(640, 360);
          using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(entry.Item2);
          bitmap.Save(entry.Item1, System.Drawing.Imaging.ImageFormat.Png);
        }
        host = new NativeWallpaperHost(Path.Combine(output, "cache"));
        using var service = new DreamSkinService(runtime, (script, arguments, cancellation) =>
          new PowerShellRunner(runtime).RunScriptAsync(script,
            arguments.Concat(new[] { "-StateRoot", Path.Combine(output, "theme-store") }), cancellation),
          host, Path.Combine(output, "preferences"));
        WallpaperItem Media(string path) => new(path, Path.GetFileNameWithoutExtension(path),
          Path.GetExtension(path).ToUpperInvariant(), WallpaperCatalog.GetKind(path),
          new FileInfo(path).Length, File.GetLastWriteTime(path));
        var options = new WallpaperPresentation(25, WallpaperFitMode.Fill);
        await service.ApplySelectionAsync(Media(red), options, lifetime.Token);
        await Task.Delay(350, lifetime.Token);
        Require(host.IsActive && host.TargetHandle == target.Handle, "Native image did not bind to the verified ordinary client.");
        CheckAlpha(target.Handle, 25);
        Require(NativeWallpaperWindows.GetWindow(target.Handle, 2) == host.UnderlayHandle,
          "The media window is not immediately behind the target.");
        Require(NativeWallpaperWindows.GetForegroundWindow() == foreground, "Applying wallpaper changed the foreground window.");
        checks.Add("ordinary-client-image-and-z-order");
        if (NativeDwmBorder.IsSupported)
        {
          Require(host.TargetBorderSuppressed && host.UnderlayBorderSuppressed,
            "DWM did not accept border suppression on the target and owned media window.");
          Require(target.GetClientBounds(true) == originalClientBounds,
            "Border suppression changed the official client bounds.");
          checks.Add("target-and-underlay-border-suppressed-with-unchanged-client-bounds");
        }
        if (holdForGuard)
        {
          // The controlling test ends only this diagnostic parent. Its guard
          // must recover the original opacity independently of this finally.
          await hostSet(60);
          File.WriteAllText(Path.Combine(output, "ready.json"), JsonSerializer.Serialize(new
          {
            parentProcessId = Environment.ProcessId, target, original, alpha = NativeWallpaperHost.AlphaForReveal(60),
            borderSuppressed = host.TargetBorderSuppressed, borderRecovery = "system-default",
          }));
          await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
        }
        var first = Samples(target);
        foreach (var pair in first) colorSamples[$"red:{pair.Key.X},{pair.Key.Y}"] = pair.Value;
        await service.ApplySelectionAsync(Media(blue), options, lifetime.Token);
        await Task.Delay(350, lifetime.Token);
        var second = Samples(target);
        foreach (var pair in second) colorSamples[$"blue:{pair.Key.X},{pair.Key.Y}"] = pair.Value;
        var transmitted = first.Any(pair => second.TryGetValue(pair.Key, out var next) &&
          pair.Value[0] - next[0] >= 25 && pair.Value[2] - next[2] <= -25 &&
          Math.Abs(pair.Value[1] - next[1]) <= 10);
        Require(transmitted, "No visible point confirmed the native wallpaper color switch.");
        checks.Add("visible-red-blue-hot-switch");
        var saved = await service.SaveCurrentThemeAsync("Private smoke theme", lifetime.Token);
        var beforePreview = host.ActiveGeneration;
        var activeThemeFile = Path.Combine(output, "theme-store", "active-theme", "theme.json");
        var beforeThemeBytes = File.ReadAllBytes(activeThemeFile);
        var selected = await service.GetSavedThemeWallpaperAsync(saved, lifetime.Token);
        Require(File.Exists(selected.Path) && host.ActiveGeneration == beforePreview &&
          beforeThemeBytes.SequenceEqual(File.ReadAllBytes(activeThemeFile)),
          "Saved theme preview changed the active media generation.");
        checks.Add("saved-theme-preview-does-not-apply");
        foreach (var value in new[] { 0, 45, 60, 25 }) await hostSet(value);
        checks.Add("opacity-range");
        await service.SetPausedAsync(true, lifetime.Token);
        Require(host.IsPaused && !host.IsActive && Equivalent(original, Capture(target.Handle)), "Pause did not restore original opacity.");
        await service.SetPausedAsync(false, lifetime.Token);
        await Task.Delay(250, lifetime.Token);
        CheckAlpha(target.Handle, 25);
        checks.Add("pause-and-resume");
        var invalidVideo = Path.Combine(output, "invalid.mp4");
        File.WriteAllText(invalidVideo, "not a video");
        var oldWindow = host.UnderlayHandle;
        try
        {
          await host.ApplyAsync(invalidVideo, WallpaperKind.Video, paths, lifetime.Token);
          throw new InvalidOperationException("Invalid video was accepted.");
        }
        catch (InvalidOperationException exception) when (exception.Message != "Invalid video was accepted.") { }
        Require(host.IsActive && host.UnderlayHandle == oldWindow, "A failed video replaced the active wallpaper.");
        CheckAlpha(target.Handle, 25);
        checks.Add("failed-media-preserves-current-wallpaper");
        if (!string.IsNullOrWhiteSpace(video))
        {
          var previousVideoWindow = host.UnderlayHandle;
          var previousGeneration = host.ActiveGeneration;
          var previousStatus = service.GetStatus();
          var videoOptions = options with
          {
            Fit = WallpaperFitMode.Tile, ZoomPercent = 110, OffsetXPercent = 2, OffsetYPercent = -3,
            Brightness = 8, Contrast = 7, Saturation = 9, Hue = 15, Gamma = 1.2,
            PlaybackSpeed = 1.25, IsMuted = true,
          };
          await service.ApplySelectionAsync(Media(Path.GetFullPath(video)) with { Source = WallpaperSource.WallpaperEngine },
            videoOptions, lifetime.Token);
          await Task.Delay(1200, lifetime.Token);
          Require(host.IsActive && host.LastError is null, "Video playback failed after opening.");
          CheckAlpha(target.Handle, 25);
          checks.Add("real-video-playback-and-tile");
          Require(host.FitMode == WallpaperFitMode.Tile, "Video tile options were not committed.");
          var videoWindow = typeof(NativeWallpaperHost).GetField("_window",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(host)!;
          var surface = (WallpaperPreviewSurface)videoWindow.GetType().GetField("_surface",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(videoWindow)!;
          Require(host.Presentation == videoOptions && surface.Presentation == videoOptions && surface.AllowAudio &&
            surface.ActualIsMuted && Math.Abs(surface.ActualPlaybackSpeed - 1.25) < .001 && surface.MediaVisual.Effect is not null,
            "Advanced image/video settings did not reach the actual native renderer and player.");
          checks.Add("advanced-native-video-rendering-speed-and-mute");
          videoWindow.GetType().GetMethod("RecordFailure",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(videoWindow,
            new object[] { new IOException("smoke late decoder failure") });
          await Task.Delay(150, lifetime.Token);
          Require(host.IsActive && host.UnderlayHandle == previousVideoWindow &&
            host.ActiveGeneration == previousGeneration && host.FitMode == WallpaperFitMode.Fill &&
            host.Presentation == options &&
            !string.IsNullOrWhiteSpace(host.LastError),
            "A late codec failure did not restore the previous wallpaper and report the error.");
          Require(service.GetStatus().ActiveTheme == previousStatus.ActiveTheme && service.GetStatus().RuntimeError is not null,
            "The manager did not report the wallpaper restored after a late playback failure.");
          checks.Add("late-video-failure-restores-previous-wallpaper");
        }
        await service.RemoveWallpaperAsync(lifetime.Token);
        Require(!host.IsActive && !host.IsPaused && Equivalent(original, Capture(target.Handle)),
          "Remove did not restore the original opacity after hot switches.");
        checks.Add("remove-restores-original-state");
        if (!holdForGuard)
        {
          var incoming = service.ApplySelectionAsync(Media(red), new(40, WallpaperFitMode.Fit), lifetime.Token);
          await Task.Delay(80, lifetime.Token);
          await service.RestoreOriginalAsync(lifetime.Token);
          try { await incoming; throw new InvalidOperationException("Cancelled incoming wallpaper was accepted."); }
          catch (OperationCanceledException) { }
          Require(!host.IsActive && Equivalent(original, Capture(target.Handle)) &&
            service.GetPresentation() == WallpaperPresentation.Default,
            "A cancelled apply changed the restored official window.");
          checks.Add("restore-cancels-in-flight-apply");
        }
        exitCode = 0;

        async Task hostSet(int value)
        {
          await service.SetRevealAsync(value, lifetime.Token);
          await Task.Delay(80, lifetime.Token);
          CheckAlpha(target.Handle, value);
        }
      }
      catch (Exception exception) { error = exception.ToString(); }
      finally
      {
        try { host?.Dispose(); }
        catch (Exception exception) { exitCode = 1; error = (error ?? "") + "\nDispose: " + exception; }
        if (target is not null && original is not null)
          restored = target.IsAlive() && Equivalent(original, Capture(target.Handle));
        if (!restored) exitCode = 1;
        File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
        {
          exitCode, restored, checks, error, targetProcessId = target?.ProcessId, original, colorSamples,
          noInputOrScreenshots = true,
          borderRecovery = "system-default; custom third-party border colors cannot be read through DWM",
        }, new JsonSerializerOptions { WriteIndented = true }));
        application.Shutdown(exitCode);
      }
    }
    application.Startup += Begin;
    application.Run();
    return exitCode;
  }

  private static OpacityState Capture(IntPtr window)
  {
    var style = NativeWallpaperWindows.GetWindowLongPtr(window, -20).ToInt64();
    var layered = (style & 0x80000) != 0;
    uint key = 0, flags = 0;
    byte alpha = 255;
    if (layered && !NativeWallpaperWindows.GetLayeredWindowAttributes(window, out key, out alpha, out flags))
      throw new InvalidOperationException("Existing window opacity cannot be read.");
    return new OpacityState(layered, style, key, alpha, flags);
  }

  private static bool Equivalent(OpacityState before, OpacityState after) =>
    before.Layered == after.Layered && (!before.Layered ||
      (before.Flags == after.Flags && ((before.Flags & 1) == 0 || before.ColorKey == after.ColorKey) &&
        ((before.Flags & 2) == 0 || before.Alpha == after.Alpha)));

  private static void CheckAlpha(IntPtr window, int reveal)
  {
    var state = Capture(window);
    Require(state.Layered && (state.Flags & 2) != 0 && state.Alpha == NativeWallpaperHost.AlphaForReveal(reveal),
      "Actual window alpha does not match the requested wallpaper reveal.");
  }

  private static Dictionary<Point, int[]> Samples(NativeWallpaperTarget target)
  {
    var bounds = target.GetClientBounds(true);
    var result = new Dictionary<Point, int[]>();
    var dc = GetDC(IntPtr.Zero);
    if (dc == IntPtr.Zero) return result;
    try
    {
      foreach (var x in new[] { 0.2, 0.5, 0.8 })
        foreach (var y in new[] { 0.25, 0.5, 0.75 })
        {
          var point = new Point(bounds.X + (int)(bounds.Width * x), bounds.Y + (int)(bounds.Height * y));
          if (GetAncestor(WindowFromPoint(point), 2) != target.Handle) continue;
          var value = GetPixel(dc, point.X, point.Y);
          if (value != uint.MaxValue)
            result[point] = new[] { (int)(value & 255), (int)((value >> 8) & 255), (int)((value >> 16) & 255) };
        }
    }
    finally { ReleaseDC(IntPtr.Zero, dc); }
    return result;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }

  [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
  [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
  [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
  [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
  [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
}
