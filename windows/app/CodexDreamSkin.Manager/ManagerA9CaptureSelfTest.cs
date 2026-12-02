using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace CodexDreamSkin.Manager;

internal static class ManagerA9CaptureSelfTest
{
  // Normal self-test: pure metadata, private PNG IO, cancellation and limits.
  // Actual native capture is a separate, explicitly requested own-window probe.
  public static void Run()
  {
    var root = Path.Combine(Path.GetTempPath(), "codex-a9-capture-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      foreach (var size in new[] { (0, 1), (1, -1), (16385, 1), (8000, 8000) })
        Expect<ArgumentOutOfRangeException>(() => WallpaperWindowCapture.ValidateDimensions(size.Item1, size.Item2));
      WallpaperWindowCapture.ValidateDimensions(7680, 4320);
      var transparent = new WallpaperCaptureFrame(5, 3, new byte[60]);
      Require(transparent.IsFullyTransparent && !transparent.IsOpaqueBlack, "Transparent pixels were confused with an opaque black image.");
      var pixels = new byte[60]; for (var index = 3; index < pixels.Length; index += 4) pixels[index] = 255;
      var black = new WallpaperCaptureFrame(5, 3, pixels);
      Require(black.IsOpaqueBlack && !black.IsFullyTransparent && black.Stride == 20, "A legitimate opaque black image was marked empty.");
      var path = Path.Combine(root, "black.tmp.png"); black.SavePng(path);
      var bitmap = ReadPng(path);
      Require(bitmap.PixelWidth == 5 && bitmap.PixelHeight == 3, "PNG output silently resized the image.");
      var original = File.ReadAllBytes(path);
      Expect<IOException>(() => black.SavePng(path));
      Require(File.ReadAllBytes(path).SequenceEqual(original) && Directory.GetFiles(root).Length == 1,
        "PNG save overwrote an existing file or left a partial staging file.");
      using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
      Expect<OperationCanceledException>(() => WallpaperWindowCapture.CaptureAsync(new(IntPtr.Zero, 0, 0), 5, 3, cancelled.Token).GetAwaiter().GetResult());
      File.WriteAllText(Path.Combine(Path.GetTempPath(), "codex-a9-capture-self-test.log"),
        "PASS original pixel bounds, opaque-black vs transparent metadata, exact PNG dimensions, no-overwrite atomic save and pre-cancelled capture\n");
    }
    finally
    {
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(root).StartsWith("codex-a9-capture-fixture-", StringComparison.Ordinal) &&
        (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0, "Unexpected capture fixture cleanup path.");
      Directory.Delete(root, recursive: true);
    }
  }

  public static int RunNative(string outputDirectory)
  {
    if (!Path.IsPathFullyQualified(outputDirectory)) throw new ArgumentException("A private absolute output directory is required.");
    var output = Path.GetFullPath(outputDirectory);
    Directory.CreateDirectory(output);
    Require((File.GetAttributes(output) & FileAttributes.ReparsePoint) == 0, "The private output directory is a reparse point.");
    Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
    var foreground = GetForegroundWindow();
    var report = new List<string>();
    var result = 1;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    using var window = new GpuFixtureWindow();
    async void Test(object? sender, EventArgs args)
    {
      window.Shown -= Test;
      try
      {
        window.Present(black: false);
        await Task.Delay(200, deadline.Token);
        using var process = Process.GetCurrentProcess();
        var target = new WallpaperCaptureTarget(window.Handle, process.Id, process.StartTime.ToUniversalTime().Ticks);
        PrepareFixture(target, window, process);
        window.Present(black: false);
        await Task.Delay(150, deadline.Token);
        var capture = await WallpaperWindowCapture.CaptureAsync(target, GpuFixtureWindow.PixelWidth, GpuFixtureWindow.PixelHeight, deadline.Token);
        AssertPattern(capture);
        capture.SavePng(Path.Combine(output, "gpu-window.png"));
        report.Add($"PASS D3D11 flip-swapchain BGRA capture at exact {capture.Width}x{capture.Height}, stride {capture.Stride}, all four colors and complete borders after identity-checked hidden-window preparation and non-activating show");

        using (var cover = new NonActivatingWindow
        {
          Bounds = window.Bounds,
          BackColor = Drawing.Color.Magenta,
          Text = "codex dream skin private capture occluder",
        })
        {
          cover.Show();
          Require(SetWindowPos(cover.Handle, IntPtr.Zero, window.Left, window.Top, window.Width, window.Height, 0x0010 | 0x0040),
            "The own-window occluder could not be shown without activation.");
          await Task.Delay(150, deadline.Token);
          var occluded = await WallpaperWindowCapture.CaptureAsync(target, GpuFixtureWindow.PixelWidth, GpuFixtureWindow.PixelHeight, deadline.Token);
          AssertPattern(occluded);
          occluded.SavePng(Path.Combine(output, "gpu-window-occluded.png"));
          Require(GetForegroundWindow() == foreground, "The non-activating capture probe changed the foreground window.");
          report.Add("PASS fully occluded target retains its own GPU content, not the occluder or desktop, without changing foreground focus");
          cover.Close();
        }

        window.Present(black: true); await Task.Delay(150, deadline.Token);
        var black = await WallpaperWindowCapture.CaptureAsync(target, GpuFixtureWindow.PixelWidth, GpuFixtureWindow.PixelHeight, deadline.Token);
        Require(black.IsOpaqueBlack && !black.IsFullyTransparent, "An opaque black GPU frame was rejected or confused with empty capture.");
        black.SavePng(Path.Combine(output, "gpu-window-black.png"));
        report.Add("PASS valid opaque black GPU artwork remains a valid original-resolution image");

        await ExpectAsync<InvalidOperationException>(() => WallpaperWindowCapture.CaptureAsync(target,
          GpuFixtureWindow.PixelWidth - 1, GpuFixtureWindow.PixelHeight, deadline.Token));
        await ExpectAsync<InvalidOperationException>(() => WallpaperWindowCapture.CaptureAsync(target with { StartedUtcTicks = target.StartedUtcTicks + 1 },
          GpuFixtureWindow.PixelWidth, GpuFixtureWindow.PixelHeight, deadline.Token));
        window.Hide();
        await ExpectAsync<InvalidOperationException>(() => WallpaperWindowCapture.CaptureAsync(target,
          GpuFixtureWindow.PixelWidth, GpuFixtureWindow.PixelHeight, deadline.Token));
        Require(GetForegroundWindow() == foreground, "Fixture validation or cleanup changed foreground focus.");
        report.Add("PASS dimensions, process-start identity and hidden-window checks fail closed without activation or alternate capture targets");
        result = 0;
      }
      catch (Exception error) { report.Add("FAIL " + error); }
      finally { window.Close(); }
    }
    window.Shown += Test;
    Forms.Application.Run(window);
    File.WriteAllLines(Path.Combine(output, "capture-native-self-test.log"), report);
    return result;
  }

  private static void PrepareFixture(WallpaperCaptureTarget target, GpuFixtureWindow window, Process process)
  {
    // Invoke the production preparation path with this private process only.
    // No engine installation is discovered, launched or controlled by this test.
    const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    var processType = typeof(WallpaperSceneRenderer).GetNestedType("EngineProcess", System.Reflection.BindingFlags.NonPublic)
      ?? throw new InvalidOperationException("Renderer process identity type is unavailable.");
    var identity = Activator.CreateInstance(processType, process.Id, process.StartTime.ToUniversalTime().Ticks)
      ?? throw new InvalidOperationException("Fixture process identity could not be created.");
    var prepare = typeof(WallpaperSceneRenderer).GetMethod("PrepareOwnedWindow", flags)
      ?? throw new InvalidOperationException("Renderer preparation path is unavailable.");
    var executable = process.MainModule!.FileName;
    void Invoke(WallpaperCaptureTarget candidate, string path, string title)
    {
      try { prepare.Invoke(null, [candidate, identity, path, title, GpuFixtureWindow.PixelWidth, GpuFixtureWindow.PixelHeight, window.Location]); }
      catch (System.Reflection.TargetInvocationException error) when (error.InnerException is not null)
      { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); }
    }
    var before = window.Bounds;
    var style = GetWindowLongPtr(window.Handle, -20);
    foreach (var candidate in new[]
    {
      target with { ProcessId = target.ProcessId + 1 }, target with { StartedUtcTicks = target.StartedUtcTicks + 1 },
      target with { WindowHandle = IntPtr.Zero },
    }) Expect<InvalidOperationException>(() => Invoke(candidate, executable, window.Text));
    Expect<InvalidOperationException>(() => Invoke(target, executable + ".invalid", window.Text));
    Expect<InvalidOperationException>(() => Invoke(target, executable, window.Text + " invalid"));
    Require(IsWindowVisible(window.Handle) && window.Bounds == before && GetWindowLongPtr(window.Handle, -20) == style,
      "Rejected preparation changed the fixture's visibility, geometry or styles.");
    window.Hide();
    Require(!IsWindowVisible(window.Handle), "Fixture did not enter the hidden preparation state.");
    Invoke(target, executable, window.Text);
    var appliedStyle = GetWindowLongPtr(window.Handle, -20).ToInt64();
    Require(IsWindowVisible(window.Handle) && (appliedStyle & 0x08040000) == 0x08040000 && (appliedStyle & 0x80) == 0 &&
      window.Bounds == before && GetForegroundWindow() != window.Handle,
      "Prepared fixture was not shown with exact geometry and non-activating WGC-compatible styles.");
  }

  private static BitmapSource ReadPng(string path)
  {
    using var stream = File.OpenRead(path);
    var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
    return decoder.Frames[0];
  }
  private static void AssertPattern(WallpaperCaptureFrame frame)
  {
    Require(frame.Width == GpuFixtureWindow.PixelWidth && frame.Height == GpuFixtureWindow.PixelHeight &&
      frame.Stride == frame.Width * 4 && !frame.IsFullyTransparent && !frame.IsOpaqueBlack, "The captured GPU frame has incorrect geometry or is blank.");
    Pixel(frame.Width / 4, frame.Height / 4, 25, 45, 220);
    Pixel(frame.Width * 3 / 4, frame.Height / 4, 40, 200, 35);
    Pixel(frame.Width / 4, frame.Height * 3 / 4, 215, 55, 30);
    Pixel(frame.Width * 3 / 4, frame.Height * 3 / 4, 35, 155, 235);
    Pixel(frame.Width / 2, 3, 255, 255, 255);
    Pixel(frame.Width / 2, frame.Height - 4, 255, 255, 255);
    Pixel(3, frame.Height / 2, 255, 255, 255);
    Pixel(frame.Width - 4, frame.Height / 2, 255, 255, 255);
    void Pixel(int x, int y, int b, int g, int r)
    {
      var offset = y * frame.Stride + x * 4;
      Require(Math.Abs(frame.BgraPixels[offset] - b) <= 3 && Math.Abs(frame.BgraPixels[offset + 1] - g) <= 3 &&
        Math.Abs(frame.BgraPixels[offset + 2] - r) <= 3 && frame.BgraPixels[offset + 3] >= 252,
        $"GPU pixel ({x},{y}) differs: BGRA {frame.BgraPixels[offset]},{frame.BgraPixels[offset + 1]},{frame.BgraPixels[offset + 2]},{frame.BgraPixels[offset + 3]}.");
    }
  }
  private static void Expect<T>(Action action) where T : Exception
  { try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name + "."); }
  private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
  { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name + "."); }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A9 capture fixture: " + message); }

  private class NonActivatingWindow : Forms.Form
  {
    public NonActivatingWindow()
    {
      FormBorderStyle = Forms.FormBorderStyle.None; ShowInTaskbar = false; StartPosition = Forms.FormStartPosition.Manual;
      AutoScaleMode = Forms.AutoScaleMode.None;
    }
    protected override bool ShowWithoutActivation => true;
    protected virtual bool CaptureTarget => false;
    protected override Forms.CreateParams CreateParams
    {
      get
      {
        var value = base.CreateParams; value.ExStyle |= 0x08000000;
        if (CaptureTarget) value.ExStyle = (value.ExStyle & ~0x80) | 0x40000;
        else value.ExStyle |= 0x80;
        return value;
      }
    }
  }
  private sealed class GpuFixtureWindow : NonActivatingWindow
  {
    public const int PixelWidth = 641;
    public const int PixelHeight = 359;
    private IntPtr _device, _context, _swapChain;
    protected override bool CaptureTarget => true;
    public GpuFixtureWindow()
    {
      ShowInTaskbar = true;
      Text = "codex dream skin private GPU capture fixture";
      var area = Forms.Screen.PrimaryScreen?.WorkingArea ?? new Drawing.Rectangle(0, 0, 1024, 768);
      Bounds = new Drawing.Rectangle(area.Left + 48, area.Top + 48, PixelWidth, PixelHeight);
    }
    protected override void OnPaintBackground(Forms.PaintEventArgs args) { }
    protected override void OnPaint(Forms.PaintEventArgs args) { }
    public void Present(bool black)
    {
      if (_swapChain == IntPtr.Zero)
      {
        var description = new SwapChainDescription
        {
          Width = PixelWidth, Height = PixelHeight, Format = 87, SampleCount = 1,
          BufferUsage = 0x20, BufferCount = 2, OutputWindow = Handle, Windowed = 1, SwapEffect = 4,
        };
        Check(D3D11CreateDeviceAndSwapChain(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7,
          ref description, out _swapChain, out _device, out _, out _context));
      }
      var iid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
      Check(Call<GetBuffer>(_swapChain, 9)(_swapChain, 0, ref iid, out var texture));
      try
      {
        var pixels = new byte[PixelWidth * PixelHeight * 4];
        for (var y = 0; y < PixelHeight; y++)
        for (var x = 0; x < PixelWidth; x++)
        {
          var offset = (y * PixelWidth + x) * 4; pixels[offset + 3] = 255;
          if (black) continue;
          var border = x < 8 || y < 8 || x >= PixelWidth - 8 || y >= PixelHeight - 8;
          var color = border ? (255, 255, 255) : y < PixelHeight / 2
            ? x < PixelWidth / 2 ? (25, 45, 220) : (40, 200, 35)
            : x < PixelWidth / 2 ? (215, 55, 30) : (35, 155, 235);
          pixels[offset] = (byte)color.Item1; pixels[offset + 1] = (byte)color.Item2; pixels[offset + 2] = (byte)color.Item3;
        }
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { Call<UpdateResource>(_context, 48)(_context, texture, 0, IntPtr.Zero, pinned.AddrOfPinnedObject(), PixelWidth * 4, 0); }
        finally { pinned.Free(); }
        Check(Call<PresentSwapChain>(_swapChain, 8)(_swapChain, 0, 0));
      }
      finally { Marshal.Release(texture); }
    }
    protected override void Dispose(bool disposing)
    {
      foreach (var pointer in new[] { _swapChain, _context, _device }) if (pointer != IntPtr.Zero) Marshal.Release(pointer);
      _swapChain = _context = _device = IntPtr.Zero;
      base.Dispose(disposing);
    }
  }

  private static T Call<T>(IntPtr pointer, int slot) where T : Delegate =>
    Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer), slot * IntPtr.Size));
  private static void Check(int value) { if (value < 0) Marshal.ThrowExceptionForHR(value); }
  [StructLayout(LayoutKind.Sequential)] private struct SwapChainDescription
  {
    public uint Width, Height, RefreshNumerator, RefreshDenominator;
    public int Format;
    public uint ScanlineOrdering, Scaling, SampleCount, SampleQuality, BufferUsage, BufferCount;
    public IntPtr OutputWindow;
    public int Windowed;
    public uint SwapEffect, Flags;
  }
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetBuffer(IntPtr self, uint index, ref Guid iid, out IntPtr buffer);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UpdateResource(IntPtr self, IntPtr resource, uint index,
    IntPtr destinationBox, IntPtr data, uint rowPitch, uint depthPitch);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PresentSwapChain(IntPtr self, uint interval, uint flags);
  [DllImport("d3d11.dll")] private static extern int D3D11CreateDeviceAndSwapChain(IntPtr adapter, uint driverType, IntPtr software,
    uint flags, IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, ref SwapChainDescription description,
    out IntPtr swapChain, out IntPtr device, out uint featureLevel, out IntPtr context);
  [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
  [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
  [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
    int x, int y, int width, int height, uint flags);
}
