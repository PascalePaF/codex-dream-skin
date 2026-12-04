using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal sealed partial class WallpaperSceneRenderer
{
  // Web layouts have a viewport, not a Scene canvas. This is the actual render
  // size and is part of the cache key; the Workshop cover has its own aspect.
  private const int WebWidth = 3840;
  private const int WebHeight = 2160;

  internal async Task<WallpaperRenderedVideo> RenderWebVideoAsync(string descriptor, int seconds, CancellationToken token,
    IProgress<string>? progress = null, string? expectedSourceFingerprint = null)
  {
    ValidateFingerprint(expectedSourceFingerprint); WallpaperVideoEncoder.ValidateSeconds(seconds);
    descriptor = ValidateWorkshopPath(descriptor, "project.json");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
    timeout.CancelAfter(TimeSpan.FromMinutes(3));
    var cancellation = timeout.Token;
    try
    {
      using var serial = await AcquireSerialAsync(cancellation).ConfigureAwait(false);
      using var source = await Task.Run(() => WebInput.Open(descriptor, cancellation), cancellation).ConfigureAwait(false);
      if (ReadVideoManifest(descriptor, seconds) is { } cached && cached.PackageSha256 == source.ContentHash &&
          cached.ProjectSha256 == source.DescriptorHash && cached.SourceWidth == WebWidth && cached.SourceHeight == WebHeight &&
          (expectedSourceFingerprint is null || cached.SourceFingerprint == expectedSourceFingerprint))
      {
        var result = new WallpaperRenderedVideo(Path.Combine(_cacheRoot, cached.VideoSha256 + ".mp4"),
          WebWidth, WebHeight, seconds, cached.Fps, cached.VideoSha256);
        try { WallpaperVideoEncoder.Validate(result, cancellation); return result; }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException) { }
      }
      var output = new VideoCacheManifest(1, descriptor, source.ContentHash, source.DescriptorHash, WebWidth, WebHeight,
        WebWidth, WebHeight, seconds, WallpaperVideoEncoder.FramesPerSecond, WallpaperVideoEncoder.Bitrate,
        WallpaperVideoEncoder.FormatVersion, "") { SourceFingerprint = expectedSourceFingerprint };
      var project = Path.GetDirectoryName(descriptor)!;
      return await RecordWindowMovieAsync(descriptor, Path.GetDirectoryName(project)!, output,
        new(WebWidth, WebHeight, WebWidth, WebHeight), progress, cancellation, () =>
        {
          if (!source.ContentHash.Equals(WebContentHash(project, cancellation), StringComparison.Ordinal))
            throw new IOException("录制期间网页项目已更改，等待下载稳定后重试。");
        }).ConfigureAwait(false);
    }
    catch (OperationCanceledException error) when (!token.IsCancellationRequested)
    { throw new TimeoutException("网页壁纸录制超时，临时窗口已结束清理。", error); }
  }

  internal static string WebContentHash(string directory, CancellationToken token)
  {
    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var buffer = new byte[128 * 1024];
    foreach (var file in WallpaperAutoRenderMonitor.TreeFiles(directory, 50000, token)
      .OrderBy(file => file.FullName, StringComparer.OrdinalIgnoreCase))
    {
      token.ThrowIfCancellationRequested();
      SettingsStore.EnsureNoReparsePoints(file.FullName);
      using var contents = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
      var name = Encoding.UTF8.GetBytes(Path.GetRelativePath(directory, file.FullName).ToUpperInvariant());
      digest.AppendData(BitConverter.GetBytes(name.Length)); digest.AppendData(name);
      digest.AppendData(BitConverter.GetBytes(contents.Length));
      int count;
      while ((count = contents.Read(buffer, 0, buffer.Length)) > 0)
      { token.ThrowIfCancellationRequested(); digest.AppendData(buffer, 0, count); }
    }
    return Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
  }

  private sealed class WebInput(FileStream descriptor, FileStream entry, string descriptorHash, string contentHash) : IDisposable
  {
    internal string DescriptorHash { get; } = descriptorHash;
    internal string ContentHash { get; } = contentHash;
    public void Dispose() { entry.Dispose(); descriptor.Dispose(); }

    internal static WebInput Open(string path, CancellationToken token)
    {
      SettingsStore.EnsureNoReparsePoints(path);
      var manifest = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      FileStream? entry = null;
      try
      {
        if (manifest.Length is < 2 or > ProjectLimit) throw new InvalidDataException("网页壁纸描述大小无效。");
        using var json = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 48 });
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("网页壁纸描述格式无效。");
        var keys = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in json.RootElement.EnumerateObject())
          if (!keys.TryAdd(property.Name, property.Value)) throw new InvalidDataException("网页壁纸描述有重复字段。");
        if (!keys.TryGetValue("type", out var type) || type.ValueKind != JsonValueKind.String ||
            !string.Equals(type.GetString(), "web", StringComparison.OrdinalIgnoreCase) ||
            !keys.TryGetValue("file", out var file) || file.ValueKind != JsonValueKind.String ||
            file.GetString() is not { Length: > 0 and <= 512 } relative || Path.IsPathRooted(relative) ||
            Path.GetExtension(relative).ToLowerInvariant() is not (".html" or ".htm") ||
            relative.Split('/', '\\').Any(WorkshopProjectedCover.InvalidPathPart))
          throw new InvalidDataException("仅支持网页项目内的普通 HTML 入口。");
        var directory = Path.GetDirectoryName(path)!; var html = Path.GetFullPath(Path.Combine(directory, relative));
        if (!html.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
          throw new InvalidDataException("网页壁纸入口超出项目目录。");
        SettingsStore.EnsureNoReparsePoints(html);
        entry = new FileStream(html, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (entry.Length == 0) throw new InvalidDataException("网页壁纸入口为空。");
        return new(manifest, entry, Hash(manifest, ProjectLimit, token), WebContentHash(directory, token));
      }
      catch { entry?.Dispose(); manifest.Dispose(); throw; }
    }
  }

  private static partial class Native
  {
    // Wallpaper Engine owns the outer window. Chromium's signed helper owns
    // only its browser child; on high-DPI desktops its viewport can initially
    // be clamped to the visible work area although the outer HWND is 4K.
    internal sealed class WebSurface : IDisposable
    {
      private readonly WallpaperCaptureTarget _target;
      private readonly IntPtr _container, _browser;
      private readonly int _width, _height;
      private readonly Process _renderer;
      private readonly FileStream _image;

      private WebSurface(WallpaperCaptureTarget target, IntPtr container, IntPtr browser, Process renderer, FileStream image, int width, int height)
      { _target = target; _container = container; _browser = browser; _renderer = renderer; _image = image; _width = width; _height = height; }

      internal static async Task<WebSurface> OpenAsync(WallpaperCaptureTarget target, EngineProcess main, string executable,
        int width, int height, string name, CancellationToken token)
      {
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(10))
        {
          token.ThrowIfCancellationRequested(); VerifyOwnedWindow(target, main, executable, name);
          var container = Child(target.WindowHandle, "WPEDesktopCEFWindow", main.ProcessId);
          var browser = container == IntPtr.Zero ? IntPtr.Zero : Child(container, "Chrome_WidgetWin_1", null);
          if (browser == IntPtr.Zero) { await Task.Delay(120, token).ConfigureAwait(false); continue; }
          var renderer = Process.GetProcessById(ProcessId(browser));
          FileStream? image = null;
          try
          {
            var actual = renderer.MainModule?.FileName;
            using var mainProcess = Process.GetProcessById(main.ProcessId);
            var binaryDirectory = Path.Combine(Path.GetDirectoryName(executable)!, "bin");
            if (actual is null || renderer.SessionId != mainProcess.SessionId ||
              (!actual.Equals(Path.Combine(binaryDirectory, "webwallpaper64.exe"), StringComparison.OrdinalIgnoreCase) &&
               !actual.Equals(Path.Combine(binaryDirectory, "webwallpaper32.exe"), StringComparison.OrdinalIgnoreCase)))
              throw new InvalidDataException("网页渲染进程与本次官方安装不符。");
            SettingsStore.EnsureNoReparsePoints(actual);
            image = new FileStream(actual, FileMode.Open, FileAccess.Read, FileShare.Read);
            VerifyAuthenticode(actual);
            var surface = new WebSurface(target, container, browser, renderer, image, width, height);
            surface.VerifyIdentity(); surface.Fit();
            await Task.Delay(400, token).ConfigureAwait(false);
            surface.Verify(); return surface;
          }
          catch { renderer.Dispose(); image?.Dispose(); throw; }
        }
        throw new TimeoutException("独立网页窗口尚未建立可验证的渲染区域。");
      }

      private static IntPtr Child(IntPtr parent, string className, int? expectedPid)
      {
        var result = IntPtr.Zero;
        EnumChildWindows(parent, (window, _) =>
        {
          if (GetParent(window) != parent || (expectedPid is { } pid && ProcessId(window) != pid)) return true;
          var name = new StringBuilder(80);
          if (GetClassName(window, name, name.Capacity) <= 0 || name.ToString() != className) return true;
          result = window; return false;
        }, IntPtr.Zero);
        return result;
      }

      private void VerifyIdentity()
      {
        if (_renderer.HasExited || GetParent(_browser) != _container || GetParent(_container) != _target.WindowHandle ||
          ProcessId(_container) != _target.ProcessId || ProcessId(_browser) != _renderer.Id)
          throw new InvalidOperationException("本次网页渲染窗口身份已经改变。");
      }

      private void Fit()
      {
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
          foreach (var child in new[] { _container, _browser })
          {
            VerifyIdentity();
            if (!IsExpectedSize(child) && !SetWindowPos(child, IntPtr.Zero, 0, 0, _width, _height,
                0x0004 | 0x0010 | 0x0200 | 0x0400)) // No Z order, activation, owner reorder or size negotiation.
              throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法校准本次网页壁纸的视口。");
          }
        }
        finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
      }

      private bool IsExpectedSize(IntPtr window) => GetClientRect(window, out var rect) && rect.Right - rect.Left == _width && rect.Bottom - rect.Top == _height;
      internal void Verify()
      {
        VerifyIdentity();
        if (!IsExpectedSize(_container) || !IsExpectedSize(_browser))
          throw new InvalidDataException("独立网页视口与录制尺寸不符，已停止录制。");
      }
      public void Dispose() { _image.Dispose(); _renderer.Dispose(); }
    }
  }
}
