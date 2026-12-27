namespace CodexDreamSkin.Manager;

internal sealed partial class DreamSkinService
{
  // Share the preparation gate with recording and cleanup. No temporary PNG,
  // proxy, reference or other on-disk output is needed to preview a movie.
  internal Task<WallpaperImportPreviewResult?> ReadImportPreviewAsync(WallpaperEngineItem item, int seconds, CancellationToken token) =>
    TrackPreparation(cancellation => Task.Run(() =>
    {
      cancellation.ThrowIfCancellationRequested();
      if (item.Kind == WallpaperKind.Video)
      {
        if (!IsTrustedVideoWorkshop(item.WorkshopRoot)) return null;
        using var input = WorkshopOriginalStream.OpenPreview(item, cancellation);
        return WallpaperImportPreview.LoadVideoFrame(item.MediaPath, WallpaperImportPreviewKind.VideoFrame, cancellation);
      }
      return _sceneRenderer.ReadImportPreview(item, seconds, cancellation);
    }, cancellation), token);
}

internal sealed partial class WallpaperSceneRenderer
{
  // Read only the renderer's source-specific manifests. Looking up a preview
  // must never start the engine, load project code or search embedded assets.
  internal WallpaperImportPreviewResult? ReadImportPreview(WallpaperEngineItem item, int preferredSeconds, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    var web = WorkshopProjectedCover.IsProject(item) && item.ProjectType == WorkshopProjectType.Web;
    if (!web && item.Kind != WallpaperKind.Scene) return null;
    var entry = web ? WorkshopProjectedCover.Descriptor : "scene.pkg";
    var path = ValidateWorkshopPath(item.MediaPath, entry);
    if (!item.WorkshopId.Equals(Path.GetFileName(item.ProjectDirectory), StringComparison.Ordinal) ||
        !item.RelativePath.Equals(entry, StringComparison.OrdinalIgnoreCase) ||
        !Path.GetDirectoryName(path)!.Equals(item.ProjectDirectory, StringComparison.OrdinalIgnoreCase) ||
        !item.ProjectDirectory.Equals(Path.Combine(item.WorkshopRoot, item.WorkshopId), StringComparison.OrdinalIgnoreCase)) return null;

    // Defer hashing the project until a matching manifest exists and share
    // that one source lease across the PNG and all candidate clip lengths.
    using var source = new ImportSource(web, path, token);
    if (!web)
    {
      try
      {
        if (ReadManifest(path) is { } still && source.Matches(still))
        {
          var scene = new WallpaperRenderedScene(Path.Combine(_cacheRoot, still.ImageSha256 + ".png"),
            still.Width, still.Height, still.ImageSha256);
          var preview = WallpaperImportPreview.LoadRenderedScene(scene, token);
          if (!WallpaperStill.Blank(preview.Bitmap!, token)) return preview;
        }
      }
      catch (Exception error) when (WallpaperImportPreview.Unavailable(error)) { /* A recording may still be valid. */ }
    }

    foreach (var seconds in new[] { preferredSeconds, 10, 5, 15, 30 }.Distinct())
    {
      token.ThrowIfCancellationRequested();
      try
      {
        if (ReadVideoManifest(path, seconds) is not { } manifest || !source.Matches(manifest)) continue;
        var movie = new WallpaperRenderedVideo(Path.Combine(_cacheRoot, manifest.VideoSha256 + ".mp4"),
          manifest.Width, manifest.Height, seconds, manifest.Fps, manifest.VideoSha256);
        SettingsStore.EnsureNoReparsePoints(movie.Path);
        using var lease = new FileStream(movie.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (lease.Length is < 16 or > WallpaperVideoEncoder.MaximumBytes) continue;
        WorkshopOriginalStream.CheckContainer(lease, ".mp4");
        WallpaperVideoEncoder.Validate(movie, token);
        if (WallpaperImportPreview.LoadVideoFrame(movie.Path, WallpaperImportPreviewKind.RecordingFrame, token) is { } frame)
          return frame;
      }
      catch (Exception error) when (WallpaperImportPreview.Unavailable(error)) { /* Check the next supported length. */ }
    }
    return null;
  }

  private sealed class ImportSource(bool web, string path, CancellationToken token) : IDisposable
  {
    private readonly Lazy<WebInput> _web = new(() => WebInput.Open(path, token));
    private readonly Lazy<SceneInput> _scene = new(() => SceneInput.Open(path, token));
    internal bool Matches(CacheManifest manifest) => !web && manifest.Matches(_scene.Value, null);
    internal bool Matches(VideoCacheManifest manifest) => web
      ? manifest.SourceWidth == WebWidth && manifest.SourceHeight == WebHeight &&
        manifest.ProjectSha256 == _web.Value.DescriptorHash && manifest.PackageSha256 == _web.Value.ContentHash
      : manifest.Matches(_scene.Value, null);
    public void Dispose()
    {
      if (_web.IsValueCreated) _web.Value.Dispose();
      if (_scene.IsValueCreated) _scene.Value.Dispose();
    }
  }
}
