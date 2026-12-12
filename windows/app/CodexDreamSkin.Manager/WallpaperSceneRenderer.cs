using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CodexDreamSkin.Manager;

internal sealed class WallpaperEngineNotRunningException() : InvalidOperationException("等待打开 Wallpaper Engine，随后自动完成场景渲染。");

internal sealed record WallpaperRenderedScene(string Path, int PixelWidth, int PixelHeight, string Sha256);

// The official engine performs the full scene composition. Only our uniquely
// named pop-out window is captured; no monitor/desktop capture or global
// Wallpaper Engine control command is used. The immutable PNG is independent
// of the original project after a successful import.
internal sealed partial class WallpaperSceneRenderer
{
  private readonly string _cacheRoot;
  internal Func<bool> IsEngineRunning { get; }
  private const int ManifestLimit = 16384;
  private const int ProjectLimit = 4 * 1024 * 1024;
  private const string WindowPrefix = "codex-dream-skin-render-";
  private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(120);
  internal WallpaperVideoInfo? LastVideoRecordingInfo { get; private set; }

  public WallpaperSceneRenderer(string cacheRoot, Func<bool>? engineRunning = null)
  {
    IsEngineRunning = engineRunning ?? MayBeRunning;
    if (string.IsNullOrWhiteSpace(cacheRoot) || !Path.IsPathFullyQualified(cacheRoot))
      throw new ArgumentException("场景成品缓存需要完整目录路径。", nameof(cacheRoot));
    _cacheRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot));
    SettingsStore.EnsureNoReparsePoints(_cacheRoot);
  }

  public WallpaperRenderedScene? TryReadCached(string scenePkg, bool requireCurrentSource = false,
    string? expectedSourceFingerprint = null, CancellationToken token = default)
  {
    token.ThrowIfCancellationRequested();
    try
    {
      ValidateFingerprint(expectedSourceFingerprint);
      var sourcePath = ValidateScenePath(scenePkg);
      var manifest = ReadManifest(sourcePath);
      if (manifest is null) return null;
      if (expectedSourceFingerprint is not null && !string.Equals(manifest.SourceFingerprint, expectedSourceFingerprint, StringComparison.OrdinalIgnoreCase)) return null;
      if (requireCurrentSource)
      {
        using var source = SceneInput.Open(sourcePath, token);
        if (!manifest.Matches(source, expectedSourceFingerprint)) return null;
      }
      var result = new WallpaperRenderedScene(Path.Combine(_cacheRoot, manifest.ImageSha256 + ".png"),
        manifest.Width, manifest.Height, manifest.ImageSha256);
      RenderedSceneFiles.Validate(result, token);
      return result;
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
        InvalidOperationException or JsonException or NotSupportedException or CryptographicException or FormatException)
    { return null; }
  }

  public async Task<WallpaperRenderedScene> RenderAsync(string scenePkg, CancellationToken token = default,
    IProgress<string>? progress = null, string? expectedSourceFingerprint = null)
  {
    ValidateFingerprint(expectedSourceFingerprint);
    token.ThrowIfCancellationRequested();
    var sourcePath = ValidateScenePath(scenePkg);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
    timeout.CancelAfter(OperationTimeout);
    try
    {
      using var serial = await AcquireSerialAsync(timeout.Token).ConfigureAwait(false);
      return await RenderCoreAsync(sourcePath, timeout.Token, progress, expectedSourceFingerprint).ConfigureAwait(false);
    }
    catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
    { throw new TimeoutException("场景生成超过两分钟，请确认 Wallpaper Engine 可以正常播放此项目后重试。", exception); }
  }

  public WallpaperRenderedVideo? TryReadCachedVideo(string scenePkg, int seconds = 10, bool requireCurrentSource = false,
    string? expectedSourceFingerprint = null, CancellationToken token = default, IReadOnlySet<string>? matchingFiles = null)
  {
    token.ThrowIfCancellationRequested();
    try
    {
      WallpaperVideoEncoder.ValidateSeconds(seconds); ValidateFingerprint(expectedSourceFingerprint);
      var path = ValidateScenePath(scenePkg); var manifest = ReadVideoManifest(path, seconds);
      if (manifest is null || (matchingFiles is not null && !matchingFiles.Contains(Path.Combine(_cacheRoot, manifest.VideoSha256 + ".mp4")))) return null;
      if (expectedSourceFingerprint is not null && !string.Equals(manifest.SourceFingerprint, expectedSourceFingerprint, StringComparison.OrdinalIgnoreCase)) return null;
      if (requireCurrentSource)
      {
        using var source = SceneInput.Open(path, token);
        if (!manifest.Matches(source, expectedSourceFingerprint)) return null;
      }
      var video = new WallpaperRenderedVideo(Path.Combine(_cacheRoot, manifest.VideoSha256 + ".mp4"),
        manifest.Width, manifest.Height, manifest.Seconds, manifest.Fps, manifest.VideoSha256);
      WallpaperVideoEncoder.Validate(video, token); return video;
    }
    catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or
      InvalidOperationException or JsonException or NotSupportedException or CryptographicException or FormatException or COMException)
    { return null; }
  }

  public async Task<WallpaperRenderedVideo> RenderVideoAsync(string scenePkg, int seconds = 10,
    CancellationToken token = default, IProgress<string>? progress = null, string? expectedSourceFingerprint = null)
  {
    ValidateFingerprint(expectedSourceFingerprint);
    WallpaperVideoEncoder.ValidateSeconds(seconds); token.ThrowIfCancellationRequested();
    LastVideoRecordingInfo = null;
    var path = ValidateScenePath(scenePkg);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(OperationTimeout);
    try
    {
      using var serial = await AcquireSerialAsync(timeout.Token).ConfigureAwait(false);
      return await RenderVideoCoreAsync(path, seconds, timeout.Token, progress, expectedSourceFingerprint).ConfigureAwait(false);
    }
    catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
    { throw new TimeoutException("场景视频生成超时，未保存不完整成品。", exception); }
  }

  private async Task<WallpaperRenderedVideo> RenderVideoCoreAsync(string sourcePath, int seconds,
    CancellationToken token, IProgress<string>? progress, string? expectedSourceFingerprint)
  {
    progress?.Report("正在校验场景视频缓存…");
    using var source = await Task.Run(() => SceneInput.Open(sourcePath, token), token).ConfigureAwait(false);
    var cached = ReadVideoManifest(sourcePath, seconds);
    if (cached?.Matches(source, expectedSourceFingerprint) == true)
    {
      var video = new WallpaperRenderedVideo(Path.Combine(_cacheRoot, cached.VideoSha256 + ".mp4"),
        cached.Width, cached.Height, cached.Seconds, cached.Fps, cached.VideoSha256);
      try { WallpaperVideoEncoder.Validate(video, token); return video; }
      catch (Exception exception) when (exception is InvalidDataException or IOException or InvalidOperationException or ArgumentException or NotSupportedException or FormatException or COMException) { }
    }
    var layout = WallpaperVideoEncoder.Layout(source.Width, source.Height);
    var output = new VideoCacheManifest(1, source.Path, source.PackageSha256, source.ProjectSha256,
      source.Width, source.Height, layout.Width, layout.Height, seconds, WallpaperVideoEncoder.FramesPerSecond,
      WallpaperVideoEncoder.Bitrate, WallpaperVideoEncoder.FormatVersion, "") { SourceFingerprint = expectedSourceFingerprint };
    return await RecordWindowMovieAsync(source.ProjectPath, source.WorkshopRoot, output, layout, progress, token).ConfigureAwait(false);
  }

  private async Task<WallpaperRenderedVideo> RecordWindowMovieAsync(string projectPath, string workshopRoot, VideoCacheManifest output,
    WallpaperVideoLayout layout, IProgress<string>? progress, CancellationToken token, Action? verifyWebSource = null)
  {
    if (_cacheRoot.Equals(workshopRoot, StringComparison.OrdinalIgnoreCase) ||
        _cacheRoot.StartsWith(workshopRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("视频缓存不能放在 Wallpaper Engine 源项目中。");
    SettingsStore.EnsureNoReparsePoints(_cacheRoot); Directory.CreateDirectory(_cacheRoot);
    SettingsStore.EnsureNoReparsePoints(_cacheRoot);
    if (!IsEngineRunning()) throw new WallpaperEngineNotRunningException();
    using var engine = await Task.Run(() => EngineInstallation.Find(token), token).ConfigureAwait(false);
    var process = FindRunningEngine(engine.Executable);
    if (process is null) throw new WallpaperEngineNotRunningException();
    var ownedName = WindowPrefix + Guid.NewGuid().ToString("N");
    var position = Native.RenderPosition(layout.CaptureWidth, layout.CaptureHeight);
    var temporary = Path.Combine(_cacheRoot, ".video-" + Guid.NewGuid().ToString("N") + ".tmp.mp4");
    WallpaperCaptureTarget? target = null; WallpaperRenderedVideo? result = null;
    Exception? failure = null; var opened = false; var createdDestination = false; var committed = false;
    try
    {
      process.Verify(engine.Executable); opened = true;
      await SendCommandAsync(engine, OpenArguments(projectPath, ownedName, layout.CaptureWidth,
        layout.CaptureHeight, position.X, position.Y), token).ConfigureAwait(false);
      target = await WaitForWindowAsync(process, engine.Executable, ownedName, token).ConfigureAwait(false);
      PrepareOwnedWindow(target, process, engine.Executable, ownedName, layout.CaptureWidth, layout.CaptureHeight, position);
      progress?.Report("正在准备场景动画与系统 4K 编码器…");
      await Task.Delay(2200, token).ConfigureAwait(false);
      using var web = verifyWebSource is null ? null : await Native.WebSurface.OpenAsync(target, process, engine.Executable,
        layout.CaptureWidth, layout.CaptureHeight, ownedName, token).ConfigureAwait(false);
      void Verify()
      {
        VerifyOwnedWindow(target, process, engine.Executable, ownedName);
        web?.Verify();
      }
      Verify();
      LastVideoRecordingInfo = await WallpaperVideoEncoder.RecordAsync(target, temporary, layout, output.Seconds, Verify, token, progress).ConfigureAwait(false);
      token.ThrowIfCancellationRequested();
      var digest = HashFile(temporary, WallpaperVideoEncoder.MaximumBytes, token);
      result = new WallpaperRenderedVideo(Path.Combine(_cacheRoot, digest + ".mp4"), layout.Width, layout.Height,
        output.Seconds, WallpaperVideoEncoder.FramesPerSecond, digest);
      SettingsStore.EnsureNoReparsePoints(result.Path);
      if (File.Exists(result.Path)) WallpaperVideoEncoder.Validate(result, token);
      else
      {
        try { File.Move(temporary, result.Path, overwrite: false); createdDestination = true; }
        catch (IOException) when (File.Exists(result.Path)) { WallpaperVideoEncoder.Validate(result, token); }
      }
      WallpaperVideoEncoder.Validate(result, token); token.ThrowIfCancellationRequested();
      await CloseOwnedWindowAsync(engine, process, ownedName, target).ConfigureAwait(false);
      opened = false;
      verifyWebSource?.Invoke();
      WriteVideoManifest(output with { VideoSha256 = digest }, token);
      committed = true;
    }
    catch (Exception exception) { failure = exception; }
    finally
    {
      if (opened)
      {
        try { await CloseOwnedWindowAsync(engine, process, ownedName, target).ConfigureAwait(false); }
        catch (Exception exception) { failure = failure is null ? exception : new AggregateException("视频生成未完成，且临时场景关闭失败。", failure, exception); }
      }
      try
      {
        SettingsStore.EnsureNoReparsePoints(temporary); if (File.Exists(temporary)) File.Delete(temporary);
        if (!committed && createdDestination && result is not null)
        { SettingsStore.EnsureNoReparsePoints(result.Path); if (File.Exists(result.Path)) File.Delete(result.Path); }
      }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { failure ??= exception; }
    }
    if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    progress?.Report("4K 场景视频已保存。");
    return result ?? throw new InvalidDataException("场景视频未完成。");
  }

  internal static string VideoSourceKey(string sourcePath, int seconds)
  {
    WallpaperVideoEncoder.ValidateSeconds(seconds);
    var key = Path.GetFileName(sourcePath).Equals("project.json", StringComparison.OrdinalIgnoreCase)
      ? "web-window-3840x2160-v1:" + ValidateWorkshopPath(sourcePath, "project.json").ToUpperInvariant()
      : SourceKey(sourcePath);
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
      WallpaperVideoEncoder.FormatVersion + "\n" + key + "\n" + seconds.ToString(CultureInfo.InvariantCulture)))).ToLowerInvariant();
  }
  private VideoCacheManifest? ReadVideoManifest(string sourcePath, int seconds)
  {
    var path = Path.Combine(_cacheRoot, VideoSourceKey(sourcePath, seconds) + ".video.json");
    SettingsStore.EnsureNoReparsePoints(path); if (!File.Exists(path)) return null;
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length is < 1 or > ManifestLimit) throw new InvalidDataException("场景视频索引大小无效。");
    var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
    using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject().Any(property => !names.Add(property.Name)))
      throw new InvalidDataException("场景视频索引结构无效。");
    var manifest = JsonSerializer.Deserialize<VideoCacheManifest>(bytes,
      new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ?? throw new InvalidDataException("场景视频索引为空。");
    if (manifest.Schema != 1 || !string.Equals(manifest.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase) ||
        !IsHash(manifest.PackageSha256) || !IsHash(manifest.ProjectSha256) || !IsHash(manifest.VideoSha256) ||
        (manifest.SourceFingerprint is not null && !IsHash(manifest.SourceFingerprint)) ||
        manifest.Seconds != seconds || manifest.Fps != WallpaperVideoEncoder.FramesPerSecond ||
        manifest.Bitrate != WallpaperVideoEncoder.Bitrate || manifest.Format != WallpaperVideoEncoder.FormatVersion)
      throw new InvalidDataException("场景视频索引参数无效。");
    var expected = WallpaperVideoEncoder.Layout(manifest.SourceWidth, manifest.SourceHeight);
    if (manifest.Width != expected.Width || manifest.Height != expected.Height) throw new InvalidDataException("场景视频索引分辨率无效。");
    return manifest;
  }
  private void WriteVideoManifest(VideoCacheManifest manifest, CancellationToken token)
  {
    var path = Path.Combine(_cacheRoot, VideoSourceKey(manifest.SourcePath, manifest.Seconds) + ".video.json");
    var temporary = Path.Combine(_cacheRoot, ".video-manifest-" + Guid.NewGuid().ToString("N") + ".tmp");
    var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
    if (bytes.Length > ManifestLimit) throw new InvalidDataException("场景视频索引超出限制。");
    try
    {
      SettingsStore.EnsureNoReparsePoints(path);
      using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(true); }
      token.ThrowIfCancellationRequested(); SettingsStore.EnsureNoReparsePoints(temporary); SettingsStore.EnsureNoReparsePoints(path);
      File.Move(temporary, path, overwrite: true);
    }
    finally { SettingsStore.EnsureNoReparsePoints(temporary); if (File.Exists(temporary)) File.Delete(temporary); }
  }
  private sealed record VideoCacheManifest(int Schema, string SourcePath, string PackageSha256, string ProjectSha256,
    int SourceWidth, int SourceHeight, int Width, int Height, int Seconds, int Fps, int Bitrate, string Format, string VideoSha256)
  {
    public string? SourceFingerprint { get; init; }
    public bool Matches(SceneInput source, string? fingerprint) => SourceWidth == source.Width && SourceHeight == source.Height &&
      PackageSha256.Equals(source.PackageSha256, StringComparison.OrdinalIgnoreCase) && ProjectSha256.Equals(source.ProjectSha256, StringComparison.OrdinalIgnoreCase) &&
      (fingerprint is null || string.Equals(SourceFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
  }

  private async Task<WallpaperRenderedScene> RenderCoreAsync(string sourcePath, CancellationToken token, IProgress<string>? progress,
    string? expectedSourceFingerprint)
  {
    progress?.Report("正在校验场景与本地成品…");
    using var source = await Task.Run(() => SceneInput.Open(sourcePath, token), token).ConfigureAwait(false);
    var cached = ReadManifest(sourcePath);
    if (cached?.Matches(source, expectedSourceFingerprint) == true)
    {
      var existing = new WallpaperRenderedScene(Path.Combine(_cacheRoot, cached.ImageSha256 + ".png"), cached.Width, cached.Height, cached.ImageSha256);
      try { RenderedSceneFiles.Validate(existing, token); return existing; }
      catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or ArgumentException or NotSupportedException or FormatException) { }
    }
    if (_cacheRoot.Equals(source.WorkshopRoot, StringComparison.OrdinalIgnoreCase) ||
        _cacheRoot.StartsWith(source.WorkshopRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("场景成品缓存不能放在 Wallpaper Engine 源项目中。");
    SettingsStore.EnsureNoReparsePoints(_cacheRoot); Directory.CreateDirectory(_cacheRoot);
    SettingsStore.EnsureNoReparsePoints(_cacheRoot);
    progress?.Report("正在准备 Wallpaper Engine 场景渲染…");
    if (!IsEngineRunning()) throw new WallpaperEngineNotRunningException();
    using var engine = await Task.Run(() => EngineInstallation.Find(token), token).ConfigureAwait(false);
    var process = FindRunningEngine(engine.Executable);
    if (process is null) throw new WallpaperEngineNotRunningException();
    var ownedName = WindowPrefix + Guid.NewGuid().ToString("N");
    var geometry = Native.RenderPosition(source.Width, source.Height);
    var opened = false;
    WallpaperCaptureTarget? target = null;
    var temporary = Path.Combine(_cacheRoot, ".render-" + Guid.NewGuid().ToString("N") + ".tmp.png");
    Exception? failure = null;
    WallpaperRenderedScene? result = null;
    try
    {
      process.Verify(engine.Executable);
      var arguments = OpenArguments(source.ProjectPath, ownedName, source.Width, source.Height, geometry.X, geometry.Y);
      // Mark before the command starts: cancellation after dispatch still
      // closes this unique location, including a late-created pop-out.
      opened = true;
      await SendCommandAsync(engine, arguments, token).ConfigureAwait(false);
      target = await WaitForWindowAsync(process, engine.Executable, ownedName, token).ConfigureAwait(false);
      PrepareOwnedWindow(target, process, engine.Executable, ownedName, source.Width, source.Height, geometry);
      progress?.Report($"正在按原始画布 {source.Width} × {source.Height} 渲染…");
      // CLI has no documented "scene loaded" event. Allow shaders/assets to
      // settle, then take independent frames. WGC never samples another HWND.
      await Task.Delay(2200, token).ConfigureAwait(false);
      VerifyOwnedWindow(target, process, engine.Executable, ownedName);
      WallpaperCaptureFrame? frame = null;
      for (var attempt = 0; attempt < 4; attempt++)
      {
        var sample = await WallpaperWindowCapture.CaptureAsync(target, source.Width, source.Height, token).ConfigureAwait(false);
        VerifyOwnedWindow(target, process, engine.Executable, ownedName);
        var blank = WallpaperStill.Blank(sample);
        if (!blank || (frame is null && !sample.IsFullyTransparent)) frame = sample;
        if (attempt >= 1 && !blank) break;
        if (attempt < 3) await Task.Delay(blank ? 1100 : 450, token).ConfigureAwait(false);
      }
      if (frame is null) throw new InvalidDataException("未获得场景原始画布。");
      progress?.Report("正在保存完整分辨率的场景成品…");
      await Task.Run(() => frame.SavePng(temporary), token).ConfigureAwait(false);
      token.ThrowIfCancellationRequested();
      var digest = HashFile(temporary, RenderedSceneFiles.MaximumBytes, token);
      var destination = Path.Combine(_cacheRoot, digest + ".png");
      result = new WallpaperRenderedScene(destination, source.Width, source.Height, digest);
      SettingsStore.EnsureNoReparsePoints(destination);
      if (File.Exists(destination)) RenderedSceneFiles.Validate(result, token);
      else
      {
        try { File.Move(temporary, destination, overwrite: false); }
        catch (IOException) when (File.Exists(destination)) { RenderedSceneFiles.Validate(result, token); }
      }
      RenderedSceneFiles.Validate(result, token);
      token.ThrowIfCancellationRequested();
      WriteManifest(new CacheManifest(1, source.Path, source.PackageSha256, source.ProjectSha256,
        source.Width, source.Height, digest) { SourceFingerprint = expectedSourceFingerprint }, token);
    }
    catch (Exception exception) { failure = exception; }
    finally
    {
      if (opened)
      {
        // Cancellation never becomes a global stop/close. The independent
        // bounded cleanup only addresses our random, prevalidated location.
        try { await CloseOwnedWindowAsync(engine, process, ownedName, target).ConfigureAwait(false); }
        catch (Exception exception)
        {
          failure = failure is null ? exception : new AggregateException("场景生成未完成，且临时场景窗口关闭失败。", failure, exception);
        }
      }
      try
      {
        SettingsStore.EnsureNoReparsePoints(temporary);
        if (File.Exists(temporary)) File.Delete(temporary);
      }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
      { failure ??= exception; }
    }
    if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    progress?.Report("原始分辨率场景成品已保存。");
    return result ?? throw new InvalidDataException("场景成品生成未完成。");
  }

  internal static string[] OpenArguments(string projectPath, string windowName, int width, int height, int x, int y)
  {
    ValidateOwnedName(windowName); WallpaperWindowCapture.ValidateDimensions(width, height);
    if (!Path.IsPathFullyQualified(projectPath) || !Path.GetFileName(projectPath).Equals("project.json", StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("场景项目入口无效。");
    return ["-control", "openWallpaper", "-file", projectPath, "-playInWindow", windowName,
      "-width", width.ToString(CultureInfo.InvariantCulture), "-height", height.ToString(CultureInfo.InvariantCulture),
      "-x", x.ToString(CultureInfo.InvariantCulture), "-y", y.ToString(CultureInfo.InvariantCulture), "-borderless"];
  }

  private CacheManifest? ReadManifest(string sourcePath)
  {
    SettingsStore.EnsureNoReparsePoints(_cacheRoot);
    var path = ManifestPath(sourcePath);
    if (!File.Exists(path)) return null;
    SettingsStore.EnsureNoReparsePoints(path);
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length is < 1 or > ManifestLimit) throw new InvalidDataException("场景成品索引大小无效。");
    var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
    using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    if (document.RootElement.ValueKind != JsonValueKind.Object ||
        document.RootElement.EnumerateObject().Any(property => !names.Add(property.Name)))
      throw new InvalidDataException("场景成品索引结构无效。");
    var manifest = JsonSerializer.Deserialize<CacheManifest>(bytes,
      new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ??
      throw new InvalidDataException("场景成品索引为空。");
    if (manifest.Schema != 1 || !string.Equals(manifest.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase) ||
        !IsHash(manifest.PackageSha256) || !IsHash(manifest.ProjectSha256) || !IsHash(manifest.ImageSha256) ||
        (manifest.SourceFingerprint is not null && !IsHash(manifest.SourceFingerprint)))
      throw new InvalidDataException("场景成品索引校验失败。");
    WallpaperWindowCapture.ValidateDimensions(manifest.Width, manifest.Height);
    return manifest;
  }

  private void WriteManifest(CacheManifest manifest, CancellationToken token)
  {
    var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
    if (bytes.Length > ManifestLimit) throw new InvalidDataException("场景成品索引超出限制。");
    var path = ManifestPath(manifest.SourcePath);
    var temporary = Path.Combine(_cacheRoot, ".manifest-" + Guid.NewGuid().ToString("N") + ".tmp");
    try
    {
      SettingsStore.EnsureNoReparsePoints(path);
      using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      { file.Write(bytes); file.Flush(true); }
      token.ThrowIfCancellationRequested();
      SettingsStore.EnsureNoReparsePoints(temporary); SettingsStore.EnsureNoReparsePoints(path);
      File.Move(temporary, path, overwrite: true);
    }
    finally { SettingsStore.EnsureNoReparsePoints(temporary); if (File.Exists(temporary)) File.Delete(temporary); }
  }

  private string ManifestPath(string sourcePath) => Path.Combine(_cacheRoot, SourceKey(sourcePath) + ".json");
  internal static string SourceKey(string sourcePath) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
    "scene-render-v1\n" + ValidateScenePath(sourcePath).ToUpperInvariant()))).ToLowerInvariant();
  private static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
  private static void ValidateFingerprint(string? value)
  { if (value is not null && !IsHash(value)) throw new ArgumentException("场景来源指纹必须是 64 位 SHA-256。"); }
  private static string ValidateScenePath(string path) => ValidateWorkshopPath(path, "scene.pkg");
  private static string ValidateWorkshopPath(string path, string fileName)
  {
    if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !Path.IsPathFullyQualified(path))
      throw new InvalidDataException("Wallpaper Engine 场景路径无效。");
    var full = Path.GetFullPath(path); var directory = Path.GetDirectoryName(full);
    var root = directory is null ? null : Path.GetDirectoryName(directory); var id = directory is null ? "" : Path.GetFileName(directory);
    if (full.StartsWith(@"\\", StringComparison.Ordinal) || !Path.GetFileName(full).Equals(fileName, StringComparison.OrdinalIgnoreCase) || id.Length is < 1 or > 20 ||
        !id.All(char.IsAsciiDigit) || root is null || !root.EndsWith(Path.DirectorySeparatorChar +
          Path.Combine("steamapps", "workshop", "content", "431960"), StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("仅接受 Wallpaper Engine Workshop 数字项目目录中的指定入口。");
    SettingsStore.EnsureNoReparsePoints(full);
    return full;
  }
  private static string HashFile(string path, long maximum, CancellationToken token)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    return Hash(input, maximum, token);
  }
  private static string Hash(FileStream input, long maximum, CancellationToken token)
  {
    if (input.Length is < 1 || input.Length > maximum) throw new InvalidDataException("场景文件大小超出允许范围。");
    input.Position = 0; using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var buffer = new byte[65536]; int count;
    while ((count = input.Read(buffer)) > 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, count); }
    return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
  }

  private sealed record CacheManifest(int Schema, string SourcePath, string PackageSha256, string ProjectSha256,
    int Width, int Height, string ImageSha256)
  {
    public string? SourceFingerprint { get; init; }
    public bool Matches(SceneInput input, string? fingerprint) => string.Equals(PackageSha256, input.PackageSha256, StringComparison.OrdinalIgnoreCase) &&
      string.Equals(ProjectSha256, input.ProjectSha256, StringComparison.OrdinalIgnoreCase) && Width == input.Width && Height == input.Height &&
      (fingerprint is null || string.Equals(SourceFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
  }

  private sealed class SceneInput : IDisposable
  {
    private readonly FileStream _package; private readonly FileStream _project;
    public string Path { get; } public string ProjectPath { get; } public string WorkshopRoot { get; }
    public string PackageSha256 { get; } public string ProjectSha256 { get; }
    public int Width { get; } public int Height { get; }
    private SceneInput(string path, string projectPath, FileStream package, FileStream project, string packageHash,
      string projectHash, WallpaperSceneCanvas canvas)
    {
      Path = path; ProjectPath = projectPath; _package = package; _project = project;
      WorkshopRoot = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path))!;
      PackageSha256 = packageHash; ProjectSha256 = projectHash; Width = canvas.PixelWidth; Height = canvas.PixelHeight;
    }
    public static SceneInput Open(string path, CancellationToken token)
    {
      path = ValidateScenePath(path); var projectPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, "project.json");
      SettingsStore.EnsureNoReparsePoints(projectPath);
      var package = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      FileStream? project = null;
      try
      {
        project = new FileStream(projectPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        SettingsStore.EnsureNoReparsePoints(path); SettingsStore.EnsureNoReparsePoints(projectPath);
        var packageHash = Hash(package, WallpaperSceneArchive.MaximumPackageBytes, token);
        var projectHash = Hash(project, ProjectLimit, token);
        project.Position = 0; var bytes = new byte[(int)project.Length]; project.ReadExactly(bytes);
        var start = bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 }) ? 3 : 0;
        using var document = JsonDocument.Parse(bytes.AsMemory(start), new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement; var keys = new HashSet<string>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(property => !keys.Add(property.Name)) ||
            !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
            !string.Equals(type.GetString(), "scene", StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty("file", out var file) || file.ValueKind != JsonValueKind.String ||
            (!string.Equals(file.GetString(), "scene.pkg", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(file.GetString(), "scene.json", StringComparison.OrdinalIgnoreCase)))
          throw new InvalidDataException("项目入口必须明确声明场景，并引用 scene.pkg 或包内 scene.json。");
        // Published Workshop scenes commonly retain file=scene.json while
        // distributing that entry inside scene.pkg. Reject an ambiguous loose
        // entry: the official engine and our dimension reader must use the
        // same source, whose entire package stays locked during capture.
        if (File.Exists(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, "scene.json")))
          throw new InvalidDataException("场景包旁存在另一个 scene.json，无法确认官方渲染入口，未猜测原始尺寸。");
        var canvas = WallpaperSceneArchive.ReadCanvas(path, token);
        return new SceneInput(path, projectPath, package, project, packageHash, projectHash, canvas);
      }
      catch { project?.Dispose(); package.Dispose(); throw; }
    }
    public void Dispose() { _project.Dispose(); _package.Dispose(); }
  }

  private static async Task<IDisposable> AcquireSerialAsync(CancellationToken token)
  {
    using var identity = WindowsIdentity.GetCurrent();
    var suffix = identity.User?.Value ?? throw new InvalidOperationException("无法识别当前用户的场景生成队列。");
    var semaphore = new Semaphore(1, 1, @"Local\CodexDreamSkin.SceneRenderer." + suffix);
    var acquired = false;
    try
    {
      acquired = await Task.Run(() => WaitHandle.WaitAny([semaphore, token.WaitHandle]) == 0, CancellationToken.None).ConfigureAwait(false);
      token.ThrowIfCancellationRequested();
      return new SerialLease(semaphore);
    }
    catch { if (acquired) semaphore.Release(); semaphore.Dispose(); throw; }
  }
  private sealed class SerialLease(Semaphore semaphore) : IDisposable
  { public void Dispose() { semaphore.Release(); semaphore.Dispose(); } }

  private sealed record EngineProcess(int ProcessId, long StartedUtcTicks)
  {
    public void Verify(string executable)
    {
      using var process = Process.GetProcessById(ProcessId);
      if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != StartedUtcTicks ||
          !string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Wallpaper Engine 进程身份已经改变，请重新导入。");
    }
  }
  private static EngineProcess? FindRunningEngine(string executable)
  {
    var name = Path.GetFileNameWithoutExtension(executable);
    foreach (var process in Process.GetProcessesByName(name))
      using (process)
      {
        try
        {
          if (!process.HasExited && string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
            return new EngineProcess(process.Id, process.StartTime.ToUniversalTime().Ticks);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) { }
      }
    return null;
  }
  internal static bool MayBeRunning()
  {
    foreach (var name in new[] { "wallpaper32", "wallpaper64" })
    {
      var processes = Process.GetProcessesByName(name);
      try { if (processes.Length > 0) return true; }
      finally { foreach (var process in processes) process.Dispose(); }
    }
    return false;
  }

  private static Process StartVerified(EngineInstallation engine, IEnumerable<string> arguments)
  {
    engine.VerifyUnchanged();
    var start = new ProcessStartInfo(engine.Executable)
    { WorkingDirectory = Path.GetDirectoryName(engine.Executable)!, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    return Process.Start(start) ?? throw new InvalidOperationException("无法调用已验证的 Wallpaper Engine。");
  }
  private static async Task SendCommandAsync(EngineInstallation engine, IEnumerable<string> arguments, CancellationToken token)
  {
    using var process = StartVerified(engine, arguments);
    ManagerResourceProcesses.Track(process);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(8));
    try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
    catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
    { throw new TimeoutException("Wallpaper Engine 未响应场景命令。", exception); }
    if (process.ExitCode != 0) throw new InvalidOperationException("Wallpaper Engine 未接受场景命令（" + process.ExitCode + "）。");
  }
  private static async Task<WallpaperCaptureTarget> WaitForWindowAsync(EngineProcess process, string executable,
    string name, CancellationToken token)
  {
    var elapsed = Stopwatch.StartNew();
    while (elapsed.Elapsed < TimeSpan.FromSeconds(25))
    {
      token.ThrowIfCancellationRequested(); process.Verify(executable);
      var window = Native.FindOwnedWindow(process.ProcessId, name);
      if (window != IntPtr.Zero) return new WallpaperCaptureTarget(window, process.ProcessId, process.StartedUtcTicks);
      await Task.Delay(100, token).ConfigureAwait(false);
    }
    throw new TimeoutException("未找到本次创建的独立场景窗口，未捕获其他窗口。");
  }
  private static void VerifyOwnedWindowIdentity(WallpaperCaptureTarget target, EngineProcess process, string executable, string name)
  {
    process.Verify(executable);
    if (target.ProcessId != process.ProcessId || !Native.IsWindow(target.WindowHandle) || Native.ProcessId(target.WindowHandle) != process.ProcessId ||
        Native.Title(target.WindowHandle) != name || target.StartedUtcTicks != process.StartedUtcTicks)
      throw new InvalidOperationException("临时场景窗口身份已经改变，已停止捕获。");
  }
  private static void VerifyOwnedWindow(WallpaperCaptureTarget target, EngineProcess process, string executable, string name)
  {
    VerifyOwnedWindowIdentity(target, process, executable, name);
    if (Native.GetForegroundWindow() == target.WindowHandle)
      throw new InvalidOperationException("临时场景窗口意外获取了焦点，已停止生成并关闭此临时窗口。");
  }
  private static void PrepareOwnedWindow(WallpaperCaptureTarget target, EngineProcess process, string executable,
    string name, int width, int height, Point position)
  {
    // The engine may activate its newly created pop-out before we can apply
    // NOACTIVATE. Normalize only the verified new window before enforcing the
    // capture-time foreground guard; never activate any other application.
    VerifyOwnedWindowIdentity(target, process, executable, name);
    Native.PrepareOwnedWindow(target.WindowHandle, width, height, position);
    VerifyOwnedWindow(target, process, executable, name);
  }
  private static async Task CloseOwnedWindowAsync(EngineInstallation engine, EngineProcess process, string name, WallpaperCaptureTarget? target)
  {
    ValidateOwnedName(name);
    // An exited engine has no remaining renderer window; never redirect the
    // close command to a replacement process or a different installation.
    try { process.Verify(engine.Executable); }
    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception) { return; }
    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    await SendCommandAsync(engine, ["-control", "closeWallpaper", "-location", name], cleanup.Token).ConfigureAwait(false);
    var timer = Stopwatch.StartNew();
    while (timer.Elapsed < TimeSpan.FromSeconds(3))
    {
      if (Native.FindOwnedWindow(process.ProcessId, name) == IntPtr.Zero) return;
      await Task.Delay(100).ConfigureAwait(false);
    }
    throw new InvalidOperationException("Wallpaper Engine 未关闭本次临时场景窗口；未关闭主程序或其他壁纸。");
  }
  private static void ValidateOwnedName(string name)
  {
    if (name.Length != WindowPrefix.Length + 32 || !name.StartsWith(WindowPrefix, StringComparison.Ordinal) ||
        !name.AsSpan(WindowPrefix.Length).ToString().All(char.IsAsciiHexDigit))
      throw new InvalidDataException("独立场景窗口标识无效。");
  }

  private sealed class EngineInstallation : IDisposable
  {
    public string Executable { get; }
    private readonly FileStream _lockedExecutable;
    private EngineInstallation(string path, FileStream locked) { Executable = path; _lockedExecutable = locked; }
    public static EngineInstallation Find(CancellationToken token)
    {
      var roots = SteamLibraries();
      var candidates = new List<string>();
      foreach (var root in roots)
      {
        token.ThrowIfCancellationRequested();
        var manifest = Path.Combine(root, "steamapps", "appmanifest_431960.acf");
        if (!File.Exists(manifest)) continue;
        var text = ReadSmallText(manifest, 1024 * 1024);
        if (VdfSingle(text, "appid") != "431960") continue;
        var directory = VdfSingle(text, "installdir");
        if (directory.Length is < 1 or > 180 || directory is "." or ".." || directory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            directory.EndsWith(' ') || directory.EndsWith('.')) continue;
        var install = Path.Combine(root, "steamapps", "common", directory);
        foreach (var name in new[] { "wallpaper64.exe", "wallpaper32.exe" })
        { var executable = Path.Combine(install, name); if (File.Exists(executable)) candidates.Add(Path.GetFullPath(executable)); }
      }
      foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(path => FindRunningEngine(path) is not null))
      {
        token.ThrowIfCancellationRequested();
        SettingsStore.EnsureNoReparsePoints(path);
        var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
          if (locked.Length is < 65536 or > 128 * 1024 * 1024) throw new InvalidDataException("Wallpaper Engine 主程序大小无效。");
          VerifyAuthenticode(path);
          var version = FileVersionInfo.GetVersionInfo(path);
          if (!string.Equals(version.ProductName, "Wallpaper Engine", StringComparison.Ordinal) ||
              !string.Equals(version.OriginalFilename, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) ||
              !string.Equals(version.CompanyName, "Skutta Software GmbH", StringComparison.Ordinal))
            throw new InvalidDataException("Wallpaper Engine 程序身份不符合已验证的官方发行版本。");
          SettingsStore.EnsureNoReparsePoints(path);
          return new EngineInstallation(path, locked);
        }
        catch { locked.Dispose(); throw; }
      }
      throw new FileNotFoundException("未找到可验证的 Steam 版 Wallpaper Engine，请先通过 Steam 完成安装。");
    }
    public void VerifyUnchanged()
    { SettingsStore.EnsureNoReparsePoints(Executable); if (_lockedExecutable.SafeFileHandle.IsClosed) throw new ObjectDisposedException(nameof(EngineInstallation)); }
    public void Dispose() => _lockedExecutable.Dispose();
  }
  internal static IReadOnlyCollection<string> SteamLibraries()
  {
    var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    void Add(string? path)
    {
      if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !Path.IsPathFullyQualified(path)) return;
      var full = Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar)).TrimEnd(Path.DirectorySeparatorChar);
      SettingsStore.EnsureNoReparsePoints(full); if (Directory.Exists(Path.Combine(full, "steamapps"))) roots.Add(full);
    }
    using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) Add(key?.GetValue("SteamPath") as string);
    foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
    {
      using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
      using var key = machine.OpenSubKey(@"SOFTWARE\Valve\Steam"); Add(key?.GetValue("InstallPath") as string);
    }
    foreach (var root in roots.ToArray())
    {
      var path = Path.Combine(root, "steamapps", "libraryfolders.vdf");
      if (!File.Exists(path)) continue;
      foreach (var library in VdfValues(ReadSmallText(path, 2 * 1024 * 1024), "path").Take(129))
      { if (roots.Count >= 128) throw new InvalidDataException("Steam 游戏库数量超出限制。"); Add(library); }
    }
    return roots;
  }
  private static string ReadSmallText(string path, int maximum)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length is < 1 || input.Length > maximum) throw new InvalidDataException("Steam 安装元数据大小无效。");
    var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
    return new UTF8Encoding(false, true).GetString(bytes);
  }
  private static IEnumerable<string> VdfValues(string text, string key)
  {
    var pattern = "(?m)^\\s*\"" + Regex.Escape(key) + "\"\\s*\"((?:\\\\.|[^\"\\\\])*)\"\\s*$";
    foreach (Match match in Regex.Matches(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
    {
      var encoded = match.Groups[1].Value;
      var value = new StringBuilder();
      for (var index = 0; index < encoded.Length; index++)
      {
        var c = encoded[index];
        if (c == '\\')
        { if (++index == encoded.Length || encoded[index] is not ('\\' or '"')) throw new InvalidDataException("Steam 元数据转义无效。"); c = encoded[index]; }
        if (char.IsControl(c)) throw new InvalidDataException("Steam 元数据包含控制字符。");
        value.Append(c);
      }
      yield return value.ToString();
    }
  }
  private static string VdfSingle(string text, string key)
  {
    var values = VdfValues(text, key).Take(2).ToArray();
    if (values.Length != 1) throw new InvalidDataException("Steam 安装元数据字段缺失或重复。");
    return values[0];
  }

  private static void VerifyAuthenticode(string path)
  {
    var file = new Native.TrustFile { Size = (uint)Marshal.SizeOf<Native.TrustFile>(), Path = path };
    var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<Native.TrustFile>());
    try
    {
      Marshal.StructureToPtr(file, pointer, false);
      var data = new Native.TrustData
      {
        Size = (uint)Marshal.SizeOf<Native.TrustData>(), UiChoice = 2, UnionChoice = 1, FileInfo = pointer,
        StateAction = 1, ProviderFlags = 0x00001000,
      };
      var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
      try
      {
        if (Native.WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0)
          throw new InvalidDataException("Wallpaper Engine 数字签名未通过 Windows 信任校验，未运行该程序。");
        using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
        if (certificate.GetNameInfo(X509NameType.SimpleName, false) != "Skutta Software GmbH")
          throw new InvalidDataException("Wallpaper Engine 签名发布者不符，未运行该程序。");
      }
      finally { data.StateAction = 2; _ = Native.WinVerifyTrust(new IntPtr(-1), ref action, ref data); }
    }
    finally { Marshal.DestroyStructure<Native.TrustFile>(pointer); Marshal.FreeHGlobal(pointer); }
  }

  private static partial class Native
  {
    private delegate bool EnumProc(IntPtr window, IntPtr parameter);
    public static int ProcessId(IntPtr window) { _ = GetWindowThreadProcessId(window, out var process); return checked((int)process); }
    public static string Title(IntPtr window) { var text = new StringBuilder(256); _ = GetWindowText(window, text, text.Capacity); return text.ToString(); }
    public static IntPtr FindOwnedWindow(int processId, string name)
    {
      var result = IntPtr.Zero;
      EnumWindows((window, _) => { if (ProcessId(window) != processId || Title(window) != name) return true; result = window; return false; }, IntPtr.Zero);
      return result;
    }
    public static Point RenderPosition(int width, int height)
    {
      var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
      try
      {
        var right = checked(GetSystemMetrics(76) + GetSystemMetrics(78));
        return new Point(checked(right + 64), GetSystemMetrics(77));
      }
      finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
    }
    public static void PrepareOwnedWindow(IntPtr window, int width, int height, Point position)
    {
      var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
      try
      {
        // Hide before changing extended styles, then show with NOACTIVATE.
        // This also lets the system deactivate an initially active pop-out
        // without explicitly choosing or activating another window.
        ShowWindow(window, 0); // SW_HIDE also deactivates a previously active window.
        if (IsWindowVisible(window))
          throw new InvalidOperationException("无法隐藏本次临时场景窗口并完成初始化。");
        // WGC rejects tool windows and hidden-owner surrogate windows. Only
        // this invocation's identified pop-out receives these temporary bits.
        var style = GetWindowLongPtr(window, -20).ToInt64();
        style = (style & ~0x80L) | 0x08000000L | 0x00040000L;
        Marshal.SetLastPInvokeError(0);
        if (SetWindowLongPtr(window, -20, new IntPtr(style)) == IntPtr.Zero && Marshal.GetLastPInvokeError() != 0)
          throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法设置临时场景窗口的非激活样式。");
        var rect = new Rect { Right = width, Bottom = height };
        if (!AdjustWindowRectExForDpi(ref rect, unchecked((uint)GetWindowLongPtr(window, -16).ToInt64()), false,
              unchecked((uint)style), GetDpiForWindow(window))) throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!SetWindowPos(window, IntPtr.Zero, position.X, position.Y, rect.Right - rect.Left, rect.Bottom - rect.Top,
              0x0004 | 0x0010 | 0x0020 | 0x0040 | 0x0200)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法保持场景原始画布尺寸。");
        if (!GetClientRect(window, out var client) || client.Right - client.Left != width || client.Bottom - client.Top != height)
          throw new InvalidDataException("Wallpaper Engine 未保持请求的原画布尺寸，未缩小图片。");
      }
      finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct TrustFile
    { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr FileHandle; public IntPtr KnownSubject; }
    [StructLayout(LayoutKind.Sequential)] internal struct TrustData
    {
      public uint Size; public IntPtr PolicyCallback, SipClient; public uint UiChoice, RevocationChecks, UnionChoice;
      public IntPtr FileInfo; public uint StateAction; public IntPtr StateData, UrlReference; public uint ProviderFlags, UiContext;
    }
    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetParent(IntPtr child);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int GetClassName(IntPtr window, StringBuilder name, int maximum);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int maximum);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool AdjustWindowRectExForDpi(ref Rect rectangle, uint style, bool menu, uint extended, uint dpi);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool GetClientRect(IntPtr window, out Rect rectangle);
  }
}
