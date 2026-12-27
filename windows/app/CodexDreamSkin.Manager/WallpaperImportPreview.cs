using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal enum WallpaperImportPreviewKind { Unavailable, WorkshopCover, VideoThumbnail, FullScene, VideoFrame, OriginalImage, RecordingFrame }
internal sealed record WallpaperImportPreviewResult(BitmapSource? Bitmap, WallpaperImportPreviewKind Kind, Size SourceSize = default)
{
  internal bool IsComplete => Bitmap is not null && Kind is WallpaperImportPreviewKind.FullScene or
    WallpaperImportPreviewKind.VideoFrame or WallpaperImportPreviewKind.OriginalImage or WallpaperImportPreviewKind.RecordingFrame;
}

// Previewing never renders a scene or changes the selected media path. Only a
// verified finished source can replace an explicitly identified Workshop cover.
internal static class WallpaperImportPreview
{
  private static readonly string[] PreviewExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".gif" };
  internal static async Task<BitmapSource?> LoadAsync(WallpaperEngineItem item, CancellationToken cancellation) =>
    (await LoadResultAsync(item, cancellation).ConfigureAwait(false)).Bitmap;

  internal static async Task<WallpaperImportPreviewResult> LoadResultAsync(WallpaperEngineItem item, CancellationToken cancellation,
    Func<WallpaperEngineItem, CancellationToken, Task<WallpaperImportPreviewResult?>>? fullPreview = null)
  {
    if (await TryFullAsync(item, cancellation, fullPreview).ConfigureAwait(false) is { } full) return full;
    return await Task.Run(() => LoadFallback(item, cancellation), cancellation).ConfigureAwait(false);
  }

  internal static async Task<WallpaperImportPreviewResult?> TryFullAsync(WallpaperEngineItem item, CancellationToken cancellation,
    Func<WallpaperEngineItem, CancellationToken, Task<WallpaperImportPreviewResult?>>? fullPreview)
  {
    cancellation.ThrowIfCancellationRequested();
    if (fullPreview is null || (WorkshopProjectedCover.IsProject(item) && item.ProjectType != WorkshopProjectType.Web)) return null;
    try
    {
      var result = await fullPreview(item, cancellation).ConfigureAwait(false);
      cancellation.ThrowIfCancellationRequested();
      if (result is not { IsComplete: true, Bitmap.IsFrozen: true } ||
          result.Bitmap.PixelWidth > WallpaperThumbnailCache.PixelLimit || result.Bitmap.PixelHeight > WallpaperThumbnailCache.PixelLimit) return null;
      if (WorkshopProjectedCover.IsProject(item))
        return result.Kind == WallpaperImportPreviewKind.RecordingFrame ? result : null;
      return (item.Kind, result.Kind) switch
      {
        (WallpaperKind.Scene, WallpaperImportPreviewKind.FullScene or WallpaperImportPreviewKind.RecordingFrame) => result,
        (WallpaperKind.Video, WallpaperImportPreviewKind.VideoFrame) => result,
        (WallpaperKind.Image, WallpaperImportPreviewKind.OriginalImage) => result,
        _ => null,
      };
    }
    catch (Exception exception) when (Unavailable(exception))
    { return null; }
  }

  internal static bool Unavailable(Exception error) => WallpaperStill.Unavailable(error) ||
    error is ArgumentException or InvalidOperationException or OverflowException or System.Text.Json.JsonException or
      System.Security.Cryptography.CryptographicException;

  internal static Task<WallpaperImportPreviewResult> LoadRenderedSceneAsync(WallpaperRenderedScene scene, CancellationToken cancellation) =>
    Task.Run(() => LoadRenderedScene(scene, cancellation), cancellation);

  internal static WallpaperImportPreviewResult LoadRenderedScene(WallpaperRenderedScene scene, CancellationToken cancellation)
  {
    cancellation.ThrowIfCancellationRequested();
    SettingsStore.EnsureNoReparsePoints(scene.Path);
    // Hold one read lease across validation and decode so the file cannot be
    // replaced between its verified hash and the pixels displayed below.
    using var input = new FileStream(scene.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
    RenderedSceneFiles.Validate(scene, cancellation);
    var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
    // Set only one decode dimension: setting both would distort a non-square
    // canvas. The source remains the original immutable PNG, even above 32 MiB.
    if (scene.PixelWidth >= scene.PixelHeight) bitmap.DecodePixelWidth = Math.Min(WallpaperThumbnailCache.PixelLimit, scene.PixelWidth);
    else bitmap.DecodePixelHeight = Math.Min(WallpaperThumbnailCache.PixelLimit, scene.PixelHeight);
    bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
    cancellation.ThrowIfCancellationRequested();
    return new(bitmap, WallpaperImportPreviewKind.FullScene, new(scene.PixelWidth, scene.PixelHeight));
  }

  internal static WallpaperImportPreviewResult? LoadVideoFrame(string path, WallpaperImportPreviewKind kind, CancellationToken token)
  {
    var frame = WallpaperVideoEncoder.ReadStillFrame(path, token);
    if (WallpaperStill.Blank(frame)) return null;
    token.ThrowIfCancellationRequested();
    var source = BitmapSource.Create(frame.Width, frame.Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null,
      frame.BgraPixels, frame.Stride);
    var scale = (double)WallpaperThumbnailCache.PixelLimit / Math.Max(frame.Width, frame.Height);
    if (scale < 1)
    {
      // Detach the small result. A TransformedBitmap alone retains the entire
      // decoded video frame while the picker displays up to 60 cards.
      var small = new TransformedBitmap(source, new System.Windows.Media.ScaleTransform(scale, scale));
      var stride = checked(small.PixelWidth * 4);
      var pixels = new byte[checked(stride * small.PixelHeight)];
      small.CopyPixels(pixels, stride, 0);
      source = BitmapSource.Create(small.PixelWidth, small.PixelHeight, 96, 96, small.Format, null, pixels, stride);
    }
    source.Freeze(); token.ThrowIfCancellationRequested();
    return new(source, kind, new(frame.Width, frame.Height));
  }

  internal static string? FindProjectPreview(WallpaperEngineItem item)
  {
    var directory = Path.GetFullPath(item.ProjectDirectory);
    SettingsStore.EnsureNoReparsePoints(directory);
    if (!Directory.Exists(directory)) return null;
    // Fixed names avoid enumerating or decoding arbitrary project contents.
    foreach (var extension in PreviewExtensions)
    {
      var path = Path.Combine(directory, "preview" + extension);
      SettingsStore.EnsureNoReparsePoints(path);
      if (File.Exists(path)) return path;
    }
    return null;
  }
  private static WallpaperImportPreviewResult LoadFallback(WallpaperEngineItem item, CancellationToken cancellation)
  {
    cancellation.ThrowIfCancellationRequested();
    try
    {
      if (WorkshopProjectedCover.IsProject(item))
      {
        if (WorkshopProjectedCover.TryRead(item.WorkshopRoot, item.WorkshopId, out var project) &&
            project.Item.ProjectType == item.ProjectType && project.CoverPath is { } cover)
          return DecodeImage(cover, WallpaperImportPreviewKind.WorkshopCover, cancellation);
        return new(null, WallpaperImportPreviewKind.Unavailable);
      }
      try
      {
        if (item.Kind == WallpaperKind.Image)
          return DecodeImage(item.MediaPath, WallpaperImportPreviewKind.OriginalImage, cancellation);
        if (item.Kind == WallpaperKind.Video)
        {
          // Explorer's thumbnail can be padded or cropped. Its pixel size says
          // nothing about the movie, even if the local container is valid.
          using var input = WorkshopOriginalStream.OpenPreview(item, cancellation);
          var image = ShellThumbnail.GetSource(item.MediaPath, WallpaperThumbnailCache.PixelLimit, WallpaperThumbnailCache.PixelLimit);
          cancellation.ThrowIfCancellationRequested();
          if (image is not null && !WallpaperStill.Blank(image, cancellation)) return new(image, WallpaperImportPreviewKind.VideoThumbnail);
        }
      }
      catch (Exception error) when (Unavailable(error)) { /* A separate cover can still be used. */ }
      cancellation.ThrowIfCancellationRequested();
      var preview = FindProjectPreview(item);
      if (preview is not null) return DecodeImage(preview, WallpaperImportPreviewKind.WorkshopCover, cancellation);
      return new(null, WallpaperImportPreviewKind.Unavailable);
    }
    catch (Exception exception) when (Unavailable(exception))
    { return new(null, WallpaperImportPreviewKind.Unavailable); }
  }
  private static WallpaperImportPreviewResult DecodeImage(string path, WallpaperImportPreviewKind kind, CancellationToken cancellation)
  {
    cancellation.ThrowIfCancellationRequested();
    SettingsStore.EnsureNoReparsePoints(path);
    using var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (lease.Length is < 1 or > WorkshopProjectedCover.MaximumCover) throw new InvalidDataException("预览图片大小无效。");
    var image = WallpaperImageSource.Read(path, new Size(WallpaperThumbnailCache.PixelLimit, WallpaperThumbnailCache.PixelLimit), token: cancellation);
    cancellation.ThrowIfCancellationRequested();
    return new(image.Pixels, kind, image.OriginalSize);
  }
}
