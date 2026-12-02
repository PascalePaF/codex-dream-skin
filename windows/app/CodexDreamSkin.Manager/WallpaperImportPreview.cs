using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// Identification thumbnails only. This never changes the selected media path
// and does not claim that a Scene project's preview is its rendered wallpaper.
internal static class WallpaperImportPreview
{
  private static readonly string[] PreviewExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".gif" };
  internal static Task<BitmapSource?> LoadAsync(WallpaperEngineItem item, CancellationToken cancellation) =>
    Task.Run(() => Load(item, cancellation), cancellation);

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
  private static BitmapSource? Load(WallpaperEngineItem item, CancellationToken cancellation)
  {
    cancellation.ThrowIfCancellationRequested();
    try
    {
      var preview = FindProjectPreview(item);
      if (preview is not null && TryDecode(preview, cancellation) is { } image) return image;
      cancellation.ThrowIfCancellationRequested();
      // Scenes may contain executables and arbitrary assets. Their preview is
      // the only image this selector opens; videos fall back to ShellThumbnail.
      return item.Kind == WallpaperKind.Scene ? null : TryDecode(item.MediaPath, cancellation);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
      ArgumentException or System.Runtime.InteropServices.ExternalException or NotSupportedException)
    { return null; }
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
