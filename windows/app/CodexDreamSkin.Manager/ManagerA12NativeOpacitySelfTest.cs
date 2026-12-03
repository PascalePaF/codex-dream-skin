using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal static partial class ManagerA12PresentationSelfTest
{
  private const string NativeWorkerArgument = "--a12-opacity-fixture-worker";
  private sealed record NativeWorkerReady(int GuardProcessId);

  // Explicit diagnostic only. Both windows and the worker are owned by this
  // process family. No desktop pixels, input injection, or official HWNDs.
  internal static int RunNative(string outputDirectory)
  {
    var output = Path.GetFullPath(outputDirectory);
    SettingsStore.EnsureNoReparsePoints(output); Directory.CreateDirectory(output);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
    var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
    SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
    var exitCode = 1;
    async void Begin(object? sender, EventArgs args)
    {
      app.Startup -= Begin;
      OpacityFixture? behind = null, targetWindow = null;
      NativeOpacityLease? lease = null;
      Process? worker = null, guard = null;
      var foregroundBefore = NativeWallpaperWindows.GetForegroundWindow();
      var observations = new List<object>();
      var checks = new List<string>();
      string? failure = null;
      try
      {
        var work = Screen.PrimaryScreen?.WorkingArea ?? throw new InvalidOperationException("No display is available.");
        var rectangle = new Rectangle(work.Left + 48, work.Top + 48, 320, 180);
        behind = new OpacityFixture { Bounds = rectangle, BackColor = Color.FromArgb(25, 100, 170) };
        targetWindow = new OpacityFixture { Bounds = rectangle, BackColor = Color.FromArgb(235, 190, 60) };
        ShowPrivate(behind); ShowPrivate(targetWindow);
        using var self = Process.GetCurrentProcess();
        var target = new NativeWallpaperTarget(self.Id, self.StartTime.ToUniversalTime().Ticks, Environment.ProcessPath!, targetWindow.Handle.ToInt64());
        Require(SetProp(target.Handle, NativeDwmBorder.DiagnosticProperty, new IntPtr(self.Id)), "Could not mark the private target.");
        Require(NativeDwmBorder.IsDiagnosticTarget(target), "The fixture target identity is invalid.");
        var originalStyle = NativeWallpaperWindows.GetWindowLongPtr(target.Handle, -20).ToInt64();
        Require((originalStyle & 0x80000) == 0, "The fixture unexpectedly started layered.");
        var center = new Point(rectangle.Left + 160, rectangle.Top + 90);
        await Task.Delay(150, deadline.Token);
        Require(WindowFromPoint(center) == target.Handle, "The private front fixture is obscured; no input test was attempted.");
        lease = await Task.Run(() => NativeOpacityLease.CreateForDiagnosticWindow(target, 255), deadline.Token);
        foreach (var reveal in new[] { 0, 60, 99, 100 })
        {
          deadline.Token.ThrowIfCancellationRequested();
          lease.SetAlpha(NativeWallpaperHost.AlphaForReveal(reveal));
          await Task.Delay(150, deadline.Token);
          Require(NativeWallpaperWindows.GetLayeredWindowAttributes(target.Handle, out _, out var alpha, out var flags) &&
            alpha == WallpaperPresentation.WindowAlphaForReveal(reveal) && (flags & 2) != 0 && lease.IsManaged,
            "A native endpoint did not apply the exact requested alpha.");
          var hit = WindowFromPoint(center);
          Require(hit == (reveal == 100 ? behind.Handle : target.Handle), "Native hit testing did not follow actual zero/nonzero alpha.");
          Require(targetWindow.Bounds == rectangle && target.IsAlive() && NativeWallpaperWindows.IsWindowVisible(target.Handle),
            "Applying alpha changed the fixture's identity, geometry or visibility flag.");
          RequireNoFixtureForeground(targetWindow, behind);
          observations.Add(new { RevealPercent = reveal, Alpha = alpha, HitOwnBehind = hit == behind.Handle });
        }
        checks.Add("0-60-99-100 map to actual alpha 255-102-3-0; zero lets point hit the owned background window");
        lease.Dispose(); lease = null;
        await Task.Delay(150, deadline.Token);
        Require(NativeWallpaperWindows.GetWindowLongPtr(target.Handle, -20).ToInt64() == originalStyle &&
          WindowFromPoint(center) == target.Handle, "Normal disposal failed to restore the original style and input hit target.");
        checks.Add("normal disposal restores exact original style and hit testing after alpha zero");

        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
          UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
          RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(NativeWorkerArgument);
        start.ArgumentList.Add(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(target)));
        worker = new Process { StartInfo = start };
        Require(worker.Start(), "The owned recovery worker did not start.");
        var started = worker.StartTime.ToUniversalTime().Ticks;
        var readyLine = await worker.StandardOutput.ReadLineAsync(deadline.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), deadline.Token);
        var ready = JsonSerializer.Deserialize<NativeWorkerReady>(readyLine ?? "") ?? throw new InvalidOperationException("Invalid worker readiness.");
        guard = Process.GetProcessById(ready.GuardProcessId);
        Require(!worker.HasExited && worker.StartTime.ToUniversalTime().Ticks == started &&
          string.Equals(worker.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase),
          "The worker process identity changed.");
        Require(NativeWallpaperWindows.GetLayeredWindowAttributes(target.Handle, out _, out var zero, out _) && zero == 0,
          "The worker did not apply actual alpha zero.");
        // Only this just-created, verified helper is terminated. The target
        // fixture stays alive so its independent guard must perform restoration.
        worker.Kill();
        await worker.WaitForExitAsync(deadline.Token);
        await guard.WaitForExitAsync(deadline.Token).WaitAsync(TimeSpan.FromSeconds(6), deadline.Token);
        Require(guard.ExitCode == 0 && NativeWallpaperWindows.GetWindowLongPtr(target.Handle, -20).ToInt64() == originalStyle,
          "The independent guard failed to restore alpha zero after its owner exited.");
        await Task.Delay(150, deadline.Token);
        Require(WindowFromPoint(center) == target.Handle && targetWindow.Bounds == rectangle, "Guard restoration lost input or geometry.");
        RequireNoFixtureForeground(targetWindow, behind);
        checks.Add("independent guard restores original non-layered state after verified private alpha-zero worker termination");
        exitCode = 0;
      }
      catch (Exception error) { failure = error.ToString(); }
      finally
      {
        try { lease?.Dispose(); } catch (Exception error) { failure += Environment.NewLine + error; exitCode = 1; }
        if (worker is not null)
        {
          try { if (!worker.HasExited) { worker.Kill(); await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)); } }
          catch (Exception error) { failure += Environment.NewLine + error; exitCode = 1; }
        }
        if (guard is not null)
        {
          try { if (!guard.HasExited) await guard.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
          catch (Exception error) { failure += Environment.NewLine + error; exitCode = 1; }
        }
        var targetHandle = targetWindow is { IsHandleCreated: true } ? targetWindow.Handle : IntPtr.Zero;
        var behindHandle = behind is { IsHandleCreated: true } ? behind.Handle : IntPtr.Zero;
        targetWindow?.Dispose(); behind?.Dispose(); worker?.Dispose(); guard?.Dispose();
        var foregroundAfter = NativeWallpaperWindows.GetForegroundWindow();
        var cleaned = (targetHandle == IntPtr.Zero || !NativeWallpaperWindows.IsWindow(targetHandle)) &&
          (behindHandle == IntPtr.Zero || !NativeWallpaperWindows.IsWindow(behindHandle));
        if (!cleaned) { exitCode = 1; failure += Environment.NewLine + "Owned fixture windows remained."; }
        File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
        {
          ExitCode = exitCode, Checks = checks, Observations = observations, Failure = failure,
          ForegroundBefore = foregroundBefore.ToInt64(), ForegroundAfter = foregroundAfter.ToInt64(),
          ForegroundUnchanged = foregroundBefore == foregroundAfter, OwnWindowsCleaned = cleaned,
          OfficialClientTouched = false, DesktopPixelsCaptured = false, InputSent = false,
        }, new JsonSerializerOptions { WriteIndented = true }));
        app.Shutdown(exitCode);
      }
    }
    app.Startup += Begin; app.Run(); return exitCode;
  }

  internal static bool TryRunNativeWorker(string[] args, out int exitCode)
  {
    exitCode = 0;
    if (args.Length == 0 || args[0] != NativeWorkerArgument) return false;
    exitCode = 1;
    try
    {
      if (args.Length != 2 || args[1].Length > 8192) return true;
      var target = JsonSerializer.Deserialize<NativeWallpaperTarget>(Convert.FromBase64String(args[1]));
      if (target is null || !NativeDwmBorder.IsDiagnosticTarget(target)) return true;
      using var lease = NativeOpacityLease.CreateForDiagnosticWindow(target, 0);
      lease.SetAlpha(0);
      Console.Out.WriteLine(JsonSerializer.Serialize(new NativeWorkerReady(lease.GuardProcessId)));
      Console.Out.Flush();
      _ = Console.In.ReadLine();
      exitCode = 0;
    }
    catch { exitCode = 1; }
    return true;
  }

  private static void ShowPrivate(OpacityFixture window)
  {
    window.Show();
    Require(NativeWallpaperWindows.SetWindowPos(window.Handle, new IntPtr(-1), window.Left, window.Top,
      window.Width, window.Height, 0x0010 | 0x0040), "Could not show the owned fixture without activation.");
  }
  private static void RequireNoFixtureForeground(OpacityFixture first, OpacityFixture second)
  {
    var foreground = NativeWallpaperWindows.GetForegroundWindow();
    Require(foreground != first.Handle && foreground != second.Handle, "A private diagnostic window became foreground.");
  }
  private sealed class OpacityFixture : Form
  {
    public OpacityFixture()
    { FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None; }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    { get { var result = base.CreateParams; result.ExStyle |= 0x08000000 | 0x80; return result; } }
    protected override void WndProc(ref Message message)
    { if (message.Msg == 0x21) { message.Result = new IntPtr(3); return; } base.WndProc(ref message); }
  }
  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool SetProp(IntPtr window, string name, IntPtr value);
  [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
}
