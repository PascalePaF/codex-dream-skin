using System.Windows.Threading;
using Wpf = System.Windows;
using WpfMedia = System.Windows.Media;
using WpfImaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Private image fixtures and off-screen WPF rendering only. No application
// window is created, inspected, activated, paused, or changed by this suite.
internal static class ManagerA7PresentationSelfTest
{
  public static void Run()
  {
    if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
      throw new InvalidOperationException("A7 presentation checks require an STA thread.");
    Parameters();
    Geometry();
    ManagerFramingSelfTest.Run();
    ColorAndShader();
    PlaybackConfiguration();
    PausePolicy();
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "a7-presentation-fixture-" + Guid.NewGuid().ToString("N")));
    SettingsStore.EnsureNoReparsePoints(root);
    Directory.CreateDirectory(root);
    try { SurfaceLifecycle(root); }
    finally
    {
      var prefix = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (!root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(root).StartsWith("a7-presentation-fixture-", StringComparison.Ordinal))
        throw new IOException("Unexpected A7 presentation fixture location.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var item in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(item);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void Parameters()
  {
    var original = WallpaperPresentation.Default;
    Require(original.ZoomPercent == 100 && original.OffsetXPercent == 0 && original.OffsetYPercent == 0 &&
      WallpaperImageEffects.IsNeutral(original) && original.PlaybackSpeed == 1 && original.IsMuted &&
      !original.PauseWhenFullscreen && !original.PauseOnBattery, "A7 changed neutral defaults.");
    new WallpaperPresentation(60, WallpaperFitMode.Tile)
    {
      ZoomPercent = 300, OffsetXPercent = -100, OffsetYPercent = 100, Brightness = 100, Contrast = -100,
      Saturation = 100, Hue = -180, Gamma = .2, PlaybackSpeed = 3, IsMuted = false,
      PauseOnBattery = true, PauseWhenFullscreen = true,
    }.Validate();
    foreach (var invalid in new[]
    {
      original with { RevealPercent = -1 }, original with { RevealPercent = 101 },
      original with { ZoomPercent = 24.99 }, original with { ZoomPercent = 300.01 },
      original with { OffsetXPercent = -101 }, original with { OffsetYPercent = 101 },
      original with { Brightness = -101 }, original with { Contrast = 101 },
      original with { Saturation = 101 }, original with { Hue = 181 },
      original with { Gamma = .19 }, original with { Gamma = 3.01 },
      original with { PlaybackSpeed = .24 }, original with { PlaybackSpeed = 3.01 },
      original with { ZoomPercent = double.NaN }, original with { OffsetXPercent = double.PositiveInfinity },
      original with { OffsetYPercent = double.NegativeInfinity }, original with { Gamma = double.NaN },
      original with { PlaybackSpeed = double.PositiveInfinity },
    }) Throws<ArgumentOutOfRangeException>(invalid.Validate);
    Require(NativeWallpaperHost.AlphaForReveal(60) == 102 && NativeWallpaperHost.AlphaForReveal(0) == 255 &&
      NativeWallpaperHost.AlphaForReveal(100) == 0 && NativeWallpaperHost.AlphaForReveal(101) == 0, "Native 100-percent opacity boundary is wrong.");
    var snapshot = original with { Brightness = 15, ZoomPercent = 120, IsMuted = false };
    var next = snapshot with { Brightness = -40 };
    Require(snapshot.Brightness == 15 && next.ZoomPercent == 120 && !next.IsMuted && original.Brightness == 0,
      "Presentation drafts did not retain immutable independent snapshots.");
  }

  private static void Geometry()
  {
    var source = new Size(4, 2);
    var target = new Size(8, 8);
    foreach (var mode in Enum.GetValues<WallpaperFitMode>())
      Require(NativeWallpaperHost.PresentationRectangle(source, target, mode) ==
        NativeWallpaperHost.PresentationRectangle(source, target, new WallpaperPresentation(25, mode)),
        "Neutral A7 geometry changed the A5 pixel contract for " + mode);
    var zoomed = WallpaperPresentation.Default with { ZoomPercent = 200, OffsetXPercent = 50, OffsetYPercent = -25 };
    Require(NativeWallpaperHost.PresentationRectangle(source, target, zoomed) == new RectangleF(-8, -6, 32, 16),
      "Zoom or target-relative position geometry is wrong.");
    var tiled = new WallpaperPresentation(25, WallpaperFitMode.Tile) { ZoomPercent = 150, OffsetXPercent = 25, OffsetYPercent = -50 };
    Require(NativeWallpaperHost.PresentationRectangle(source, target, tiled) == new RectangleF(2, -4, 6, 3),
      "Tile size and translated repeat origin do not use original pixels.");
    var drawing = new WpfMedia.GeometryDrawing(WpfMedia.Brushes.Red, null, new WpfMedia.RectangleGeometry(new Wpf.Rect(0, 0, 4, 2)));
    var brush = NativeWallpaperHost.CreatePresentationBrush(drawing, source, new Size(1920, 1080),
      new WallpaperPresentation(25, WallpaperFitMode.Center) { OffsetXPercent = 10 }, 4, 4);
    Require(brush.Viewport == new Wpf.Rect(1150 / 4d, 539 / 4d, 1, .5),
      "A reduced preview did not calculate Center/offset against the real client dimensions.");
    Require(brush.TileMode == WpfMedia.TileMode.None, "Center unexpectedly repeats.");
  }

  private static void ColorAndShader()
  {
    var original = WallpaperPresentation.Default;
    var color = Color.FromArgb(147, 61, 112, 203);
    Require(WallpaperImageEffects.TransformPixel(color, original) == color, "Neutral color transform changes pixels.");
    var gray = WallpaperImageEffects.TransformPixel(color, original with { Saturation = -100 });
    Require(gray.R == gray.G && gray.G == gray.B && gray.A == 147, "Desaturation lost luminance/alpha.");
    Require(WallpaperImageEffects.TransformPixel(color, original with { Contrast = -100 }) == Color.FromArgb(147, 128, 128, 128),
      "Minimum contrast did not flatten to middle gray.");
    Require(WallpaperImageEffects.TransformPixel(color, original with { Brightness = 100 }) == Color.FromArgb(147, 255, 255, 255) &&
      WallpaperImageEffects.TransformPixel(color, original with { Brightness = -100 }) == Color.FromArgb(147, 0, 0, 0),
      "Brightness bounds do not saturate correctly.");
    Require(WallpaperImageEffects.TransformPixel(color, original with { Gamma = 2 }).R > color.R &&
      WallpaperImageEffects.TransformPixel(color, original with { Hue = 120 }) != color, "Gamma or hue is a no-op.");
    var bytecode = WallpaperImageEffects.CompileShader();
    Require(bytecode.Length > 16 && bytecode[0] == 0 && bytecode[1] == 2 && bytecode[2] == 255 && bytecode[3] == 255 &&
      ReferenceEquals(bytecode, WallpaperImageEffects.CompileShader()), "Shader is not cached PS 2.0 bytecode.");
    using var surface = new WallpaperPreviewSurface();
    var solid = Color.FromArgb(255, 61, 112, 203);
    Require(surface.TrySetStaticPreview(Solid(solid)), "A private image could not be displayed.");
    foreach (var adjusted in new[]
    {
      original, original with { Saturation = -100 }, original with { Brightness = 20 },
      original with { Contrast = 45 }, original with { Hue = 72 }, original with { Gamma = 1.8 },
      original with { Brightness = -10, Contrast = 30, Saturation = 40, Hue = -110, Gamma = .8 },
    })
    {
      surface.SetPresentation(adjusted);
      var actual = RenderPixel(surface, 16, 16, 8, 8);
      var expected = WallpaperImageEffects.TransformPixel(solid, adjusted);
      Require(Math.Abs(actual.R - expected.R) <= 3 && Math.Abs(actual.G - expected.G) <= 3 &&
        Math.Abs(actual.B - expected.B) <= 3 && actual.A == 255,
        $"Off-screen shader differs from the shared color algorithm: actual {actual}, expected {expected}.");
    }
    surface.SetPresentation(original);
    Require(surface.MediaVisual.Effect is null, "Neutral settings did not remove the shader.");
    surface.ReferencePixelSize = new Size(32, 16);
    surface.SetPresentation(new WallpaperPresentation(25, WallpaperFitMode.Center));
    Require(RenderPixel(surface, 16, 8, 0, 0).ToArgb() == Color.Black.ToArgb(),
      "Center in a scaled preview used control pixels instead of target pixels.");
  }

  private static void PausePolicy()
  {
    using var session = new WallpaperDisplaySession();
    int changes = 0;
    session.Changed += () => changes++;
    session.Update(displayOff: true);
    session.Update(displayOff: true);
    session.Update(locked: true);
    session.Update(disconnected: true);
    session.Update(locked: false);
    Require(session.PauseReason == "Windows 会话已断开" && changes == 3, "Duplicate and overlapping display signals must not restart playback.");
    session.Update(disconnected: false);
    Require(session.PauseReason == "显示器已关闭", "Reconnect must respect a display that is still off.");
    session.Update(displayOff: false);
    Require(session.PauseReason is null && changes == 5, "Playback did not become available after the last pause reason cleared.");
    var both = WallpaperPresentation.Default with { PauseOnBattery = true, PauseWhenFullscreen = true };
    Require(AutomaticPausePolicy.Evaluate(WallpaperPresentation.Default, new(true, true)) is null,
      "Disabled automatic pause still pauses wallpaper.");
    Require(AutomaticPausePolicy.Evaluate(both, new(true, false)) == "电池供电" &&
      AutomaticPausePolicy.Evaluate(both, new(false, true)) == "其他应用正在全屏" &&
      AutomaticPausePolicy.Evaluate(both, new(false, false)) is null, "Automatic pause reason selection is wrong.");
    Require(!AutomaticPausePolicy.MayAutomaticallyResume(true, "电池供电", null) &&
      !AutomaticPausePolicy.MayAutomaticallyResume(false, null, null) &&
      !AutomaticPausePolicy.MayAutomaticallyResume(false, "电池供电", "其他应用正在全屏") &&
      AutomaticPausePolicy.MayAutomaticallyResume(false, "电池供电", null), "Automatic recovery overrides manual pause.");
    Require(AutomaticPausePolicy.IsBatteryPower(0, 1) && !AutomaticPausePolicy.IsBatteryPower(1, 1) &&
      !AutomaticPausePolicy.IsBatteryPower(255, 255) && !AutomaticPausePolicy.IsBatteryPower(0, 128),
      "Power detection mistakes AC/unknown/no-battery for battery power.");
    var monitor = new Rectangle(-1920, 0, 1920, 1080);
    Require(AutomaticPausePolicy.CoversMonitor(monitor, monitor) &&
      !AutomaticPausePolicy.CoversMonitor(new Rectangle(-1920, 0, 1920, 1040), monitor) &&
      !AutomaticPausePolicy.CoversMonitor(new Rectangle(0, 0, 1920, 1080), monitor),
      "Fullscreen geometry mistakes work-area maximization or another monitor for covering the target.");
  }

  private static void PlaybackConfiguration()
  {
    var presentation = WallpaperPresentation.Default with { IsMuted = false, PlaybackSpeed = 1.5 };
    using var surface = new WallpaperPreviewSurface();
    Require(surface.AllowAudio, "The native surface's default audio permission changed.");
    surface.AllowAudio = false;
    surface.SetPresentation(presentation);
    Require(surface.ActualIsMuted && !surface.Presentation.IsMuted,
      "Preview-only muting changed the saved draft or failed to suppress audio.");
    var player = new WpfMedia.MediaPlayer(); // No Open: no media or client is touched.
    try
    {
      WallpaperPreviewSurface.ConfigurePlayer(player, presentation, allowAudio: true, surfaceAllowsAudio: false);
      Require(player.IsMuted && player.SpeedRatio == 1.5, "Preview muting or playback speed did not reach MediaPlayer.");
      WallpaperPreviewSurface.ConfigurePlayer(player, presentation, allowAudio: true);
      Require(!player.IsMuted, "Native playback ignored the user's unmuted setting.");
      WallpaperPreviewSurface.ConfigurePlayer(player, presentation, allowAudio: false);
      Require(player.IsMuted, "Preparation/automatic pause leaked audio.");
      WallpaperPreviewSurface.ConfigurePlayer(player, presentation with { PlaybackSpeed = .25, IsMuted = true }, allowAudio: true);
      Require(player.IsMuted && player.SpeedRatio == .25, "The lower speed or explicit mute was ignored.");
    }
    finally { player.Close(); }
  }

  private static void SurfaceLifecycle(string root)
  {
    var path = Path.Combine(root, "source.png");
    using (var bitmap = new Bitmap(24, 12))
    {
      using var graphics = Graphics.FromImage(bitmap);
      graphics.Clear(Color.CornflowerBlue);
      bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
    var oldContext = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    try
    {
      using var surface = new WallpaperPreviewSurface(Path.Combine(root, "cache"));
      var item = new WallpaperItem(path, "Fixture", ".PNG", WallpaperKind.Image, new FileInfo(path).Length, DateTime.UtcNow);
      Pump(surface.SetSourceAsync(item));
      Require(surface.IsReady && surface.SourcePixelSize == new Size(24, 12) && surface.SourcePath == path,
        "Preview failed to load original-size media.");
      surface.SetPresentation(WallpaperPresentation.Default with { ZoomPercent = 140, Hue = 30, PlaybackSpeed = 1.5, IsMuted = false });
      Require(surface.SourcePath == path && surface.SourcePixelSize == new Size(24, 12), "Parameter editing reopened/replaced the source.");
      using (var unlocked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Require(unlocked.Length > 0, "Preview retained a lock on the source image.");
      var pending = surface.LoadAsync(path, WallpaperKind.Image);
      var wasPending = !pending.IsCompleted;
      surface.CloseMedia();
      if (wasPending) Throws<OperationCanceledException>(() => Pump(pending));
      else Pump(pending);
      Require(!surface.IsReady && surface.SourcePath is null, "A canceled load revived a closed preview.");
      var invalidPath = Path.Combine(root, "invalid.png");
      File.WriteAllText(invalidPath, "private corrupt image");
      var failed = false;
      surface.MediaFailed += (_, _) => failed = true;
      Pump(surface.SetSourceAsync(item with { Path = invalidPath }, Solid(Color.Red)));
      Require(failed && surface.LastFailure is not null && surface.IsReady, "A corrupt preview failed silently or discarded the fallback.");
      surface.CloseMedia();
    }
    finally { SynchronizationContext.SetSynchronizationContext(oldContext); }
  }

  private static WpfImaging.BitmapSource Solid(Color color)
  {
    var pixels = new byte[] { color.B, color.G, color.R, color.A };
    var source = WpfImaging.BitmapSource.Create(1, 1, 96, 96, WpfMedia.PixelFormats.Bgra32, null, pixels, 4);
    source.Freeze();
    return source;
  }

  internal static Color RenderPixel(Wpf.FrameworkElement element, int width, int height, int x, int y)
  {
    element.Measure(new Wpf.Size(width, height));
    element.Arrange(new Wpf.Rect(0, 0, width, height));
    element.UpdateLayout();
    var bitmap = new WpfImaging.RenderTargetBitmap(width, height, 96, 96, WpfMedia.PixelFormats.Pbgra32);
    bitmap.Render(element);
    var pixel = new byte[4];
    bitmap.CopyPixels(new Wpf.Int32Rect(x, y, 1, 1), pixel, 4, 0);
    return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
  }

  private static void Pump(Task task)
  {
    if (!task.IsCompleted)
    {
      var frame = new DispatcherFrame();
      var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
      var started = DateTime.UtcNow;
      timer.Tick += (_, _) => { if (task.IsCompleted || DateTime.UtcNow - started > TimeSpan.FromSeconds(15)) frame.Continue = false; };
      timer.Start();
      try { Dispatcher.PushFrame(frame); }
      finally { timer.Stop(); }
      if (!task.IsCompleted) throw new TimeoutException("A7 private preview operation timed out.");
    }
    task.GetAwaiter().GetResult();
  }
  private static void Throws<T>(Action action) where T : Exception
  {
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name + " from invalid A7 presentation input.");
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException(message); }
}
