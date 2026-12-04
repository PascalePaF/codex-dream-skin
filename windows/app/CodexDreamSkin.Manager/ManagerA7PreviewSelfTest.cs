using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Forms = System.Windows.Forms;

namespace CodexDreamSkin.Manager;

internal static class ManagerA7PreviewSelfTest
{
  // This regular self-test uses no native windows, DWM calls or user content.
  public static void Run()
  {
    var native = new FakeNative();
    var paths = new[] { native.Target.Executable };
    using var preview = new OfficialWindowPreview(native);
    var manager = new IntPtr(101);
    var bounds = new Rectangle(120, 80, 1000, 700);
    var status = preview.Update(manager, bounds, 25, paths);
    Require(status.Available && status.SourceSize == native.SourceSize && native.Registers == 1 &&
      native.LastOpacity == NativeWallpaperHost.AlphaForReveal(25) && native.LastBounds == status.DestinationBounds,
      "The verified preview did not register/update its physical rectangle and draft opacity.");
    Require(status.DestinationBounds == OfficialWindowPreview.FitBounds(bounds, native.SourceSize),
      "The thumbnail did not preserve the official window aspect ratio.");
    var canvas = new PreviewCanvasViewport();
    preview.Update(manager, bounds, 25, paths, canvas);
    canvas.ZoomAt(3, new PointF(bounds.Left + 200, bounds.Top + 300));
    var region = canvas.Layout(bounds, native.SourceSize);
    status = preview.Update(manager, bounds, 25, paths, canvas);
    Require(status.ImageBounds == region.ImageBounds && native.LastBounds == region.VisibleBounds && native.LastCrop == region.SourceCrop &&
      native.LastCrop.Width < native.SourceSize.Width && native.Registers == 1, "DWM did not receive the cropped, panned viewport.");
    canvas.Reset();
    status = preview.Update(manager, bounds, 25, paths, canvas);
    Require(native.LastCrop == new Rectangle(Point.Empty, native.SourceSize) && native.Registers == 1,
      "Fit retained a previous source crop.");
    native.SourceOpacity = 153;
    status = preview.Update(manager, bounds, 0, paths);
    Require(status.Available && status.SourceOpacity == 153 && native.LastOpacity == 255 && native.Registers == 1,
      "The module multiplied the source alpha into the draft alpha or re-registered unnecessarily.");
    preview.Update(manager, bounds, 45, paths);
    Require(native.LastOpacity == 140, "Draft transparency does not match actual wallpaper application.");
    status = preview.Update(manager, bounds, 60, paths);
    Require(status.Available && native.LastOpacity == 102, "The 60% draft transparency endpoint is not supported.");
    status = preview.Update(manager, bounds, 100, paths);
    Require(status.Available && native.LastOpacity == 0, "The 100% draft endpoint differs from actual full transparency.");
    native.SourceSize = new Size(900, 1600);
    status = preview.Update(manager, new Rectangle(140, 90, 1100, 680), 10, paths);
    Require(status.Available && status.SourceSize == native.SourceSize && native.Registers == 1 &&
      status.DestinationBounds.Height == 680 && status.DestinationBounds.Width < 1100,
      "A source resize did not update its live aspect ratio.");
    foreach (var scale in new[] { 1d, 1.5, 2d })
    {
      var viewport = new Rectangle((int)(30 * scale), (int)(50 * scale), (int)(500 * scale), (int)(350 * scale));
      var fitted = OfficialWindowPreview.FitBounds(viewport, new Size(1920, 1080));
      Require(viewport.Contains(fitted) && fitted.Width == viewport.Width &&
        Math.Abs(fitted.Height - fitted.Width * 1080d / 1920) <= 1,
        "A physical-pixel viewport lost its proportion at a different DPI.");
    }

    var registrations = native.Registers;
    native.SourceAvailable = false;
    status = preview.Update(manager, bounds, 25, paths);
    Require(!status.Available && native.Unregisters == 1 && native.Registers == registrations && !native.HasThumbnail,
      "A minimized, hidden or closed source retained a stale preview.");
    native.SourceAvailable = true;
    preview.Update(manager, bounds, 25, paths);
    Require(native.Registers == registrations + 1, "Restoring a valid source did not create a new relationship.");
    native.Target = native.Target with { StartedUtcTicks = native.Target.StartedUtcTicks + 1 };
    preview.Update(manager, bounds, 25, paths);
    Require(native.Unregisters == 2 && native.Registers == registrations + 2,
      "A reused HWND/PID did not require a new verified source identity.");
    native.DestinationAvailable = false;
    status = preview.Update(manager, bounds, 25, paths);
    Require(!status.Available && !native.HasThumbnail, "A hidden or non-owned manager retained a thumbnail.");
    native.DestinationAvailable = true;
    preview.Update(manager, bounds, 25, paths);
    preview.Hide(); preview.Hide();
    Require(!native.HasThumbnail && preview.Status == OfficialWindowPreviewStatus.Hidden, "Hide was not idempotent.");
    status = preview.Update(manager, bounds, 25, new[] { Path.Combine(Path.GetTempPath(), "ChatGPT.exe") });
    Require(!status.Available && !native.HasThumbnail, "An unverified executable was accepted as the official source.");
    status = preview.Update(manager, bounds, 101, paths);
    Require(!status.Available && !native.HasThumbnail, "Out-of-range draft opacity was accepted.");
    status = preview.Update(manager, new Rectangle(-20, -10, 100, 100), 25, paths);
    Require(status.Available && new Rectangle(Point.Empty, native.DestinationSize).Contains(status.DestinationBounds),
      "A partly clipped viewport escaped the manager's client area.");

    native.ThrowOnUpdate = true;
    status = preview.Update(manager, bounds, 25, paths);
    Require(!status.Available && !native.HasThumbnail, "A DWM update failure leaked its thumbnail relationship.");
    native.ThrowOnUpdate = false;
    native.ChangeIdentityDuringQuery = true;
    var updates = native.Updates;
    status = preview.Update(manager, bounds, 25, paths);
    Require(!status.Available && !native.HasThumbnail && native.Updates == updates,
      "An identity change between size query and composition was not rejected.");
    native.ChangeIdentityDuringQuery = false;
    native.SourceSize = Size.Empty;
    status = preview.Update(manager, bounds, 25, paths);
    Require(!status.Available && !native.HasThumbnail, "An invalid source size leaked a registration.");
    native.SourceSize = new Size(1600, 900);
    preview.Update(manager, bounds, 25, paths);
    preview.Dispose(); preview.Dispose();
    registrations = native.Registers;
    Require(!preview.Update(manager, bounds, 25, paths).Available && native.Registers == registrations && !native.HasThumbnail,
      "A disposed preview recreated native resources.");
    Require(Marshal.SizeOf<OfficialPreviewDwm.ThumbnailProperties>() == 48,
      "DWM thumbnail properties have an invalid Win32 layout.");
  }

  // Opt-in only. The parent task may wire this to an explicit diagnostic switch.
  // It creates and samples ONLY its own plain-color windows; it never targets
  // the official app, saves images, sends input or reads any user-window pixel.
  public static int RunNativeProbe(string outputDirectory)
  {
    if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
      throw new InvalidOperationException("The isolated DWM diagnostic requires STA.");
    var output = Path.GetFullPath(outputDirectory); Directory.CreateDirectory(output);
    var foreground = NativeWallpaperWindows.GetForegroundWindow();
    var sourceColor = Color.FromArgb(240, 64, 32);
    var background = Color.FromArgb(20, 60, 200);
    var samples = new List<ProbeSample>();
    var checks = new List<string>();
    string? failure = null;
    var thumbnail = IntPtr.Zero;
    var independent = false;
    var opacityResponsive = false;
    var occludedLive = false;
    var hiddenCleared = false;
    var sourceSize = Size.Empty;
    var resizedSize = Size.Empty;
    var minimizedSize = Size.Empty;
    var framedClientSize = Size.Empty;
    var framedWholeSize = Size.Empty;
    var framedClientOnly = false;
    var dpi = 0u;
    var previousContext = SynchronizationContext.Current;
    var work = Forms.Screen.PrimaryScreen?.WorkingArea ?? throw new InvalidOperationException("No visible desktop is available.");
    if (work.Width < 850 || work.Height < 400) throw new InvalidOperationException("The isolated diagnostic needs an 850×400 desktop area.");
    using var source = new ProbeWindow { BackColor = sourceColor, Bounds = new Rectangle(work.Left + 20, work.Top + 20, 320, 240) };
    using var destination = new ProbeWindow { BackColor = background, Bounds = new Rectangle(work.Left + 360, work.Top + 20, 450, 320) };
    using var cover = new ProbeWindow { BackColor = Color.FromArgb(15, 160, 30), Bounds = source.Bounds };
    using var framed = new ProbeWindow { FormBorderStyle = Forms.FormBorderStyle.FixedSingle,
      BackColor = Color.FromArgb(200, 45, 160), Location = source.Location, ClientSize = new Size(260, 170) };
    try
    {
      source.Show(); destination.Show(); PumpFrames(120);
      RequireOwn(source.Handle); RequireOwn(destination.Handle);
      dpi = NativeWallpaperWindows.GetDpiForWindow(destination.Handle);
      var originalStyle = NativeWallpaperWindows.GetWindowLongPtr(source.Handle, -20).ToInt64();
      NativeWallpaperWindows.SetWindowLongPtr(source.Handle, -20, new IntPtr(originalStyle | 0x00080000));
      Require(NativeWallpaperWindows.SetLayeredWindowAttributes(source.Handle, 0, 255, 2), "Could not configure the diagnostic source alpha.");
      Marshal.ThrowExceptionForHR(OfficialPreviewDwm.DwmRegisterThumbnail(destination.Handle, source.Handle, out thumbnail));
      Marshal.ThrowExceptionForHR(OfficialPreviewDwm.DwmQueryThumbnailSourceSize(thumbnail, out sourceSize));
      var target = OfficialWindowPreview.FitBounds(new Rectangle(20, 20, 410, 280), sourceSize);
      foreach (var sourceAlpha in new byte[] { 255, 153, 102 })
      {
        RequireOwn(source.Handle);
        Require(NativeWallpaperWindows.SetLayeredWindowAttributes(source.Handle, 0, sourceAlpha, 2), "Could not update diagnostic source alpha.");
        foreach (var thumbnailAlpha in new byte[] { 0, 102, 153, 255 })
        {
          OfficialPreviewDwm.Update(thumbnail, target, thumbnailAlpha, visible: true); PumpFrames(140);
          var pixel = SampleOwnedDestination(destination, target);
          samples.Add(new ProbeSample(sourceAlpha, thumbnailAlpha, pixel.R, pixel.G, pixel.B));
        }
      }
      var opaque = samples.Single(sample => sample.SourceAlpha == 255 && sample.ThumbnailAlpha == 255);
      var transparent = samples.Single(sample => sample.SourceAlpha == 255 && sample.ThumbnailAlpha == 0);
      Require(Distance(opaque, sourceColor) <= 12 && Distance(transparent, background) <= 12,
        "The isolated destination did not show its source at 255 and its own background at 0.");
      independent = samples.All(sample =>
      {
        var baseline = samples.Single(item => item.SourceAlpha == 255 && item.ThumbnailAlpha == sample.ThumbnailAlpha);
        return Math.Abs(sample.Red - baseline.Red) + Math.Abs(sample.Green - baseline.Green) + Math.Abs(sample.Blue - baseline.Blue) <= 12;
      });
      var middle = samples.Single(sample => sample.SourceAlpha == 255 && sample.ThumbnailAlpha == 153);
      opacityResponsive = middle.Red > transparent.Red + 30 && middle.Red < opaque.Red - 30 &&
        middle.Blue < transparent.Blue - 30 && middle.Blue > opaque.Blue + 30;
      if (independent) checks.Add("source-layered-alpha-not-multiplied-255-153-102");
      if (opacityResponsive) checks.Add("thumbnail-opacity-blends-own-background");

      Require(NativeWallpaperWindows.SetLayeredWindowAttributes(source.Handle, 0, 255, 2), "Could not restore diagnostic source alpha.");
      OfficialPreviewDwm.Update(thumbnail, target, 255, visible: true);
      cover.Show(); source.BackColor = Color.FromArgb(35, 185, 90); source.Invalidate(); source.Update(); PumpFrames(180);
      var occluded = SampleOwnedDestination(destination, target);
      occludedLive = ColorDistance(occluded, source.BackColor) <= 12;
      if (occludedLive) checks.Add("own-occluded-source-remains-live");
      cover.Hide(); source.Size = new Size(400, 240); PumpFrames(150);
      Marshal.ThrowExceptionForHR(OfficialPreviewDwm.DwmQueryThumbnailSourceSize(thumbnail, out resizedSize));
      Require(resizedSize.Width != sourceSize.Width && resizedSize.Height == sourceSize.Height,
        "The DWM source size did not update after resizing our own window.");
      checks.Add("physical-source-size-updates");

      RequireOwn(source.Handle); ShowWindow(source.Handle, 7); PumpFrames(150);
      Require(NativeWallpaperWindows.IsIconic(source.Handle), "The diagnostic source did not enter minimized state.");
      Marshal.ThrowExceptionForHR(OfficialPreviewDwm.DwmQueryThumbnailSourceSize(thumbnail, out minimizedSize));
      OfficialPreviewDwm.DwmUnregisterThumbnail(thumbnail); thumbnail = IntPtr.Zero; PumpFrames(150);
      hiddenCleared = ColorDistance(SampleOwnedDestination(destination, target), background) <= 12;
      if (hiddenCleared) checks.Add("unregister-clears-thumbnail-without-source-activation");

      // A framed source deliberately gives DWM a different whole-window size.
      // Validate the real adapter returns client pixels and excludes its frame,
      // rather than accidentally passing only because the first source is bare.
      framed.Show(); PumpFrames(150); RequireOwn(framed.Handle);
      var adapter = new OfficialWindowPreviewNative();
      var framedThumbnail = adapter.Register(destination.Handle, framed.Handle);
      try
      {
        Marshal.ThrowExceptionForHR(OfficialPreviewDwm.DwmQueryThumbnailSourceSize(framedThumbnail, out framedWholeSize));
        framedClientSize = adapter.QuerySize(framedThumbnail);
        Require(framedClientSize == framed.ClientSize && (framedWholeSize.Width > framedClientSize.Width || framedWholeSize.Height > framedClientSize.Height),
          "The framed fixture did not distinguish whole-window dimensions from client pixels.");
        var framedBounds = OfficialWindowPreview.FitBounds(new Rectangle(20, 20, 410, 280), framedClientSize);
        adapter.Update(framedThumbnail, framedBounds, new Rectangle(Point.Empty, framedClientSize), 255, visible: true); PumpFrames(160);
        var points = new[]
        {
          new Point(framedBounds.Left + 5, framedBounds.Top + 5),
          new Point(framedBounds.Right - 6, framedBounds.Top + 5),
          new Point(framedBounds.Left + 5, framedBounds.Bottom - 6),
          new Point(framedBounds.Right - 6, framedBounds.Bottom - 6),
          new Point(framedBounds.Left + framedBounds.Width / 2, framedBounds.Top + framedBounds.Height / 2),
        };
        framedClientOnly = points.All(point => ColorDistance(SampleOwnedPoint(destination, point), framed.BackColor) <= 12);
        if (framedClientOnly) checks.Add("framed-source-client-only-size-and-five-color-points");
      }
      finally { adapter.Unregister(framedThumbnail); }
      Require(independent && opacityResponsive && occludedLive && hiddenCleared && framedClientOnly,
        "The isolated DWM probe did not confirm independent opacity, live occlusion, client-only sizing or cleanup.");
    }
    catch (Exception error) { failure = error.ToString(); }
    finally
    {
      if (thumbnail != IntPtr.Zero) OfficialPreviewDwm.DwmUnregisterThumbnail(thumbnail);
      framed.Dispose(); cover.Dispose(); destination.Dispose(); source.Dispose();
      SynchronizationContext.SetSynchronizationContext(previousContext);
    }
    var foregroundUnchanged = NativeWallpaperWindows.GetForegroundWindow() == foreground;
    if (!foregroundUnchanged) failure ??= "The foreground window changed during the isolated diagnostic.";
    var result = new
    {
      noInput = true, noUserCapture = true, noImageFiles = true, ownWindowsOnly = true,
      foregroundUnchanged, sourceAlphaIndependent = independent, thumbnailOpacityResponsive = opacityResponsive,
      occludedLive, hiddenCleared, framedClientOnly, dpi,
      sourceSize = new { sourceSize.Width, sourceSize.Height },
      resizedSize = new { resizedSize.Width, resizedSize.Height },
      minimizedSize = new { minimizedSize.Width, minimizedSize.Height },
      framedWholeSize = new { framedWholeSize.Width, framedWholeSize.Height },
      framedClientSize = new { framedClientSize.Width, framedClientSize.Height }, samples, checks, failure,
    };
    File.WriteAllText(Path.Combine(output, "official-preview-native-probe.json"),
      JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    return failure is null ? 0 : 1;
  }

  private static Color SampleOwnedDestination(ProbeWindow destination, Rectangle localBounds)
  {
    var local = new Point(localBounds.Left + localBounds.Width / 2, localBounds.Top + localBounds.Height / 2);
    return SampleOwnedPoint(destination, local);
  }
  private static Color SampleOwnedPoint(ProbeWindow destination, Point local)
  {
    RequireOwn(destination.Handle);
    Require(destination.ClientRectangle.Contains(local), "A diagnostic sample escaped its own client area.");
    var screen = destination.PointToScreen(local);
    // DWM thumbnails are composed after GDI painting. Sample the visible
    // desktop at a point proven to belong to our opaque diagnostic destination;
    // never sample a source/user window or accept pixels obscured by another app.
    Require(WindowFromPoint(screen) == destination.Handle, "Another window obscures the private diagnostic sample; no pixel was read.");
    var desktop = GetDC(IntPtr.Zero);
    if (desktop == IntPtr.Zero) throw new InvalidOperationException("Could not sample the diagnostic destination.");
    uint pixel;
    try { pixel = GetPixel(desktop, screen.X, screen.Y); }
    finally { ReleaseDC(IntPtr.Zero, desktop); }
    Require(WindowFromPoint(screen) == destination.Handle && pixel != 0xFFFFFFFF,
      "The private diagnostic sample became obscured; its value was discarded.");
    return Color.FromArgb((int)(pixel & 255), (int)((pixel >> 8) & 255), (int)((pixel >> 16) & 255));
  }
  private static void RequireOwn(IntPtr window)
  {
    Require(window != IntPtr.Zero && NativeWallpaperWindows.IsWindow(window) &&
      NativeWallpaperWindows.GetWindowThreadProcessId(window, out var process) != 0 && process == Environment.ProcessId,
      "A diagnostic window is not owned by this process.");
  }
  private static void PumpFrames(int milliseconds)
  {
    var elapsed = Stopwatch.StartNew();
    while (elapsed.ElapsedMilliseconds < milliseconds) { Forms.Application.DoEvents(); Thread.Sleep(10); }
    Marshal.ThrowExceptionForHR(DwmFlush());
  }
  private static int Distance(ProbeSample first, Color second) =>
    Math.Abs(first.Red - second.R) + Math.Abs(first.Green - second.G) + Math.Abs(first.Blue - second.B);
  private static int ColorDistance(Color first, Color second) =>
    Math.Abs(first.R - second.R) + Math.Abs(first.G - second.G) + Math.Abs(first.B - second.B);
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A7 preview: " + message); }
  private sealed record ProbeSample(byte SourceAlpha, byte ThumbnailAlpha, byte Red, byte Green, byte Blue);

  private sealed class ProbeWindow : Forms.Form
  {
    public ProbeWindow()
    {
      FormBorderStyle = Forms.FormBorderStyle.None; ShowInTaskbar = false;
      StartPosition = Forms.FormStartPosition.Manual; TopMost = true;
      AutoScaleMode = Forms.AutoScaleMode.None;
    }
    protected override bool ShowWithoutActivation => true;
    protected override Forms.CreateParams CreateParams
    {
      get { var value = base.CreateParams; value.ExStyle |= 0x08000000 | 0x80; return value; }
    }
  }

  private sealed class FakeNative : IOfficialWindowPreviewNative
  {
    public NativeWallpaperTarget Target { get; set; } = new(99, 123, Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps",
      "OpenAI.Codex_fixture_x64__test", "app", "ChatGPT.exe"), 202);
    public Size DestinationSize { get; set; } = new(1800, 1200);
    public Size SourceSize { get; set; } = new(1600, 900);
    public bool DestinationAvailable { get; set; } = true;
    public bool SourceAvailable { get; set; } = true;
    public bool ThrowOnUpdate { get; set; }
    public bool ChangeIdentityDuringQuery { get; set; }
    public byte SourceOpacity { get; set; } = 255;
    public int Registers { get; private set; }
    public int Unregisters { get; private set; }
    public int Updates { get; private set; }
    public bool HasThumbnail { get; private set; }
    public byte LastOpacity { get; private set; }
    public Rectangle LastBounds { get; private set; }
    public Rectangle LastCrop { get; private set; }
    public bool TryGetDestinationSize(IntPtr destination, out Size size)
    { size = DestinationSize; return DestinationAvailable && destination != IntPtr.Zero; }
    public NativeWallpaperTarget FindSource(IReadOnlyCollection<string> officialPaths)
    {
      Require(officialPaths.Contains(Target.Executable), "Discovery did not receive the verified executable list.");
      return Target;
    }
    public OfficialPreviewSourceState InspectSource(NativeWallpaperTarget source) =>
      new(SourceAvailable && source.Same(Target) && source.Executable == Target.Executable, SourceOpacity, "Fixture unavailable.");
    public IntPtr Register(IntPtr destination, IntPtr source)
    {
      Require(!HasThumbnail && source == Target.Handle, "Registered a duplicate or unverified relationship.");
      Registers++; HasThumbnail = true; return new IntPtr(900 + Registers);
    }
    public Size QuerySize(IntPtr thumbnail)
    {
      Require(HasThumbnail, "Queried an unregistered thumbnail.");
      if (ChangeIdentityDuringQuery) Target = Target with { StartedUtcTicks = Target.StartedUtcTicks + 1 };
      return SourceSize;
    }
    public void Update(IntPtr thumbnail, Rectangle destination, Rectangle sourceCrop, byte opacity, bool visible)
    {
      Require(HasThumbnail && visible, "Updated an unregistered/hidden thumbnail.");
      if (ThrowOnUpdate) throw new COMException("Fixture DWM failure.", unchecked((int)0x80004005));
      Updates++; LastBounds = destination; LastOpacity = opacity; LastCrop = sourceCrop;
    }
    public void Unregister(IntPtr thumbnail)
    { Require(HasThumbnail, "Unregistered the same thumbnail twice."); Unregisters++; HasThumbnail = false; }
  }

  [DllImport("dwmapi.dll")] private static extern int DwmFlush();
  [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
  [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
  [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
  [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
  [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
}
