using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodexDreamSkin.Manager;

internal sealed record OfficialWindowPreviewStatus(bool Available, Size SourceSize,
  Rectangle DestinationBounds, string Message)
{
  public byte SourceOpacity { get; init; } = 255;
  public RectangleF ImageBounds { get; init; } = DestinationBounds;
  public static OfficialWindowPreviewStatus Hidden { get; } = new(false, Size.Empty, Rectangle.Empty, "");
}

// A DWM relationship renders directly into our existing top-level window. No
// bitmap, pixels, text, input, source-window mutation or client lifecycle API is
// involved. Call Update only while the expanded preview is actually displayed;
// Hide must be called when navigating away, hiding or minimizing the manager.
internal sealed class OfficialWindowPreview : IDisposable
{
  private readonly IOfficialWindowPreviewNative _native;
  private readonly int _thread = Environment.CurrentManagedThreadId;
  private NativeWallpaperTarget? _source;
  private IntPtr _destination;
  private IntPtr _thumbnail;
  private bool _disposed;
  public OfficialWindowPreviewStatus Status { get; private set; } = OfficialWindowPreviewStatus.Hidden;

  public OfficialWindowPreview() : this(new OfficialWindowPreviewNative()) { }
  internal OfficialWindowPreview(IOfficialWindowPreviewNative native) => _native = native;

  // Bounds and SourceSize are physical pixels, not WPF DIPs. The caller uses
  // TransformToDevice to convert its preview rectangle. ImageBounds positions the
  // full wallpaper; the DWM thumbnail draws only the visible part of that frame.
  public OfficialWindowPreviewStatus Update(IntPtr managerHwnd, Rectangle boundsInClientPixels,
    int revealPercent, IReadOnlyCollection<string> officialPaths, PreviewCanvasViewport? canvas = null)
  {
    CheckThread();
    if (_disposed) return Status;
    try
    {
      if (revealPercent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(revealPercent));
      if (!_native.TryGetDestinationSize(managerHwnd, out var client))
        return Unavailable("预览窗口当前不可见。");
      if (boundsInClientPixels.Width < 2 || boundsInClientPixels.Height < 2)
        return Unavailable("预览区域过小。");
      var viewport = Rectangle.Intersect(new Rectangle(Point.Empty, client), boundsInClientPixels);
      if (viewport.Width < 2 || viewport.Height < 2) return Unavailable("预览区域当前不可见。");
      if (officialPaths.Count is < 1 or > 20) return Unavailable("请先正常打开官方 ChatGPT。");
      var paths = officialPaths.Select(Path.GetFullPath).Where(NativeWallpaperTarget.IsOfficialPath)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
      if (paths.Length == 0) return Unavailable("未找到已验证的官方窗口。");

      if (_source is not null && (!paths.Contains(_source.Executable, StringComparer.OrdinalIgnoreCase) ||
        !_native.InspectSource(_source).Available)) Release();
      if (_destination != managerHwnd) Release();
      _source ??= _native.FindSource(paths);
      var source = _source;
      if (source.Handle == managerHwnd) return Unavailable("无法使用管理器自身作为官方预览。");
      var identity = _native.InspectSource(source);
      if (!identity.Available) return Unavailable(identity.Message);
      if (_thumbnail == IntPtr.Zero)
      {
        _thumbnail = _native.Register(managerHwnd, source.Handle);
        if (_thumbnail == IntPtr.Zero) throw new InvalidOperationException("Windows 未创建窗口预览。");
        _destination = managerHwnd;
      }
      var sourceSize = _native.QuerySize(_thumbnail);
      if (sourceSize.Width is < 1 or > 32768 || sourceSize.Height is < 1 or > 32768)
        return Unavailable("官方窗口尺寸暂不可用。");
      var placement = (canvas ?? new PreviewCanvasViewport()).Layout(viewport, sourceSize);
      // Recheck PID, start time, executable and HWND immediately before using
      // the relationship. An exited/reused handle must never become a preview.
      identity = _native.InspectSource(source);
      if (!identity.Available) return Unavailable(identity.Message);
      _native.Update(_thumbnail, placement.VisibleBounds, placement.SourceCrop, NativeWallpaperHost.AlphaForReveal(revealPercent), visible: true);
      Status = new(true, sourceSize, placement.VisibleBounds, "") { SourceOpacity = identity.Opacity, ImageBounds = placement.ImageBounds };
      return Status;
    }
    catch (Exception error) when (error is InvalidOperationException or ArgumentException or Win32Exception or COMException or
      UnauthorizedAccessException or NotSupportedException)
    {
      return Unavailable(error is ArgumentException ? "预览参数无效。" : error.Message);
    }
  }

  public void Hide()
  {
    CheckThread(); Release(); Status = OfficialWindowPreviewStatus.Hidden;
  }

  private OfficialWindowPreviewStatus Unavailable(string message)
  {
    Release(); Status = new(false, Size.Empty, Rectangle.Empty, message); return Status;
  }

  private void Release()
  {
    var thumbnail = _thumbnail;
    _thumbnail = IntPtr.Zero; _source = null; _destination = IntPtr.Zero;
    if (thumbnail != IntPtr.Zero) _native.Unregister(thumbnail);
  }

  internal static Rectangle FitBounds(Rectangle bounds, Size source) =>
    new PreviewCanvasViewport().Layout(bounds, source).VisibleBounds;

  private void CheckThread()
  {
    if (Environment.CurrentManagedThreadId != _thread)
      throw new InvalidOperationException("窗口预览必须在管理器界面线程上更新。");
  }

  public void Dispose()
  {
    CheckThread();
    if (_disposed) return;
    _disposed = true; Release(); Status = OfficialWindowPreviewStatus.Hidden;
  }
}

internal readonly record struct OfficialPreviewSourceState(bool Available, byte Opacity, string Message);

internal interface IOfficialWindowPreviewNative
{
  bool TryGetDestinationSize(IntPtr destination, out Size size);
  NativeWallpaperTarget FindSource(IReadOnlyCollection<string> officialPaths);
  OfficialPreviewSourceState InspectSource(NativeWallpaperTarget source);
  IntPtr Register(IntPtr destination, IntPtr source);
  Size QuerySize(IntPtr thumbnail);
  void Update(IntPtr thumbnail, Rectangle destination, Rectangle sourceCrop, byte opacity, bool visible);
  void Unregister(IntPtr thumbnail);
}

internal sealed class OfficialWindowPreviewNative : IOfficialWindowPreviewNative
{
  private readonly record struct Source(IntPtr Window, Size Client);
  private readonly Dictionary<IntPtr, Source> _sources = new();
  public bool TryGetDestinationSize(IntPtr destination, out Size size)
  {
    size = Size.Empty;
    if (destination == IntPtr.Zero || !NativeWallpaperWindows.IsWindow(destination) ||
      NativeWallpaperWindows.GetWindowThreadProcessId(destination, out var owner) == 0 || owner != Environment.ProcessId ||
      OfficialPreviewDwm.GetAncestor(destination, 2) != destination || !NativeWallpaperWindows.IsWindowVisible(destination) ||
      NativeWallpaperWindows.IsIconic(destination) ||
      !NativeWallpaperWindows.GetClientRect(destination, out var client) ||
      client.Right is < 1 or > 32768 || client.Bottom is < 1 or > 32768)
      return false;
    size = new Size(client.Right, client.Bottom); return true;
  }

  public NativeWallpaperTarget FindSource(IReadOnlyCollection<string> officialPaths) => NativeWallpaperTarget.Find(officialPaths);

  public OfficialPreviewSourceState InspectSource(NativeWallpaperTarget source)
  {
    if (!source.IsAlive()) return new(false, 255, "官方窗口已关闭或发生变化。");
    if (!source.IsVisible()) return new(false, 255, "请还原并显示官方 ChatGPT 窗口以继续预览。");
    var style = NativeWallpaperWindows.GetWindowLongPtr(source.Handle, -20).ToInt64();
    if ((style & 0x00080000) == 0) return new(true, 255, "");
    if (!NativeWallpaperWindows.GetLayeredWindowAttributes(source.Handle, out _, out var alpha, out var flags) ||
      (flags & 1) != 0)
      return new(false, 255, "当前窗口透明方式无法提供准确预览。");
    return new(true, (flags & 2) != 0 ? alpha : (byte)255, "");
  }

  public IntPtr Register(IntPtr destination, IntPtr source)
  {
    var result = OfficialPreviewDwm.DwmRegisterThumbnail(destination, source, out var thumbnail);
    Marshal.ThrowExceptionForHR(result);
    if (thumbnail != IntPtr.Zero) _sources.Add(thumbnail, new Source(source, Size.Empty));
    return thumbnail;
  }
  public Size QuerySize(IntPtr thumbnail)
  {
    Marshal.ThrowExceptionForHR(OfficialPreviewDwm.DwmQueryThumbnailSourceSize(thumbnail, out var wholeWindow));
    if (wholeWindow.Width is < 1 or > 32768 || wholeWindow.Height is < 1 or > 32768 ||
      !_sources.TryGetValue(thumbnail, out var source) ||
      !NativeWallpaperWindows.GetClientRect(source.Window, out var client))
      throw new InvalidOperationException("无法确认官方窗口的预览尺寸。");
    var size = new Size(client.Right - client.Left, client.Bottom - client.Top);
    _sources[thumbnail] = source with { Client = size };
    return size;
  }
  public void Update(IntPtr thumbnail, Rectangle destination, Rectangle sourceCrop, byte opacity, bool visible)
  {
    if (!_sources.TryGetValue(thumbnail, out var source) ||
      !NativeWallpaperWindows.GetClientRect(source.Window, out var live) ||
      source.Client.Width != live.Right - live.Left || source.Client.Height != live.Bottom - live.Top ||
      sourceCrop.Width < 1 || sourceCrop.Height < 1 || !new Rectangle(Point.Empty, source.Client).Contains(sourceCrop))
      throw new InvalidOperationException("官方窗口尺寸已变化，正在重新匹配预览。");
    // With fSourceClientAreaOnly enabled, rcSource uses physical client pixels.
    // An explicit full client rectangle also clears the previous crop on Fit.
    OfficialPreviewDwm.Update(thumbnail, destination, opacity, visible, sourceCrop);
  }

  public void Unregister(IntPtr thumbnail)
  { _sources.Remove(thumbnail); _ = OfficialPreviewDwm.DwmUnregisterThumbnail(thumbnail); }
}

internal static class OfficialPreviewDwm
{
  [StructLayout(LayoutKind.Sequential)]
  internal struct Rect
  {
    public int Left, Top, Right, Bottom;
    public Rect(Rectangle rectangle)
    { Left = rectangle.Left; Top = rectangle.Top; Right = rectangle.Right; Bottom = rectangle.Bottom; }
  }
  [StructLayout(LayoutKind.Sequential)]
  internal struct ThumbnailProperties
  {
    public uint Flags;
    public Rect Destination;
    public Rect Source;
    public byte Opacity;
    [MarshalAs(UnmanagedType.Bool)] public bool Visible;
    [MarshalAs(UnmanagedType.Bool)] public bool SourceClientAreaOnly;
  }
  internal static void Update(IntPtr thumbnail, Rectangle destination, byte opacity, bool visible,
    Rectangle? source = null)
  {
    var properties = new ThumbnailProperties
    {
      Flags = 0x1u | 0x4u | 0x8u | 0x10u | (source.HasValue ? 0x2u : 0u), Destination = new Rect(destination),
      Source = new Rect(source.GetValueOrDefault()), Opacity = opacity, Visible = visible, SourceClientAreaOnly = true,
    };
    Marshal.ThrowExceptionForHR(DwmUpdateThumbnailProperties(thumbnail, ref properties));
  }
  [DllImport("dwmapi.dll")] internal static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);
  [DllImport("dwmapi.dll")] internal static extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail, out Size size);
  [DllImport("dwmapi.dll")] internal static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref ThumbnailProperties properties);
  [DllImport("dwmapi.dll")] internal static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
  [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
}
