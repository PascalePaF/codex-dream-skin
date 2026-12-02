using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// The launcher supplies the identity of its dedicated render window. This
// module never discovers another target, captures a monitor, or activates UI.
internal sealed record WallpaperCaptureTarget(IntPtr WindowHandle, int ProcessId, long StartedUtcTicks);

internal sealed class WallpaperCaptureFrame
{
  public int Width { get; }
  public int Height { get; }
  public int Stride => checked(Width * 4);
  public byte[] BgraPixels { get; }
  public bool IsFullyTransparent { get; }
  public bool IsOpaqueBlack { get; }

  internal WallpaperCaptureFrame(int width, int height, byte[] pixels)
  {
    WallpaperWindowCapture.ValidateDimensions(width, height);
    if (pixels.Length != checked(width * height * 4)) throw new ArgumentException("捕获像素长度无效。", nameof(pixels));
    Width = width; Height = height; BgraPixels = pixels;
    var transparent = true; var black = true;
    for (var offset = 0; offset < pixels.Length; offset += 4)
    {
      transparent &= pixels[offset + 3] == 0;
      black &= pixels[offset] == 0 && pixels[offset + 1] == 0 && pixels[offset + 2] == 0 && pixels[offset + 3] == 255;
      if (!transparent && !black) break;
    }
    IsFullyTransparent = transparent; IsOpaqueBlack = black;
  }

  public void SavePng(string path)
  {
    if (!System.IO.Path.IsPathFullyQualified(path) || !System.IO.Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException("捕获图片需要完整的 PNG 路径。", nameof(path));
    path = System.IO.Path.GetFullPath(path);
    EnsurePlainPath(path);
    var directory = System.IO.Path.GetDirectoryName(path)!;
    if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("捕获图片的目标目录不存在。");
    if (File.Exists(path)) throw new IOException("捕获图片已存在，未覆盖原文件。");
    var staging = System.IO.Path.Combine(directory, ".capture-" + Guid.NewGuid().ToString("N") + ".tmp");
    try
    {
      var bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, BgraPixels, Stride);
      bitmap.Freeze();
      var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
      using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
      using (var bounded = new BoundedPngStream(file))
      { encoder.Save(bounded); file.Flush(flushToDisk: true); }
      EnsurePlainPath(path); EnsurePlainPath(staging);
      File.Move(staging, path, overwrite: false);
    }
    finally
    {
      if (File.Exists(staging))
      { EnsurePlainPath(staging); File.Delete(staging); }
    }
  }

  private static void EnsurePlainPath(string path)
  {
    for (var current = path; !string.IsNullOrEmpty(current); current = System.IO.Path.GetDirectoryName(current))
    {
      try
      {
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
          throw new IOException("捕获图片路径不能包含目录联接或符号链接。");
      }
      catch (FileNotFoundException) { }
      catch (DirectoryNotFoundException) { }
    }
  }

  private sealed class BoundedPngStream(Stream inner) : Stream
  {
    private const long Limit = 64L * 1024 * 1024;
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set { Check(value); inner.Position = value; } }
    private static void Check(long length)
    { if (length < 0 || length > Limit) throw new IOException("场景 PNG 超过 64 MiB，未缩小或截断图片。"); }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin)
    {
      var next = checked((origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? Position : Length) + offset);
      Check(next); return inner.Seek(offset, origin);
    }
    public override void SetLength(long value) { Check(value); inner.SetLength(value); }
    public override void Write(byte[] buffer, int offset, int count)
    { Check(checked(Position + count)); inner.Write(buffer, offset, count); }
    public override void Write(ReadOnlySpan<byte> buffer)
    { Check(checked(Position + buffer.Length)); inner.Write(buffer); }
  }
}

internal static class WallpaperWindowCapture
{
  internal const int MaximumDimension = 16384;
  internal const long MaximumPixels = 50_000_000;
  private static readonly Guid CaptureItemInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
  private static readonly Guid CaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
  private static readonly Guid FramePoolStatics = new("589b103f-6bbc-5df5-a991-02e28b3b66d5");
  private static readonly Guid CaptureSession2 = new("2c39ae40-7d2e-5044-804e-8b6799d4cf9e");
  private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
  private static readonly Guid Direct3DDevice = new("a37624ab-8d5f-4650-9d3e-9eae3d9bc670");
  private static readonly Guid DxgiAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
  private static readonly Guid Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
  private static readonly Guid Closable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
  private const int FormatBgra = 87;

  public static Task<WallpaperCaptureFrame> CaptureAsync(WallpaperCaptureTarget target, int width, int height,
    CancellationToken cancellationToken, TimeSpan? timeout = null)
  {
    ArgumentNullException.ThrowIfNull(target);
    ValidateDimensions(width, height);
    var limit = timeout ?? TimeSpan.FromSeconds(15);
    if (limit <= TimeSpan.Zero || limit > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(timeout));
    return Task.Run(() => CaptureCore(target, width, height, limit, cancellationToken), cancellationToken);
  }

  // One WGC session, one GPU staging texture and one reusable CPU pixel array.
  // The consumer runs synchronously and must finish copying before returning;
  // it must not retain BgraPixels. Returning true ends the sequence normally.
  internal static Task CaptureSequenceAsync(WallpaperCaptureTarget target, int width, int height,
    Func<WallpaperCaptureFrame, bool> consume, TimeSpan timeout, CancellationToken token) => Task.Run(() =>
      CaptureSequence(target, width, height, consume, timeout, token), token);

  internal static void CaptureSequence(WallpaperCaptureTarget target, int width, int height,
    Func<WallpaperCaptureFrame, bool> consume, TimeSpan timeout, CancellationToken token)
  {
    ArgumentNullException.ThrowIfNull(target); ArgumentNullException.ThrowIfNull(consume);
    ValidateDimensions(width, height);
    if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(90)) throw new ArgumentOutOfRangeException(nameof(timeout));
    _ = CaptureCore(target, width, height, timeout, token, consume);
  }

  internal static void ValidateDimensions(int width, int height)
  {
    if (width <= 0 || height <= 0 || width > MaximumDimension || height > MaximumDimension || (long)width * height > MaximumPixels)
      throw new ArgumentOutOfRangeException(nameof(width), "场景原始尺寸超过捕获上限（单边 16384、总像素 5000 万），未缩小图片。");
  }

  private static WallpaperCaptureFrame CaptureCore(WallpaperCaptureTarget target, int width, int height, TimeSpan timeout,
    CancellationToken token, Func<WallpaperCaptureFrame, bool>? consume = null)
  {
    token.ThrowIfCancellationRequested();
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
      throw new PlatformNotSupportedException("窗口场景捕获需要 Windows 10 1903 或更新版本。");
    var previousDpi = Native.SetThreadDpiAwarenessContext(new IntPtr(-4));
    var initialized = false;
    try
    {
      Check(Native.RoInitialize(1), "初始化窗口捕获"); initialized = true;
      var timer = Stopwatch.StartNew();
      Verify(target, width, height, token);
      using var itemFactory = Factory("Windows.Graphics.Capture.GraphicsCaptureItem", CaptureItemInterop);
      var itemIid = CaptureItem;
      Check(Call<CreateForWindow>(itemFactory, 3)(itemFactory.Handle, target.WindowHandle, ref itemIid, out var itemPointer), "选择临时渲染窗口");
      using var item = new ComPointer(itemPointer);
      Check(Call<GetSize>(item, 7)(item.Handle, out var size), "读取捕获窗口尺寸");
      ValidateDimensions(size.Width, size.Height);
      var crop = ClientCrop(target.WindowHandle, size, width, height);

      var result = Native.D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7,
        out var devicePointer, out _, out var contextPointer);
      if (result < 0)
      {
        Release(ref devicePointer); Release(ref contextPointer);
        result = Native.D3D11CreateDevice(IntPtr.Zero, 5, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7,
          out devicePointer, out _, out contextPointer);
      }
      Check(result, "创建场景捕获设备");
      using var device = new ComPointer(devicePointer);
      using var context = new ComPointer(contextPointer);
      using var dxgi = device.Query(DxgiDevice);
      Check(Native.CreateDirect3D11DeviceFromDXGIDevice(dxgi.Handle, out var inspectablePointer), "连接场景捕获设备");
      using var inspectable = new ComPointer(inspectablePointer);
      using var direct3d = inspectable.Query(Direct3DDevice);
      using var poolFactory = Factory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", FramePoolStatics);
      Check(Call<CreateFramePool>(poolFactory, 6)(poolFactory.Handle, direct3d.Handle, FormatBgra, 1, size, out var poolPointer), "创建场景帧缓冲");
      using var pool = new ComPointer(poolPointer, close: true);
      Check(Call<CreateSession>(pool, 10)(pool.Handle, item.Handle, out var sessionPointer), "创建窗口捕获会话");
      using var session = new ComPointer(sessionPointer, close: true);
      using (var cursor = session.TryQuery(CaptureSession2))
        if (cursor is not null) Check(Call<PutBoolean>(cursor, 7)(cursor.Handle, 0), "关闭捕获光标");
      Check(Call<SimpleCall>(session, 6)(session.Handle), "开始捕获临时渲染窗口");

      var emptyFrames = 0;
      using var pixels = new PixelBuffer();
      while (true)
      {
        CheckDeadline(timer, timeout, token, emptyFrames);
        Verify(target, width, height, token);
        Check(Call<GetObject>(pool, 7)(pool.Handle, out var framePointer), "读取场景帧");
        if (framePointer != IntPtr.Zero)
        {
          WallpaperCaptureFrame captured;
          using (var frame = new ComPointer(framePointer, close: true))
          {
            Check(Call<GetSize>(frame, 8)(frame.Handle, out var contentSize), "读取场景帧尺寸");
            if (contentSize.Width != size.Width || contentSize.Height != size.Height)
              throw new InvalidOperationException("临时渲染窗口在捕获期间改变了尺寸，未保存缩放或裁缺的图片。");
            captured = ReadPixels(frame, device, context, size, crop, width, height, timer, timeout, token, pixels);
          }
          // Release the sole WGC frame before pacing/encoding. Holding it
          // across the consumer would block capture of the following frame.
          Verify(target, width, height, token);
          if (!captured.IsFullyTransparent)
          {
            if (consume is null || consume(captured)) return captured;
          }
          else emptyFrames++;
        }
        if (token.WaitHandle.WaitOne(consume is null ? 20 : 1)) token.ThrowIfCancellationRequested();
      }
    }
    finally
    {
      if (initialized) Native.RoUninitialize();
      if (previousDpi != IntPtr.Zero) Native.SetThreadDpiAwarenessContext(previousDpi);
    }
  }

  private static WallpaperCaptureFrame ReadPixels(ComPointer frame, ComPointer device, ComPointer context,
    SizeInt size, PointInt crop, int width, int height, Stopwatch timer, TimeSpan timeout, CancellationToken token,
    PixelBuffer buffer)
  {
    Check(Call<GetObject>(frame, 6)(frame.Handle, out var surfacePointer), "读取场景 GPU 纹理");
    using var surface = new ComPointer(surfacePointer);
    using var access = surface.Query(DxgiAccess);
    var textureIid = Texture2D;
    Check(Call<GetInterface>(access, 3)(access.Handle, ref textureIid, out var texturePointer), "访问场景 GPU 纹理");
    using var texture = new ComPointer(texturePointer);
    Call<GetTextureDescription>(texture, 10)(texture.Handle, out var description);
    if (description.Format != FormatBgra || description.Width < size.Width || description.Height < size.Height ||
        description.MipLevels != 1 || description.ArraySize != 1 || description.SampleCount != 1)
      throw new InvalidOperationException("场景捕获返回了不支持的 GPU 像素格式或尺寸。");
    ValidateDimensions(checked((int)description.Width), checked((int)description.Height));
    description.Usage = 3; description.BindFlags = 0; description.CpuAccessFlags = 0x20000; description.MiscFlags = 0;
    if (buffer.Staging is null)
    {
      Check(Call<CreateTexture>(device, 5)(device.Handle, ref description, IntPtr.Zero, out var stagingPointer), "准备场景像素读取");
      buffer.Staging = new ComPointer(stagingPointer);
    }
    var staging = buffer.Staging;
    Call<CopyResource>(context, 47)(context.Handle, staging.Handle, texture.Handle);
    Call<VoidCall>(context, 111)(context.Handle);
    MappedResource mapped;
    while (true)
    {
      CheckDeadline(timer, timeout, token, 0);
      var result = Call<MapResource>(context, 14)(context.Handle, staging.Handle, 0, 1, 0x100000, out mapped);
      if (result != unchecked((int)0x887A000A)) { Check(result, "读取场景像素"); break; }
      if (token.WaitHandle.WaitOne(5)) token.ThrowIfCancellationRequested();
    }
    try
    {
      var stride = checked(width * 4);
      if (mapped.Data == IntPtr.Zero || mapped.RowPitch < description.Width * 4 || mapped.RowPitch > int.MaxValue)
        throw new InvalidOperationException("场景捕获返回了无效像素行。");
      var pixels = buffer.Pixels ??= new byte[checked(stride * height)];
      for (var row = 0; row < height; row++)
      {
        if ((row & 63) == 0) CheckDeadline(timer, timeout, token, 0);
        var offset = checked((long)(crop.Y + row) * mapped.RowPitch + crop.X * 4L);
        Marshal.Copy(new IntPtr(checked(mapped.Data.ToInt64() + offset)), pixels, checked(row * stride), stride);
      }
      return new WallpaperCaptureFrame(width, height, pixels);
    }
    finally { Call<UnmapResource>(context, 15)(context.Handle, staging.Handle, 0); }
  }

  private sealed class PixelBuffer : IDisposable
  {
    public ComPointer? Staging;
    public byte[]? Pixels;
    public void Dispose() { Staging?.Dispose(); Staging = null; Pixels = null; }
  }

  private static void Verify(WallpaperCaptureTarget target, int width, int height, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    if (target.WindowHandle == IntPtr.Zero || target.ProcessId <= 0 || target.StartedUtcTicks <= 0 ||
        !Native.IsWindow(target.WindowHandle) || Native.GetWindowThreadProcessId(target.WindowHandle, out var pid) == 0 ||
        pid != target.ProcessId) throw new InvalidOperationException("临时壁纸渲染窗口已关闭或身份不符。");
    try
    {
      using var process = Process.GetProcessById(target.ProcessId);
      if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != target.StartedUtcTicks)
        throw new InvalidOperationException("临时壁纸渲染进程已改变。");
    }
    catch (ArgumentException error) { throw new InvalidOperationException("临时壁纸渲染进程已退出。", error); }
    if (!Native.GetClientRect(target.WindowHandle, out var client) || client.Right - client.Left != width || client.Bottom - client.Top != height)
      throw new InvalidOperationException("临时壁纸窗口与请求的原始分辨率不一致，未缩小或放大图片。");
    if (Native.IsIconic(target.WindowHandle) || !Native.IsWindowVisible(target.WindowHandle))
      throw new InvalidOperationException("临时壁纸窗口尚未开始可见渲染，无法取得完整场景。");
  }

  private static PointInt ClientCrop(IntPtr hwnd, SizeInt size, int width, int height)
  {
    if (size.Width == width && size.Height == height) return default;
    var origin = new PointInt();
    if (!Native.ClientToScreen(hwnd, ref origin)) throw new InvalidOperationException("无法读取临时窗口内容边界。");
    var frame = new RectInt();
    if (Native.DwmGetWindowAttribute(hwnd, 9, out frame, Marshal.SizeOf<RectInt>()) < 0 ||
        frame.Right - frame.Left != size.Width || frame.Bottom - frame.Top != size.Height)
    {
      if (!Native.GetWindowRect(hwnd, out frame) || frame.Right - frame.Left != size.Width || frame.Bottom - frame.Top != size.Height)
        throw new InvalidOperationException("临时窗口捕获边界无法精确对应原始分辨率。");
    }
    var crop = new PointInt { X = origin.X - frame.Left, Y = origin.Y - frame.Top };
    if (crop.X < 0 || crop.Y < 0 || crop.X + width > size.Width || crop.Y + height > size.Height)
      throw new InvalidOperationException("临时窗口内容超出了捕获边界，未保存裁缺图片。");
    return crop;
  }

  private static void CheckDeadline(Stopwatch timer, TimeSpan timeout, CancellationToken token, int emptyFrames)
  {
    token.ThrowIfCancellationRequested();
    if (timer.Elapsed >= timeout) throw new TimeoutException(emptyFrames == 0
      ? "临时场景渲染未及时提供完整帧。" : "临时场景渲染只返回了透明空帧，未保存空白图片。");
  }
  private static void Check(int result, string operation)
  { if (result < 0) throw new COMException($"{operation}失败（0x{result:X8}）。", result); }
  private static ComPointer Factory(string name, Guid iid)
  {
    Check(Native.WindowsCreateString(name, name.Length, out var text), "初始化捕获接口名称");
    try { Check(Native.RoGetActivationFactory(text, ref iid, out var factory), "加载 Windows 窗口捕获接口"); return new(factory); }
    finally { Native.WindowsDeleteString(text); }
  }
  private static T Call<T>(ComPointer pointer, int slot) where T : Delegate =>
    Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer.Handle), slot * IntPtr.Size));
  private static void Release(ref IntPtr pointer)
  { if (pointer == IntPtr.Zero) return; Marshal.Release(pointer); pointer = IntPtr.Zero; }

  private sealed class ComPointer(IntPtr pointer, bool close = false) : IDisposable
  {
    public IntPtr Handle { get; private set; } = pointer != IntPtr.Zero ? pointer : throw new InvalidOperationException("捕获接口为空。");
    public ComPointer Query(Guid iid)
    { Check(Marshal.QueryInterface(Handle, ref iid, out var value), "读取捕获接口"); return new(value); }
    public ComPointer? TryQuery(Guid iid) => Marshal.QueryInterface(Handle, ref iid, out var value) >= 0 ? new(value) : null;
    public void Dispose()
    {
      if (Handle == IntPtr.Zero) return;
      if (close)
      {
        using var closable = TryQuery(Closable);
        if (closable is not null) Call<SimpleCall>(closable, 6)(closable.Handle);
      }
      Marshal.Release(Handle); Handle = IntPtr.Zero;
    }
  }

  // ABI slots and layouts are from the Microsoft Windows SDK headers:
  // windows.graphics.capture[.interop].h, direct3d11.interop.h and d3d11.h.
  [StructLayout(LayoutKind.Sequential)] private struct SizeInt { public int Width, Height; }
  [StructLayout(LayoutKind.Sequential)] private struct PointInt { public int X, Y; }
  [StructLayout(LayoutKind.Sequential)] private struct RectInt { public int Left, Top, Right, Bottom; }
  [StructLayout(LayoutKind.Sequential)] private struct TextureDescription
  {
    public uint Width, Height, MipLevels, ArraySize;
    public int Format;
    public uint SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
  }
  [StructLayout(LayoutKind.Sequential)] private struct MappedResource { public IntPtr Data; public uint RowPitch, DepthPitch; }
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateForWindow(IntPtr self, IntPtr hwnd, ref Guid iid, out IntPtr value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateFramePool(IntPtr self, IntPtr device, int format, int buffers, SizeInt size, out IntPtr value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateSession(IntPtr self, IntPtr item, out IntPtr value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetObject(IntPtr self, out IntPtr value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetSize(IntPtr self, out SizeInt value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetInterface(IntPtr self, ref Guid iid, out IntPtr value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PutBoolean(IntPtr self, byte value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SimpleCall(IntPtr self);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void VoidCall(IntPtr self);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetTextureDescription(IntPtr self, out TextureDescription description);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTexture(IntPtr self, ref TextureDescription description, IntPtr initialData, out IntPtr value);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResource(IntPtr self, IntPtr destination, IntPtr source);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapResource(IntPtr self, IntPtr resource, uint subresource, uint kind, uint flags, out MappedResource mapped);
  [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapResource(IntPtr self, IntPtr resource, uint subresource);
  private static class Native
  {
    [DllImport("combase.dll")] internal static extern int RoInitialize(uint kind);
    [DllImport("combase.dll")] internal static extern void RoUninitialize();
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] internal static extern int WindowsCreateString(string value, int length, out IntPtr text);
    [DllImport("combase.dll")] internal static extern int WindowsDeleteString(IntPtr text);
    [DllImport("combase.dll")] internal static extern int RoGetActivationFactory(IntPtr text, ref Guid iid, out IntPtr factory);
    [DllImport("d3d11.dll")] internal static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr device, out IntPtr value);
    [DllImport("d3d11.dll")] internal static extern int D3D11CreateDevice(IntPtr adapter, uint driverType, IntPtr software, uint flags,
      IntPtr levels, uint levelCount, uint sdkVersion, out IntPtr device, out uint level, out IntPtr context);
    [DllImport("user32.dll")] internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetClientRect(IntPtr hwnd, out RectInt rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetWindowRect(IntPtr hwnd, out RectInt rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ClientToScreen(IntPtr hwnd, ref PointInt point);
    [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RectInt rect, int size);
  }
}
