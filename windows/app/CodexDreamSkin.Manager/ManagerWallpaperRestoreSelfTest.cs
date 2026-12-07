using System.Diagnostics;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms.Integration;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PixelFormats = System.Windows.Media.PixelFormats;

namespace CodexDreamSkin.Manager;

// Explicit native diagnostic. The only target is our own tagged, non-activating
// offscreen form. No official window is discovered, captured or manipulated.
internal static class ManagerWallpaperRestoreSelfTest
{
  private const int MinimizeWithoutActivation = 7;
  private const int ShowWithoutActivation = 4;
  private const int Reveal = 43;
  private static readonly Color Marker = Color.FromArgb(45, 172, 109);
  private sealed record RestoreSample(string Media, int Cycle, double HideMs, double RestoreMs,
    int GuardPid, long UnderlayHwnd, bool CheckedStillMarker, bool CheckedVideoClock);

  internal static int Run(string outputDirectory)
  {
    if (!Path.IsPathFullyQualified(outputDirectory)) return 2;
    SettingsStore.EnsureNoReparsePoints(outputDirectory);
    Directory.CreateDirectory(outputDirectory);
    var root = Directory.CreateDirectory(Path.Combine(outputDirectory, "fixtures-" + Guid.NewGuid().ToString("N"))).FullName;
    var samples = new List<RestoreSample>();
    var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
    var before = NativeWallpaperWindows.GetForegroundWindow();
    app.Startup += async (_, _) =>
    {
      string? failure = null;
      try { await CheckAsync(root, samples); }
      catch (Exception error) { failure = error.ToString(); }
      try
      {
        SettingsStore.EnsureNoReparsePoints(root);
        Directory.Delete(root, recursive: true);
      }
      catch (Exception error) { failure = string.Join(Environment.NewLine, failure, error); }
      File.WriteAllText(Path.Combine(outputDirectory, "wallpaper-restore.json"), JsonSerializer.Serialize(new
      {
        Passed = failure == null, Failure = failure, CompletedCycles = samples.Count, Samples = samples,
        Clock = "From immediately before ShowWindow to observing the layer presented in the correct z-order and bounds, with playback resumed. Wallpaper fallback timer stopped.",
        ForegroundUnchanged = before == NativeWallpaperWindows.GetForegroundWindow(),
      }, new JsonSerializerOptions { WriteIndented = true }));
      app.Shutdown(failure == null ? 0 : 1);
    };
    return app.Run();
  }

  private static async Task CheckAsync(string root, List<RestoreSample> samples)
  {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var token = deadline.Token;
    var imagePath = Path.Combine(root, "marker.png");
    using (var bitmap = new Bitmap(320, 180))
    {
      using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Marker);
      bitmap.Save(imagePath, ImageFormat.Png);
    }
    var videoPath = Path.Combine(root, "marker.mp4");
    var videoFrames = new[] { VideoFrame(90, 145, 35), VideoFrame(165, 75, 155) };
    await Task.Run(() => WallpaperVideoEncoder.EncodeFixture(videoPath, 320, 180,
      Enumerable.Range(0, 90).Select(index => videoFrames[index / 15 % 2]).ToArray(), token), token);

    using var fixture = new PrivateForm
    {
      Bounds = new Rectangle(SystemInformation.VirtualScreen.Right + 80, SystemInformation.VirtualScreen.Top + 64, 320, 180),
    };
    var handle = fixture.Handle;
    fixture.Show();
    Require(NativeWallpaperWindows.SetWindowPos(handle, new IntPtr(1), fixture.Left, fixture.Top, fixture.Width, fixture.Height,
      0x0010 | 0x0040), "Could not show our private offscreen target.");
    using var self = Process.GetCurrentProcess();
    var target = new NativeWallpaperTarget(self.Id, self.StartTime.ToUniversalTime().Ticks, Environment.ProcessPath!, handle.ToInt64());
    Require(SetProp(handle, NativeDwmBorder.DiagnosticProperty, new IntPtr(self.Id)) && NativeDwmBorder.IsDiagnosticTarget(target),
      "The diagnostic window identity was not established.");
    Require(!Layered(handle), "The fixture unexpectedly started layered.");
    using var host = NativeWallpaperHost.ForDiagnosticWindow(Path.Combine(root, "cache"), target);
    foreach (var (kind, path) in new[] { (WallpaperKind.Image, imagePath), (WallpaperKind.Video, videoPath) })
    {
      await host.ApplyAsync(path, kind, Array.Empty<string>(), token, new(Reveal, WallpaperFitMode.Fit));
      var underlay = host.UnderlayHandle;
      var window = (Form)Control.FromHandle(underlay)!;
      var surface = (WallpaperPreviewSurface)window.Controls.OfType<ElementHost>().Single().Child;
      var guard = Field<NativeOpacityLease>(host, "_lease").GuardProcessId;
      var generation = host.ActiveGeneration;
      var player = kind == WallpaperKind.Video ? host.SharePlayingVideo()?.Player : null;
      Require(kind != WallpaperKind.Video || player != null, "The synthetic video never acquired a live decoder.");
      if (kind == WallpaperKind.Image) File.Move(imagePath, imagePath + ".offline");
      // An event is the only way to complete the assertions below, even on slow CI machines.
      var timer = Field<System.Windows.Forms.Timer>(host, "_timer");
      timer.Stop();
      for (var cycle = 0; cycle < 3; cycle++)
      {
        var elapsed = Stopwatch.StartNew();
        ShowWindow(handle, MinimizeWithoutActivation);
        await Until(() => NativeWallpaperWindows.IsIconic(handle) && !Visible(underlay) && !surface.IsPlaying, token,
          "Minimizing the target did not hide and pause the wallpaper with polling disabled.");
        var hideMs = elapsed.Elapsed.TotalMilliseconds;
        if (cycle == 0)
        {
          await Task.Delay(100, token);
          var pausedAt = player?.Position;
          await Task.Delay(200, token);
          if (pausedAt.HasValue)
            Require((player!.Position - pausedAt.Value).Duration() < TimeSpan.FromMilliseconds(40), "Hidden video decoder kept advancing.");
        }
        Require(surface.IsReady && surface.SourcePath == path && host.IsActive && !host.IsPaused && AlphaMatches(handle) &&
          Field<NativeOpacityLease>(host, "_lease").GuardProcessId == guard, "Minimize released the active wallpaper, opacity or guard.");

        elapsed.Restart();
        ShowWindow(handle, ShowWithoutActivation);
        await Until(() => target.HasVisibleWindow() && Visible(underlay) && surface.IsPlaying &&
          NativeWallpaperWindows.GetWindow(underlay, 3) == handle && window.Bounds == target.GetClientBounds(true), token,
          "Restore did not show the wallpaper in the correct position with polling disabled. " + host.LastError);
        var restoreMs = elapsed.Elapsed.TotalMilliseconds;
        Require(host.UnderlayHandle == underlay && host.ActiveGeneration == generation && AlphaMatches(handle) &&
          Field<NativeOpacityLease>(host, "_lease").GuardProcessId == guard && !timer.Enabled,
          "Restore replaced the presentation or relied on polling.");
        if (player != null)
        {
          Require(ReferenceEquals(player, host.SharePlayingVideo()?.Player), "Restore replaced the video decoder.");
          var resumedAt = player.Position;
          await Until(() => (player.Position - resumedAt).Duration() > TimeSpan.FromMilliseconds(50), token,
            "The restored video clock did not advance.");
        }
        else CheckMarker(surface);
        var foreground = NativeWallpaperWindows.GetForegroundWindow();
        Require(foreground != handle && foreground != underlay, "The wallpaper or fixture took input focus.");
        samples.Add(new(kind.ToString(), cycle + 1, Math.Round(hideMs, 1), Math.Round(restoreMs, 1), guard, underlay.ToInt64(),
          kind == WallpaperKind.Image, player != null));
      }

      // Rapid reversals queue old notifications. The final native window state wins.
      ShowWindow(handle, MinimizeWithoutActivation);
      ShowWindow(handle, ShowWithoutActivation);
      ShowWindow(handle, MinimizeWithoutActivation);
      await Until(() => !Visible(underlay) && !surface.IsPlaying, token, "Rapid state changes left an orphaned wallpaper visible.");
      ShowWindow(handle, ShowWithoutActivation);
      await Until(() => Visible(underlay) && surface.IsPlaying && AlphaMatches(handle), token, "Rapid restore lost the wallpaper.");

      host.Pause();
      ShowWindow(handle, MinimizeWithoutActivation);
      ShowWindow(handle, ShowWithoutActivation);
      await Task.Delay(225, token);
      Require(host.IsPaused && !Visible(underlay) && !Layered(handle), "A queued event overrode manual pause.");
      host.Resume();
      Require(host.IsActive && AlphaMatches(handle) && Visible(underlay), "Explicit resume failed.");
      timer.Stop();
      ShowWindow(handle, MinimizeWithoutActivation);
      await Until(() => !Visible(underlay) && !surface.IsPlaying, token, "Final minimize did not settle.");
      host.Remove();
      ShowWindow(handle, ShowWithoutActivation);
      await Task.Delay(200, token);
      Require(!host.IsActive && !host.IsPaused && !NativeWallpaperWindows.IsWindow(underlay) && !Layered(handle),
        "Removing the minimized wallpaper did not restore the target's original presentation.");
    }
  }

  private static byte[] VideoFrame(byte red, byte green, byte blue)
  {
    var pixels = new byte[320 * 180 * 4];
    for (var i = 0; i < pixels.Length; i += 4)
    {
      pixels[i] = blue; pixels[i + 1] = green; pixels[i + 2] = red; pixels[i + 3] = 255;
    }
    return pixels;
  }

  private static async Task Until(Func<bool> condition, CancellationToken token, string detail)
  {
    var elapsed = Stopwatch.StartNew();
    while (!condition())
    {
      if (elapsed.Elapsed > TimeSpan.FromSeconds(3)) throw new InvalidOperationException(detail);
      await Task.Delay(5, token);
    }
  }

  private static void CheckMarker(WallpaperPreviewSurface surface)
  {
    surface.UpdateLayout();
    var width = (int)surface.ActualWidth;
    var height = (int)surface.ActualHeight;
    Require(width > 0 && height > 0, "The restored still has no drawing area.");
    var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
    image.Render(surface);
    var pixel = new byte[4];
    image.CopyPixels(new System.Windows.Int32Rect(width / 2, height / 2, 1, 1), pixel, 4, 0);
    Require(Math.Abs(pixel[0] - Marker.B) + Math.Abs(pixel[1] - Marker.G) + Math.Abs(pixel[2] - Marker.R) <= 5,
      "The restored still did not draw its marker into its own rendering surface.");
  }

  private static T Field<T>(NativeWallpaperHost host, string name) where T : class =>
    typeof(NativeWallpaperHost).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(host) as T ??
      throw new InvalidOperationException("Missing native fixture state: " + name);
  private static bool Layered(IntPtr handle) => (NativeWallpaperWindows.GetWindowLongPtr(handle, -20).ToInt64() & 0x80000) != 0;
  private static bool AlphaMatches(IntPtr handle) => Layered(handle) &&
    NativeWallpaperWindows.GetLayeredWindowAttributes(handle, out _, out var alpha, out var flags) && (flags & 2) != 0 &&
    alpha == NativeWallpaperHost.AlphaForReveal(Reveal);
  private static bool Visible(IntPtr handle) => NativeWallpaperWindows.IsWindowVisible(handle) &&
    NativeWallpaperWindows.DwmGetWindowAttribute(handle, 14, out var cloaked, 4) == 0 && cloaked == 0;
  private static void Require(bool passed, string message) { if (!passed) throw new InvalidOperationException(message); }

  private sealed class PrivateForm : Form
  {
    internal PrivateForm()
    {
      FormBorderStyle = FormBorderStyle.None;
      ShowInTaskbar = false;
      StartPosition = FormStartPosition.Manual;
      AutoScaleMode = AutoScaleMode.None;
    }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
      get { var value = base.CreateParams; value.ExStyle |= 0x08000000 | 0x80; return value; }
    }
  }

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern bool SetProp(IntPtr handle, string property, IntPtr value);
  [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);
}
