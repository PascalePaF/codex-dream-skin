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
          throw new WallpaperItemException(type == WorkshopProjectType.Web
            ? "网页视频尚未生成。请打开 Wallpaper Engine，并在设置中启用网页录制。" : "程序壁纸仅支持显示工坊封面。");
        var savedCover = WorkshopProjectedCover.ReadSavedCover(source, _nativeDataRoot, cancellation);
        if (type == WorkshopProjectType.Web)
          savedCover = RecoverStill(savedCover, source, null, cancellation);
        if (savedCover is not null)
          return RenderedSceneFiles.AsWallpaper(savedCover, item.Name, RenderedSceneFiles.Attach(source, savedCover))
            with { TemporaryWorkshopCover = type == WorkshopProjectType.Web && mode == WallpaperMediaMode.Auto };
        var project = ReadWorkshopProject(source.WorkshopRoot, source.WorkshopId);
        if (project.CoverPath is not { } coverPath)
          throw new WallpaperItemException("此工坊项目没有可用的静态封面。");
        if (!forApply)
        {
          var file = new FileInfo(coverPath);
          return new WallpaperItem(file.FullName, item.Name, file.Extension, WallpaperKind.Image, file.Length, file.LastWriteTime);
        }
        var frame = SaveFrame(ReadCover(coverPath, cancellation), cancellation);
        return RenderedSceneFiles.AsWallpaper(frame, item.Name, RenderedSceneFiles.Attach(source, frame))
          with { TemporaryWorkshopCover = type == WorkshopProjectType.Web && mode == WallpaperMediaMode.Auto };
      }
      if (item.Kind == WallpaperKind.Video) return ResolveVideo(item, mode, cancellation);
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
        throw new WallpaperItemException("动态视频尚未生成。请打开 Wallpaper Engine 并在设置中启用视频生成。");
      WallpaperRenderedScene? still = null;
      if (RenderedSceneFiles.HasReference(reference))
      {
        try { still = RenderedSceneFiles.Read(reference, cancellation); }
        catch (Exception error) when (WallpaperStill.Unavailable(error) && WorkshopMediaFiles.HasVideo(reference))
        { /* A damaged PNG must not hide a separately verified recording. */ }
      }
      still ??= _sceneRenderer.TryReadCached(item.Path, requireCurrentSource: File.Exists(item.Path), token: cancellation);
      if (mode == WallpaperMediaMode.Still)
        still = RecoverStill(still, reference, item.Path, cancellation);
      if (still is null && forApply && File.Exists(item.Path) && _sceneRenderer.IsEngineRunning())
      {
        try { still = _sceneRenderer.RenderAsync(item.Path, cancellation).GetAwaiter().GetResult(); }
        catch (WallpaperEngineNotRunningException) { /* WE closed between checking and rendering. */ }
      }
      if (still is not null)
        return RenderedSceneFiles.AsWallpaper(still, item.Name, RenderedSceneFiles.Attach(reference, still));
      if (!forApply) return item;
      if ((mode == WallpaperMediaMode.Still || (mode == WallpaperMediaMode.Auto && AllowTemporarySceneCover)) &&
          File.Exists(item.Path) && WallpaperEngineReferenceCatalog.FindScenePreviewPath(item.Path) is { } cover)
      {
        SettingsStore.EnsureNoReparsePoints(item.Path);
        var frame = WallpaperItemException.Read(() => ReadCover(cover, cancellation));
        if (WallpaperStill.Blank(frame))
          throw new WallpaperItemException("临时封面为空白，请等待场景生成后再应用。");
        still = SaveFrame(frame, cancellation);
        return RenderedSceneFiles.AsWallpaper(still, item.Name, RenderedSceneFiles.Attach(reference, still))
          with { TemporaryWorkshopCover = true };
      }
      throw new WallpaperItemException("完整场景尚未生成。打开 Wallpaper Engine 后会自动渲染，也可选择静态图片临时使用工坊封面。");
    }, cancellation), token);

  private WallpaperItem ResolveVideo(WallpaperItem item, WallpaperMediaMode mode, CancellationToken token)
  {
    var reference = item.WallpaperEngineReference;
    WallpaperItem? ReadPoster()
    {
      try
      {
        if (reference is not null && WorkshopProjectedCover.ReadSavedCover(reference, _nativeDataRoot, token) is { } poster &&
            !WallpaperStill.Blank(poster, token)) return RenderedSceneFiles.AsWallpaper(poster, item.Name, reference);
      }
      catch (Exception error) when (WallpaperStill.Unavailable(error)) { }
      return null;
    }

    if (mode == WallpaperMediaMode.Still && ReadPoster() is { } saved) return saved;
    var movie = item;
    if (item.Source == WallpaperSource.WallpaperEngine && reference is not null &&
        (reference.RenderedVideoPath is not null || reference.RenderedVideoSha256 is not null))
    {
      // A recorded copy and its Workshop original must have identical bytes.
      // Never fall through to an unchecked path when the copy disappears.
      try
      {
        if (!WorkshopMediaFiles.HasVideo(reference)) throw new InvalidDataException("本地视频副本不可用。");
        movie = AsLocalMovie(WorkshopMediaFiles.ReadVideo(_nativeDataRoot, item.Kind, reference, token), item.Name);
      }
      catch (Exception error) when (WallpaperStill.Unavailable(error) || error is ArgumentException)
      {
        token.ThrowIfCancellationRequested();
        try { movie = item with { OriginalStream = WorkshopOriginalStream.BindPreserved(item, IsTrustedVideoWorkshop, token) }; }
        catch (Exception sourceError) when (WallpaperStill.Unavailable(sourceError) ||
          sourceError is ArgumentException or System.Text.Json.JsonException or InvalidOperationException)
        {
          token.ThrowIfCancellationRequested();
          if (mode == WallpaperMediaMode.Auto && ReadPoster() is { } cover) return cover;
          throw new WallpaperVideoException("视频副本不可用，工坊原件也未通过校验。请检查下载或重新导入。", sourceError);
        }
      }
    }
    else if (WorkshopOriginalStream.IsLargeVideo(item))
      movie = item with { OriginalStream = WorkshopOriginalStream.Bind(item, IsTrustedVideoWorkshop) };
    if (mode != WallpaperMediaMode.Still) return movie;
    var frame = ReadVideoFrame(movie.Path, token, movie.OriginalStream);
    return RenderedSceneFiles.AsWallpaper(frame, item.Name, RenderedSceneFiles.Attach(reference ?? new(), frame));
  }

  private static WallpaperItem AsLocalMovie(string path, string name)
  {
    var file = new FileInfo(path);
    return new(file.FullName, name, file.Extension.ToUpperInvariant(), WallpaperKind.Video, file.Length, file.LastWriteTime);
  }

  // A recording may be letterboxed or resized. Use it as a fallback for this
  // selection only. Never replace the scene manifest or its original canvas.
  private WallpaperRenderedScene? RecoverStill(WallpaperRenderedScene? saved, WallpaperEngineReference reference,
    string? scenePath, CancellationToken token)
  {
    var hasVideo = WorkshopMediaFiles.HasVideo(reference);
    if (!hasVideo && scenePath == null) return saved;
    if (saved is not null)
    {
      try { if (!WallpaperStill.Blank(saved, token)) return saved; }
      catch (Exception error) when (WallpaperStill.Unavailable(error)) { saved = null; }
    }
    try
    {
      var path = hasVideo ? WorkshopMediaFiles.ReadVideo(_nativeDataRoot, WallpaperKind.Scene, reference, token)
        : ExistingSceneMovies(scenePath!, 10, token).FirstOrDefault()?.Path;
      if (path == null) return saved;
      var replacement = ReadVideoFrame(path, token);
      return saved is not null && WallpaperStill.Blank(replacement, token) ? saved : replacement;
    }
    catch (Exception error) when (WallpaperStill.Unavailable(error)) { return saved; }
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
    using var lease = original?.OpenRead(token) ?? new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (!WorkshopMediaFiles.IsMovie(path) || lease.Length < 12 || (original is null && lease.Length > WallpaperVideoEncoder.MaximumBytes))
      throw new InvalidDataException("原视频大小或格式超过当前播放器限制。");
    if (_videoFrames.TryGetValue(path, out var previous) && previous.Length == lease.Length &&
        previous.Modified == file.LastWriteTimeUtc.Ticks && File.Exists(previous.Image.Path))
    {
      try { RenderedSceneFiles.Validate(previous.Image, token); return previous.Image; }
      catch (Exception error) when (WallpaperStill.Unavailable(error)) { _videoFrames.Remove(path); }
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
    // Animated covers can start with a blank canvas. Only take full frames,
    // never a partial GIF update positioned relative to an earlier frame.
    if (decoder is GifBitmapDecoder && WallpaperStill.Blank(first, token))
      foreach (var next in decoder.Frames.Skip(1).Take(12))
        if (next.PixelWidth == first.PixelWidth && next.PixelHeight == first.PixelHeight && !WallpaperStill.Blank(next, token))
        { first = next; break; }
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
