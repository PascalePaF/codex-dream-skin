using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal static class ManagerA8BorderSelfTest
{
  private const string WorkerArgument = "--native-border-fixture-worker";
  private sealed record WorkerTarget(int ProcessId, long StartedUtcTicks, long WindowHandle);
  private sealed record WorkerReady(int GuardProcessId);
  private sealed record Geometry(Rectangle Outer, Rectangle Frame, Rectangle Client);

  // Pure ownership policy; the normal self-test never creates native windows.
  public static void Run()
  {
    Require(NativeDwmBorder.None == 0xfffffffe && NativeDwmBorder.Default == 0xffffffff,
      "DWM border values do not match the documented native contract.");
    Require(NativeDwmBorder.ShouldReset(true, true, true), "An owned live border must return to the system default.");
    Require(!NativeDwmBorder.ShouldReset(false, true, true) &&
      !NativeDwmBorder.ShouldReset(true, false, true) && !NativeDwmBorder.ShouldReset(true, true, false),
      "A cancelled candidate, closed window or external opacity owner must not have its border reset.");
  }

  // Only the separately requested diagnostic calls this method. Its own
  // non-activating window is the sole target, including the abrupt-exit test.
  public static int RunNative(string outputDirectory)
  {
    var output = Path.GetFullPath(outputDirectory);
    SettingsStore.EnsureNoReparsePoints(output);
    Directory.CreateDirectory(output);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
    var application = new System.Windows.Application
      { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
    SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
    var exitCode = 1;
    async void Begin(object? sender, EventArgs args)
    {
      application.Startup -= Begin;
      FixtureWindow? window = null;
      NativeOpacityLease? lease = null;
      Process? worker = null;
      Process? guard = null;
      var foreground = NativeWallpaperWindows.GetForegroundWindow();
      var checks = new List<string>();
      var samples = new Dictionary<string, Dictionary<string, uint>>();
      Geometry? originalGeometry = null;
      string? error = null;
      try
      {
        Require(NativeDwmBorder.IsSupported, "The border smoke requires Windows 11 build 22000 or newer.");
        var area = Screen.PrimaryScreen?.WorkingArea ?? throw new InvalidOperationException("No display is available.");
        window = new FixtureWindow
        {
          Bounds = new Rectangle(area.Left + 36, area.Top + 36, Math.Min(560, area.Width - 72), Math.Min(360, area.Height - 72)),
        };
        var handle = window.Handle;
        Require(SetProp(handle, NativeDwmBorder.DiagnosticProperty, new IntPtr(Environment.ProcessId)),
          "The private fixture could not be marked.");
        // Start already layered at 255 so the border pixel comparison is not
        // confounded by changing the window's composition mode between shots.
        var style = NativeWallpaperWindows.GetWindowLongPtr(handle, -20).ToInt64();
        NativeWallpaperWindows.SetWindowLongPtr(handle, -20, new IntPtr(style | 0x80000));
        Require(NativeWallpaperWindows.SetLayeredWindowAttributes(handle, 0, 255, 2), "Could not initialize the private fixture alpha.");
        window.Show();
        Require(NativeWallpaperWindows.SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 0x0010 | 0x0001 | 0x0002),
          "Could not expose the private fixture without activation.");
        using var current = Process.GetCurrentProcess();
        var target = new NativeWallpaperTarget(current.Id, current.StartTime.ToUniversalTime().Ticks,
          Environment.ProcessPath!, handle.ToInt64());
        Require(NativeDwmBorder.IsDiagnosticTarget(target), "Private fixture identity failed.");
        Require(NativeDwmBorder.TryRestoreDefault(handle), "DWM did not accept the default border on the private fixture.");
        await Settle(deadline.Token);
        originalGeometry = CaptureGeometry(target);
        samples["default-before"] = SampleBorder(target);
        Require(NativeDwmBorder.TrySet(handle, 0x000000ff), "DWM did not accept a red border on the private fixture.");
        await Settle(deadline.Token);
        samples["red-before"] = SampleBorder(target);
        var colored = ChangedKeys(samples["default-before"], samples["red-before"]);
        Require(colored.Count > 0, "No unobscured border pixel confirmed the private red control border.");

        lease = NativeOpacityLease.CreateForDiagnosticWindow(target, 255);
        lease.SetAlpha(255);
        await Settle(deadline.Token);
        Require(lease.IsManaged && lease.BorderSuppressed, "The actual lease did not suppress the fixture border.");
        samples["none-normal"] = SampleBorder(target);
        Require(ChangedKeys(samples["red-before"], samples["none-normal"]).Count > 0,
          "The DWM border switch had no visible effect on the private fixture.");
        Require(CaptureGeometry(target) == originalGeometry, "Border suppression changed a window or client rectangle.");
        SaveOwnWindow(window, Path.Combine(output, "fixture-border-none.png"));
        checks.Add("native-border-none-has-visible-effect-with-unchanged-geometry");
        lease.Dispose(); lease = null;
        await Settle(deadline.Token);
        samples["default-normal"] = SampleBorder(target);
        RequireMatches(samples["default-before"], samples["default-normal"], colored,
          "Normal lease disposal did not restore the system-default border pixels.");
        RequireAlpha255(handle);
        SaveOwnWindow(window, Path.Combine(output, "fixture-border-default.png"));
        checks.Add("normal-dispose-restores-system-default-border-and-original-alpha");

        Require(NativeDwmBorder.TrySet(handle, 0x000000ff), "Could not reset the private red control border.");
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
          UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
          RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(WorkerArgument);
        start.ArgumentList.Add(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
          new WorkerTarget(target.ProcessId, target.StartedUtcTicks, target.WindowHandle))));
        worker = new Process { StartInfo = start };
        Require(worker.Start(), "The private border worker did not start.");
        var readyLine = await worker.StandardOutput.ReadLineAsync(deadline.Token);
        Require(readyLine is { Length: > 0 and < 512 }, "The private border worker did not report its guard.");
        var ready = JsonSerializer.Deserialize<WorkerReady>(readyLine!)
          ?? throw new InvalidOperationException("Invalid private guard identity.");
        guard = Process.GetProcessById(ready.GuardProcessId);
        _ = guard.SafeHandle;
        Require(!guard.HasExited && string.Equals(guard.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase),
          "The private recovery process was not this manager executable.");
        await Settle(deadline.Token);
        samples["none-guard"] = SampleBorder(target);
        RequireMatches(samples["none-normal"], samples["none-guard"], colored,
          "The private worker did not apply the same border suppression.");
        // The fixture window belongs to this still-running process. Only the
        // exact worker started above is ended, leaving its real guard to act.
        worker.Kill();
        await worker.WaitForExitAsync(deadline.Token);
        await guard.WaitForExitAsync(deadline.Token);
        Require(guard.ExitCode == 0, "The independent border guard reported a recovery failure.");
        await Settle(deadline.Token);
        samples["default-guard"] = SampleBorder(target);
        RequireMatches(samples["default-before"], samples["default-guard"], colored,
          "Abrupt worker exit did not restore the system-default border pixels.");
        RequireAlpha255(handle);
        Require(CaptureGeometry(target) == originalGeometry, "Guard recovery changed window geometry.");
        Require(NativeWallpaperWindows.GetForegroundWindow() == foreground,
          "The foreground changed during the non-activating private fixture; rerun without switching apps.");
        checks.Add("abrupt-private-worker-exit-independent-guard-restores-default-border-and-alpha");
        checks.Add("foreground-client-bounds-and-window-bounds-unchanged");
        exitCode = 0;
      }
      catch (Exception exception) { error = exception.ToString(); }
      finally
      {
        try { lease?.Dispose(); } catch (Exception exception) { error = (error ?? "") + "\nDispose: " + exception; exitCode = 1; }
        if (worker is not null)
        {
          try { if (!worker.HasExited) { worker.Kill(); await worker.WaitForExitAsync(); } } catch { }
          worker.Dispose();
        }
        guard?.Dispose();
        if (window is not null)
        {
          _ = NativeDwmBorder.TryRestoreDefault(window.Handle);
          _ = RemoveProp(window.Handle, NativeDwmBorder.DiagnosticProperty);
          window.Close(); window.Dispose();
        }
        File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
        {
          exitCode, checks, error, originalGeometry, samples,
          officialWindowsAccessed = false, inputSent = false, screenshotsContainOnlyOwnedFixture = true,
          borderRecovery = "DWMWA_COLOR_DEFAULT; unknown third-party custom border colors are not claimed to be preserved",
        }, new JsonSerializerOptions { WriteIndented = true }));
        application.Shutdown(exitCode);
      }
    }
    application.Startup += Begin;
    application.Run();
    return exitCode;
  }

  internal static bool TryRunWorker(string[] args, out int exitCode)
  {
    exitCode = 1;
    if (args.Length == 0 || args[0] != WorkerArgument) return false;
    try
    {
      if (args.Length != 2 || args[1].Length > 4096) return true;
      var spec = JsonSerializer.Deserialize<WorkerTarget>(Convert.FromBase64String(args[1]));
      if (spec is null || spec.ProcessId <= 0 || spec.ProcessId == Environment.ProcessId || spec.WindowHandle == 0) return true;
      var target = new NativeWallpaperTarget(spec.ProcessId, spec.StartedUtcTicks, Environment.ProcessPath!, spec.WindowHandle);
      if (!NativeDwmBorder.IsDiagnosticTarget(target)) return true;
      using var lease = NativeOpacityLease.CreateForDiagnosticWindow(target, 255);
      lease.SetAlpha(255);
      if (!lease.IsManaged || !lease.BorderSuppressed) return true;
      Console.Out.WriteLine(JsonSerializer.Serialize(new WorkerReady(lease.GuardProcessId)));
      Console.Out.Flush();
      _ = Console.In.Read();
      exitCode = 0;
    }
    catch (Exception error) { Console.Error.WriteLine(error); }
    return true;
  }

  private static async Task Settle(CancellationToken token)
  { await Task.Delay(180, token); _ = DwmFlush(); }

  private static Geometry CaptureGeometry(NativeWallpaperTarget target)
  {
    var outerRead = GetWindowRect(target.Handle, out var outer);
    var frameRead = DwmGetFrame(target.Handle, 9, out var frame, Marshal.SizeOf<NativeWallpaperWindows.Rect>());
    Require(outerRead && frameRead == 0,
      "Could not read private window geometry.");
    static Rectangle Rect(NativeWallpaperWindows.Rect r) => Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    return new Geometry(Rect(outer), Rect(frame), target.GetClientBounds(true));
  }

  private static Dictionary<string, uint> SampleBorder(NativeWallpaperTarget target)
  {
    Require(NativeDwmBorder.IsDiagnosticTarget(target), "Refusing to sample a window not owned by this diagnostic.");
    var frame = CaptureGeometry(target).Frame;
    var samples = new Dictionary<string, uint>();
    var dc = GetDC(IntPtr.Zero);
    Require(dc != IntPtr.Zero, "Could not obtain a private border sampling DC.");
    try
    {
      foreach (var fraction in new[] { .25, .5, .75 })
        foreach (var inset in new[] { 0, 1 })
        {
          var x = frame.Left + (int)(frame.Width * fraction);
          var y = frame.Top + (int)(frame.Height * fraction);
          foreach (var point in new[] { new Point(x, frame.Top + inset), new Point(x, frame.Bottom - 1 - inset),
              new Point(frame.Left + inset, y), new Point(frame.Right - 1 - inset, y) })
          {
            if (GetAncestor(WindowFromPoint(point), 2) != target.Handle) continue;
            var color = GetPixel(dc, point.X, point.Y);
            if (color != uint.MaxValue) samples[$"{point.X},{point.Y}"] = color;
          }
        }
    }
    finally { ReleaseDC(IntPtr.Zero, dc); }
    Require(samples.Count >= 12, "The private border fixture is obscured; no other window pixels were sampled.");
    return samples;
  }

  private static List<string> ChangedKeys(IReadOnlyDictionary<string, uint> left, IReadOnlyDictionary<string, uint> right) =>
    left.Where(pair => right.TryGetValue(pair.Key, out var value) && value != pair.Value).Select(pair => pair.Key).ToList();

  private static void RequireMatches(IReadOnlyDictionary<string, uint> expected, IReadOnlyDictionary<string, uint> actual,
    IReadOnlyCollection<string> keys, string message) =>
    Require(keys.Count > 0 && keys.All(key => expected.TryGetValue(key, out var first) &&
      actual.TryGetValue(key, out var second) && first == second), message);

  private static void RequireAlpha255(IntPtr handle) => Require(
    NativeWallpaperWindows.GetLayeredWindowAttributes(handle, out _, out var alpha, out var flags) && alpha == 255 && flags == 2,
    "The private window's original layered alpha was not restored.");

  private static void SaveOwnWindow(FixtureWindow window, string path)
  {
    Require(NativeWallpaperWindows.GetWindowThreadProcessId(window.Handle, out var owner) != 0 && owner == Environment.ProcessId,
      "Refusing to capture another process's window.");
    using var bitmap = new Bitmap(window.Width, window.Height);
    using (var graphics = Graphics.FromImage(bitmap))
    {
      var dc = graphics.GetHdc();
      try { Require(PrintWindow(window.Handle, dc, 0), "The private fixture image could not be rendered."); }
      finally { graphics.ReleaseHdc(dc); }
    }
    bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
  }

  private sealed class FixtureWindow : Form
  {
    public FixtureWindow()
    {
      Text = "codex dream skin · private border fixture";
      FormBorderStyle = FormBorderStyle.Sizable;
      StartPosition = FormStartPosition.Manual;
      ShowInTaskbar = false;
      BackColor = Color.FromArgb(26, 30, 36);
      ForeColor = Color.White;
      Controls.Add(new Label { Text = "Private border test\r\nNo official client content", Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 16), AutoSize = false });
    }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
      get { var value = base.CreateParams; value.ExStyle |= 0x08000000 | 0x80; return value; }
    }
    protected override void WndProc(ref Message message)
    {
      if (message.Msg == 0x21) { message.Result = new IntPtr(3); return; }
      base.WndProc(ref message);
    }
  }

  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException(message); }
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr window, string name);
  [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeWallpaperWindows.Rect rectangle);
  [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetFrame(IntPtr window,
    int attribute, out NativeWallpaperWindows.Rect rectangle, int size);
  [DllImport("dwmapi.dll")] private static extern int DwmFlush();
  [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
  [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
  [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
  [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
  [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
  [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
}
