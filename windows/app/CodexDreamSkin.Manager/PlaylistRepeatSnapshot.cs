namespace CodexDreamSkin.Manager;

// Cheap change detection only. Never open a new stream from this snapshot.
// The normal catalog, content and path checks own every actual application.
internal sealed record PlaylistRepeatSnapshot(
  PlaylistRepeatSnapshot.FileStamp? Source, PlaylistRepeatSnapshot.FileStamp? Cover,
  PlaylistRepeatSnapshot.FileStamp? Still, PlaylistRepeatSnapshot.FileStamp? Movie)
{
  internal sealed record FileStamp(string Path, long Length, DateTime CreatedUtc, DateTime ModifiedUtc);
  internal static readonly TimeSpan RecheckPeriod = TimeSpan.FromMinutes(15);

  internal static PlaylistRepeatSnapshot? Read(WallpaperItem item)
  {
    try
    {
      var reference = item.WallpaperEngineReference;
      var source = ReadFile(item.Path);
      var cover = ReadFile(item.ProjectCoverPath);
      var still = RenderedSceneFiles.HasReference(reference) ? ReadFile(reference!.RenderedImagePath) : null;
      var movie = WorkshopMediaFiles.HasVideo(reference) ? ReadFile(reference!.RenderedVideoPath) : null;
      return source is null && cover is null && still is null && movie is null
        ? null : new(source, cover, still, movie);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    { return null; }
  }

  private static FileStamp? ReadFile(string? path)
  {
    if (string.IsNullOrEmpty(path)) return null;
    SettingsStore.EnsureNoReparsePoints(path);
    var file = new FileInfo(path);
    if (!file.Exists) return null;
    if ((file.Attributes & (FileAttributes.System | FileAttributes.Directory)) != 0)
      throw new IOException("播放文件属性已改变。");
    return new(path, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc);
  }
}
