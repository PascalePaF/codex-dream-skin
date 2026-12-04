using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal enum WallpaperImportPreviewKind { Unavailable, WorkshopCover, VideoThumbnail, FullScene, VideoFrame, OriginalImage }
internal sealed record WallpaperImportPreviewResult(BitmapSource? Bitmap, WallpaperImportPreviewKind Kind)
{
  internal bool IsComplete => Bitmap is not null && Kind is WallpaperImportPreviewKind.FullScene or
    WallpaperImportPreviewKind.VideoFrame or WallpaperImportPreviewKind.OriginalImage;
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
    if (WorkshopProjectedCover.IsProject(item)) return await Task.Run(() => LoadFallback(item, cancellation), cancellation).ConfigureAwait(false);
    if (await TryFullAsync(item, cancellation, fullPreview).ConfigureAwait(false) is { } full) return full;
    return await Task.Run(() => LoadFallback(item, cancellation), cancellation).ConfigureAwait(false);
  }

  internal static async Task<WallpaperImportPreviewResult?> TryFullAsync(WallpaperEngineItem item, CancellationToken cancellation,
    Func<WallpaperEngineItem, CancellationToken, Task<WallpaperImportPreviewResult?>>? fullPreview)
  {
    cancellation.ThrowIfCancellationRequested();
    if (fullPreview is null || WorkshopProjectedCover.IsProject(item)) return null;
    try
    {
      var result = await fullPreview(item, cancellation).ConfigureAwait(false);
      cancellation.ThrowIfCancellationRequested();
      if (result is not { IsComplete: true, Bitmap.IsFrozen: true }) return null;
      return (item.Kind, result.Kind) switch
      {
        (WallpaperKind.Scene, WallpaperImportPreviewKind.FullScene) => result,
        (WallpaperKind.Video, WallpaperImportPreviewKind.VideoFrame) => result,
        (WallpaperKind.Image, WallpaperImportPreviewKind.OriginalImage) => result,
        _ => null,
      };
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
      ArgumentException or InvalidOperationException or System.Runtime.InteropServices.ExternalException or NotSupportedException)
    { return null; }
  }

  internal static Task<WallpaperImportPreviewResult> LoadRenderedSceneAsync(WallpaperRenderedScene scene, CancellationToken cancellation) =>
    Task.Run(() =>
    {
      SettingsStore.EnsureNoReparsePoints(scene.Path);
      // Hold one read lease across validation and decode so the file cannot be
      // replaced between its verified hash and the pixels displayed below.
      using var input = new FileStream(scene.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
      RenderedSceneFiles.Validate(scene, cancellation);
      var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
      // Set only one decode dimension: setting both would distort a non-square
      // canvas. The source remains the original immutable PNG, even above 32 MiB.
      if (scene.PixelWidth >= scene.PixelHeight) bitmap.DecodePixelWidth = Math.Min(512, scene.PixelWidth);
      else bitmap.DecodePixelHeight = Math.Min(512, scene.PixelHeight);
      bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
      cancellation.ThrowIfCancellationRequested();
      return new WallpaperImportPreviewResult(bitmap, WallpaperImportPreviewKind.FullScene);
    }, cancellation);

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
            project.CoverPath is { } cover && TryDecode(cover, cancellation) is { } bitmap)
          return new(bitmap, WallpaperImportPreviewKind.WorkshopCover);
        return new(null, WallpaperImportPreviewKind.Unavailable);
      }
      if (WorkshopOriginalStream.IsLargeVideo(item)) WorkshopOriginalStream.Validate(item);
      // A video asks its original media before its Workshop cover. Explorer
      // may still provide a cropped/padded cached thumbnail, so do not call
      // that a complete original frame. A real frame provider can supersede it.
      if (item.Kind != WallpaperKind.Scene && TryDecode(item.MediaPath, cancellation) is { } original)
        return new(original, item.Kind == WallpaperKind.Video ? WallpaperImportPreviewKind.VideoThumbnail : WallpaperImportPreviewKind.OriginalImage);
      cancellation.ThrowIfCancellationRequested();
      var preview = FindProjectPreview(item);
      if (preview is not null && TryDecode(preview, cancellation) is { } image)
        return new(image, WallpaperImportPreviewKind.WorkshopCover);
      return new(null, WallpaperImportPreviewKind.Unavailable);
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
      ArgumentException or System.Runtime.InteropServices.ExternalException or NotSupportedException or System.Text.Json.JsonException)
    { return new(null, WallpaperImportPreviewKind.Unavailable); }
  }
  private static BitmapSource? TryDecode(string path, CancellationToken cancellation)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    if (!File.Exists(path)) return null;
    // Image decoders have their own limits; avoid reading unusually large
    // identification images into the import UI at all.
    if (WallpaperCatalog.GetKind(path) != WallpaperKind.Video && new FileInfo(path).Length is < 1 or > 32 * 1024 * 1024) return null;
    cancellation.ThrowIfCancellationRequested();
    using var image = ShellThumbnail.Get(path, 512, 512);
    cancellation.ThrowIfCancellationRequested();
    if (image is null) return null;
    using var stream = new MemoryStream();
    image.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
    stream.Position = 0;
    var bitmap = new BitmapImage();
    bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream;
    bitmap.EndInit(); bitmap.Freeze();
    cancellation.ThrowIfCancellationRequested();
    return bitmap;
  }
}
