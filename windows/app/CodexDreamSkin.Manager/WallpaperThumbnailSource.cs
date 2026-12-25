namespace CodexDreamSkin.Manager;

internal readonly record struct WallpaperThumbnailSource(string Path, long Length, DateTime LastWriteTimeUtc, string? ContentIdentity = null)
{
  internal WallpaperItem? Media { get; init; }
  internal string? MovieIdentity => Media?.WallpaperEngineReference?.RenderedVideoSha256;
  internal int DecodeLimit { get; init; } = WallpaperThumbnailCache.PixelLimit;
  internal static WallpaperThumbnailSource FromCatalog(WallpaperItem item)
  {
    // The scan has already collected length and timestamp for ordinary files.
    // The decoder still validates them before and after reading actual pixels.
    if (item.Source == WallpaperSource.Library && item.Kind != WallpaperKind.Scene &&
        item.ProjectType is null && item.WallpaperEngineReference is null)
      return new WallpaperThumbnailSource(item.Path, item.Length, item.LastWriteTime.ToUniversalTime())
        { Media = item.Kind == WallpaperKind.Video ? item : null };
    return Read(item);
  }
  public static WallpaperThumbnailSource Read(WallpaperItem item)
  {
    if (WorkshopProjectedCover.IsProject(item) && item.ProjectCoverPath is null) return new(item.Path, -1, default);
    var path = WallpaperEngineReferenceCatalog.GetPreviewPath(item);
    try
    {
      var file = new FileInfo(path);
      return file.Exists ? new WallpaperThumbnailSource(path, file.Length, file.LastWriteTimeUtc,
        string.Equals(path, item.WallpaperEngineReference?.RenderedImagePath, StringComparison.OrdinalIgnoreCase)
          ? item.WallpaperEngineReference?.RenderedImageSha256 : null)
        { Media = item.Kind == WallpaperKind.Video || item.WallpaperEngineReference?.RenderedVideoPath != null ? item : null }
        : new(path, -1, DateTime.MinValue);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    { return new(path, -1, DateTime.MinValue); }
  }

  public bool SameAs(WallpaperThumbnailSource other) =>
    string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase) &&
    Length == other.Length && LastWriteTimeUtc == other.LastWriteTimeUtc &&
    string.Equals(ContentIdentity, other.ContentIdentity, StringComparison.OrdinalIgnoreCase) &&
    string.Equals(MovieIdentity, other.MovieIdentity, StringComparison.OrdinalIgnoreCase);

  internal bool MatchesFile()
  {
    try { var file = new FileInfo(Path); return file.Exists && file.Length == Length && file.LastWriteTimeUtc == LastWriteTimeUtc; }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
  }
}
