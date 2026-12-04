using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal sealed partial class DreamSkinService
{
  internal event Action<WallpaperEngineItem>? SceneStillReady;
  internal Func<string, bool> IsTrustedVideoWorkshop { get; set; } = WorkshopOriginalStream.IsSteamRoot;
  // All accesses are inside the existing cache/preparation gate.
  private readonly Dictionary<string, (long Length, long Modified, WallpaperRenderedScene Image)> _videoFrames = new(StringComparer.OrdinalIgnoreCase);

  private IEnumerable<WallpaperRenderedVideo> ExistingSceneMovies(string path, int preferred, CancellationToken token,
    IReadOnlySet<string>? matchingFiles = null)
  {
    foreach (var seconds in new[] { preferred, 10, 5, 15, 30 }.Distinct())
      if (_sceneRenderer.TryReadCachedVideo(path, seconds, requireCurrentSource: File.Exists(path),
          token: token, matchingFiles: matchingFiles) is { } movie) yield return movie;
  }

  internal Task<IReadOnlyList<WallpaperRenderedVideo>> ReadPreviousMoviesAsync(string path, int preferred, IReadOnlySet<string>? matchingFiles, CancellationToken token) =>
    TrackPreparation(cancellation => Task.Run<IReadOnlyList<WallpaperRenderedVideo>>(() =>
      ExistingSceneMovies(path, preferred, cancellation, matchingFiles).DistinctBy(movie => movie.Path, StringComparer.OrdinalIgnoreCase).ToArray(), cancellation), token);

  private Task<WallpaperItem> ResolveWorkshopMediaAsync(WallpaperItem item, WallpaperMediaMode mode, bool forApply, CancellationToken token) =>
    TrackPreparation(cancellation => Task.Run(() =>
    {
      cancellation.ThrowIfCancellationRequested();
      if (WorkshopProjectedCover.IsProject(item) && item.WallpaperEngineReference is { } source)
      {
        var type = item.ProjectType ?? source.ProjectType;
        if (type == WorkshopProjectType.Web && mode != WallpaperMediaMode.Still &&
            WorkshopProjectedCover.ReadSavedMovie(source, _nativeDataRoot, cancellation) is { } movie)
          return AsLocalMovie(movie, item.Name);
        if (mode == WallpaperMediaMode.Motion)
          throw new InvalidOperationException(type == WorkshopProjectType.Web
            ? "网页视频尚未生成。请打开 Wallpaper Engine，并在设置中启用网页录制。" : "程序壁纸仅支持显示工坊封面。");
        if (WorkshopProjectedCover.ReadSavedCover(source, _nativeDataRoot, cancellation) is { } savedCover)
          return RenderedSceneFiles.AsWallpaper(savedCover, item.Name, RenderedSceneFiles.Attach(source, savedCover));
        var project = ReadWorkshopProject(source.WorkshopRoot, source.WorkshopId);
        if (project.CoverPath is not { } coverPath)
          throw new InvalidOperationException("此工坊项目没有可用的静态封面。");
        if (!forApply)
        {
          var file = new FileInfo(coverPath);
          return new WallpaperItem(file.FullName, item.Name, file.Extension, WallpaperKind.Image, file.Length, file.LastWriteTime);
        }
        var frame = SaveFrame(ReadCover(coverPath, cancellation), cancellation);
        return RenderedSceneFiles.AsWallpaper(frame, item.Name, RenderedSceneFiles.Attach(source, frame));
      }
      if (item.Kind == WallpaperKind.Video)
      {
        var original = WorkshopOriginalStream.IsLargeVideo(item) ? WorkshopOriginalStream.Bind(item, IsTrustedVideoWorkshop) : null;
        var movie = original is null && WorkshopMediaFiles.HasVideo(item.WallpaperEngineReference)
          ? WorkshopMediaFiles.ReadVideo(_nativeDataRoot, item.Kind, item.WallpaperEngineReference!, cancellation) : item.Path;
        if (mode == WallpaperMediaMode.Still)
        {
          var frame = ReadVideoFrame(movie, cancellation, original);
          return RenderedSceneFiles.AsWallpaper(frame, item.Name, RenderedSceneFiles.Attach(item.WallpaperEngineReference ?? new(), frame));
        }
        if (original is not null) return item with { OriginalStream = original };
        return movie == item.Path ? item : AsLocalMovie(movie, item.Name);
      }
      if (item.Kind != WallpaperKind.Scene) return item;
      var reference = item.WallpaperEngineReference ?? new();
      if (mode != WallpaperMediaMode.Still)
      {
        if (WorkshopMediaFiles.HasVideo(reference))
        {
          try { return AsLocalMovie(WorkshopMediaFiles.ReadVideo(_nativeDataRoot, item.Kind, reference, cancellation), item.Name); }
          catch (Exception error) when (mode == WallpaperMediaMode.Auto && (error is IOException or InvalidDataException or UnauthorizedAccessException))
          { /* The full PNG can still be used if a cached recording was damaged. */ }
        }
        // A fresh import or an upgrade may precede the monitor's completion
        // replay. Use only the renderer's checked source-specific manifest.
        if (ExistingSceneMovies(item.Path, 10, cancellation).FirstOrDefault() is { } movie)
          return AsLocalMovie(movie.Path, item.Name);
      }
      if (mode == WallpaperMediaMode.Motion && forApply)
        throw new InvalidOperationException("动态视频尚未生成。请打开 Wallpaper Engine 并在设置中启用视频生成。");
      var still = RenderedSceneFiles.HasReference(reference) ? RenderedSceneFiles.Read(reference, cancellation)
        : _sceneRenderer.TryReadCached(item.Path, requireCurrentSource: File.Exists(item.Path), token: cancellation);
      if (still is null && forApply && File.Exists(item.Path) && _sceneRenderer.IsEngineRunning())
      {
        try { still = _sceneRenderer.RenderAsync(item.Path, cancellation).GetAwaiter().GetResult(); }
        catch (WallpaperEngineNotRunningException) { /* WE closed between checking and rendering. */ }
      }
      if (still is not null)
        return RenderedSceneFiles.AsWallpaper(still, item.Name, RenderedSceneFiles.Attach(reference, still));
      if (mode == WallpaperMediaMode.Still)
      {
        // A preserved video also contains a full, composed still frame.
        // Keep its actual canvas dimensions; never scale up the Workshop cover.
        var movie = WorkshopMediaFiles.HasVideo(reference)
          ? WorkshopMediaFiles.ReadVideo(_nativeDataRoot, item.Kind, reference, cancellation)
          : ExistingSceneMovies(item.Path, 10, cancellation).FirstOrDefault()?.Path;
        if (movie is not null)
        {
          still = ReadVideoFrame(movie, cancellation);
          return RenderedSceneFiles.AsWallpaper(still, item.Name, RenderedSceneFiles.Attach(reference, still));
        }
      }
      if (!forApply) return item;
      if (mode == WallpaperMediaMode.Still && WallpaperEngineReferenceCatalog.FindScenePreviewPath(item.Path) is { } cover)
      {
        still = SaveFrame(ReadCover(cover, cancellation), cancellation);
        return RenderedSceneFiles.AsWallpaper(still, item.Name, RenderedSceneFiles.Attach(reference, still));
      }
      throw new InvalidOperationException("完整场景尚未生成。打开 Wallpaper Engine 后会自动渲染，也可选择静态图片临时使用工坊封面。");
    }, cancellation), token);

  private static WallpaperItem AsLocalMovie(string path, string name)
  {
    var file = new FileInfo(path);
    return new(file.FullName, name, file.Extension.ToUpperInvariant(), WallpaperKind.Video, file.Length, file.LastWriteTime);
  }

  internal Task<WallpaperRenderedScene> ReadWorkshopOriginalFrameAsync(WallpaperEngineItem item, CancellationToken token) =>
    TrackPreparation(cancellation => Task.Run(() =>
    {
      var original = WorkshopOriginalStream.Bind(item, IsTrustedVideoWorkshop);
      return ReadVideoFrame(original.MediaPath, cancellation, original);
    }, cancellation), token);

  internal Task<WallpaperRenderedScene> ReadGeneratedWebCoverAsync(WallpaperAutoRenderArtifact image, CancellationToken token) =>
    TrackPreparation(cancellation => Task.Run(() =>
    {
      if (image.Sha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) ||
          !string.Equals(image.Path, Path.Combine(_nativeDataRoot, "scene-renders", hash + ".png"), StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("网页壁纸封面位置无效。");
      cancellation.ThrowIfCancellationRequested(); SettingsStore.EnsureNoReparsePoints(image.Path);
      using var input = new FileStream(image.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
      if (input.Length != image.Length || input.Length is < 1 or > RenderedSceneFiles.MaximumBytes)
        throw new InvalidDataException("保存的网页壁纸封面大小无效。");
      var header = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames[0];
      var scene = new WallpaperRenderedScene(image.Path, header.PixelWidth, header.PixelHeight, hash);
      RenderedSceneFiles.Validate(scene, cancellation);
      return scene;
    }, cancellation), token);

  private WallpaperRenderedScene ReadVideoFrame(string path, CancellationToken token, WorkshopOriginalStream? original = null)
  {
    var file = new FileInfo(path);
    SettingsStore.EnsureNoReparsePoints(file.FullName);
    using var lease = original?.OpenRead() ?? new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (!WorkshopMediaFiles.IsMovie(path) || lease.Length < 12 || (original is null && lease.Length > WallpaperVideoEncoder.MaximumBytes))
      throw new InvalidDataException("原视频大小或格式超过当前播放器限制。");
    if (_videoFrames.TryGetValue(path, out var previous) && previous.Length == lease.Length &&
        previous.Modified == file.LastWriteTimeUtc.Ticks && File.Exists(previous.Image.Path))
    {
      RenderedSceneFiles.Validate(previous.Image, token);
      return previous.Image;
    }
    var frame = SaveFrame(WallpaperVideoEncoder.ReadStillFrame(file.FullName, token), token);
    if (_videoFrames.Count >= 256) _videoFrames.Remove(_videoFrames.Keys.First());
    _videoFrames[path] = (lease.Length, file.LastWriteTimeUtc.Ticks, frame);
    return frame;
  }

  private static WallpaperCaptureFrame ReadCover(string path, CancellationToken token)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length is < 1 or > RenderedSceneFiles.MaximumBytes) throw new InvalidDataException("工坊封面文件大小无效。");
    var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
    var first = decoder.Frames[0];
    WallpaperWindowCapture.ValidateDimensions(first.PixelWidth, first.PixelHeight);
    var bitmap = new FormatConvertedBitmap(first, PixelFormats.Bgra32, null, 0);
    var pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
    token.ThrowIfCancellationRequested();
    bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
    return new(bitmap.PixelWidth, bitmap.PixelHeight, pixels);
  }

  private WallpaperRenderedScene SaveFrame(WallpaperCaptureFrame frame, CancellationToken token)
  {
    var directory = Path.Combine(_nativeDataRoot, "scene-renders");
    SettingsStore.EnsureNoReparsePoints(directory); Directory.CreateDirectory(directory);
    var temporary = Path.Combine(directory, ".render-" + Guid.NewGuid().ToString("N") + ".tmp.png");
    try
    {
      token.ThrowIfCancellationRequested();
      frame.SavePng(temporary);
      string sha;
      using (var input = File.OpenRead(temporary)) sha = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
      var stored = new WallpaperRenderedScene(Path.Combine(directory, sha + ".png"), frame.Width, frame.Height, sha);
      token.ThrowIfCancellationRequested(); SettingsStore.EnsureNoReparsePoints(stored.Path);
      try { File.Move(temporary, stored.Path, overwrite: false); } catch (IOException) when (File.Exists(stored.Path)) { }
      RenderedSceneFiles.Validate(stored, token);
      return stored;
    }
    finally { SettingsStore.EnsureNoReparsePoints(temporary); if (File.Exists(temporary)) File.Delete(temporary); }
  }
}
