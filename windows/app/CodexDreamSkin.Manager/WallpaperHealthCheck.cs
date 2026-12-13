using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using static CodexDreamSkin.Manager.WallpaperHealthMedia;

namespace CodexDreamSkin.Manager;

// This is a read-only inventory, not the library's resolve-and-prune path.
// Keep stale references, validate both artifacts independently and never
// render, request a thumbnail, open a project or repair settings in a scan.
internal sealed class WallpaperHealthCheck(string cache, AppSettings settings, CancellationToken token)
{
  private static readonly StringComparer Keys = StringComparer.OrdinalIgnoreCase;
  private readonly HashSet<string> _roots = new(Keys);
  private readonly Dictionary<string, WallpaperHealthMedia> _verified = new(Keys);
  private readonly WallpaperSceneRenderer _manifests = new(Path.Combine(cache, "scene-renders"), () => false);
  private sealed record Entry(string Key, string Name, WallpaperEngineReference? Workshop = null, bool Detached = false);

  internal async Task<WallpaperHealthReport> ScanAsync(
    Func<string, string?, CancellationToken, Task<IReadOnlyList<WallpaperItem>>> loadAll,
    Func<IReadOnlyCollection<string>> workshopRoots, IProgress<WallpaperHealthProgress> progress)
  {
    token.ThrowIfCancellationRequested();
    progress.Report(new(0, 0, "正在读取壁纸库和分组"));
    var excluded = settings.ExcludedWallpaperKeys.ToHashSet(Keys);
    var entries = new Dictionary<string, Entry>(Keys);
    var warnings = new List<string>();
    try
    {
      var root = WallpaperHealthStorage.Local(settings.LibraryPath);
      if (!Directory.Exists(root)) warnings.Add("壁纸库目录未找到，已检查保存的记录。");
      else
      {
        var library = await loadAll(root, null, token).ConfigureAwait(false);
        if (library.Count >= WallpaperLibraryState.MaximumItems) warnings.Add("目录已达到单库检查上限，请分库检查。");
        foreach (var item in library)
          if (!excluded.Contains(item.Path)) entries[item.Path] = new(item.Path, item.Name);
      }
    }
    catch (Exception error) when (Recoverable(error)) { warnings.Add("壁纸库目录无法读取，已检查保存的记录。"); }

    foreach (var path in settings.LocalWallpaperPaths)
      if (!excluded.Contains(path)) entries[path] = new(path, settings.LocalWallpaperNames.GetValueOrDefault(path) ?? "");
    var invalid = new List<Entry>();
    if (settings.WallpaperEngineImports.Count != 0)
    {
      try { _roots.UnionWith(workshopRoots().Select(Path.TrimEndingDirectorySeparator)); }
      catch (Exception error) when (Recoverable(error)) { warnings.Add("无法确认工坊目录，已独立核对本地成品。"); }
    }
    foreach (var reference in settings.WallpaperEngineImports)
    {
      if (!WallpaperLibraryState.TryKeyForReference(reference, out var key))
      { invalid.Add(new("", reference.Name, reference)); continue; }
      if (!excluded.Contains(key)) entries[key] = new(key, reference.Name, reference);
    }

    var groups = new Dictionary<string, List<string>>(Keys);
    void Membership(string key, string group)
    {
      if (excluded.Contains(key)) return;
      if (!groups.TryGetValue(key, out var names)) groups.Add(key, names = []);
      names.Add(group);
      entries.TryAdd(key, new(key, "", Detached: true));
    }
    foreach (var group in settings.LibraryGroups)
      foreach (var key in group.WallpaperKeys) Membership(key, group.Name);
    var favorites = settings.BuiltInGroupNames.GetValueOrDefault(WallpaperLibraryState.FavoritesGroupId) ?? "收藏";
    var ungrouped = settings.BuiltInGroupNames.GetValueOrDefault(WallpaperLibraryState.UngroupedGroupId) ?? "未分组";
    foreach (var key in settings.FavoriteWallpaperKeys) Membership(key, favorites);

    var total = entries.Count + invalid.Count;
    var rows = new List<WallpaperHealthRow>(total);
    var elapsed = Stopwatch.StartNew();
    foreach (var entry in entries.Values.Concat(invalid))
    {
      token.ThrowIfCancellationRequested();
      if (rows.Count == 0 || elapsed.ElapsedMilliseconds >= 100)
      { progress.Report(new(rows.Count, total, "正在检查来源与成品")); elapsed.Restart(); }
      var names = groups.GetValueOrDefault(entry.Key);
      var title = entry.Name.Trim();
      if (title.Length is < 1 or > 160 || title.Any(char.IsControl) || title.IndexOfAny(['\\', '/']) >= 0)
        title = Path.GetFileNameWithoutExtension(entry.Key);
      if (string.IsNullOrWhiteSpace(title)) title = "未知壁纸";
      var (origin, source, still, motion) = Check(entry);
      rows.Add(new(rows.Count + 1, title, names == null ? ungrouped : string.Join("、", names),
        names?.Count ?? 0, origin, source, still, motion));
    }
    token.ThrowIfCancellationRequested();
    progress.Report(new(total, total, "检查完成"));
    return new(rows, settings.LibraryGroups.Count, string.Join(" ", warnings));
  }

  private (string, WallpaperHealthMedia, WallpaperHealthMedia, WallpaperHealthMedia) Check(Entry entry)
  {
    var path = entry.Key;
    if (entry.Detached) return ("分组记录", new(WallpaperHealthMark.Missing, "未关联壁纸"), None, None);
    if (entry.Workshop is not { } work)
    {
      if (!WallpaperCatalog.IsSupported(path)) return ("本地", Invalid, None, None);
      var video = WorkshopMediaFiles.IsMovie(path);
      return (video ? "本地视频" : "本地图片", Probe(() => ReadSource(path, video, null)), None, None);
    }
    var project = Keys.Equals(work.RelativePath, WorkshopProjectedCover.Descriptor);
    var scene = Keys.Equals(work.RelativePath, "scene.pkg");
    var movie = WorkshopMediaFiles.IsMovie(work.RelativePath);
    var kind = movie ? WallpaperKind.Video : WallpaperKind.Scene;
    var type = work.ProjectType;
    var source = Probe(() =>
    {
      if (path.Length == 0 || (!movie && !scene && !project)) return Invalid;
      var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(work.WorkshopRoot));
      if (!root.EndsWith(@"\steamapps\workshop\content\431960", StringComparison.OrdinalIgnoreCase)) return Invalid;
      if (!_roots.Contains(root))
      {
        // A removed Steam library must not hide a verified local artifact.
        _ = File.GetAttributes(WallpaperHealthStorage.Local(path));
        return new(WallpaperHealthMark.Unknown, "工坊未连接");
      }
      if (movie) return ReadSource(path, true, work);
      using var lease = WallpaperHealthStorage.Open(path);
      if (lease.Length == 0) return Invalid;
      if (scene)
      {
        var canvas = WallpaperSceneArchive.ReadCanvas(path, token);
        return Sample(false, canvas.PixelWidth, canvas.PixelHeight);
      }
      if (!WorkshopProjectedCover.TryRead(root, work.WorkshopId, out var cover)) return Invalid;
      type = cover.Item.ProjectType;
      return cover.CoverPath == null ? new(WallpaperHealthMark.Missing, "缺少封面") :
        ReadSource(cover.CoverPath, false, null);
    });
    var origin = scene ? "工坊场景" : movie ? "工坊视频" : type switch
    {
      WorkshopProjectType.Application => "工坊程序封面",
      WorkshopProjectType.Web => "工坊网页",
      _ => "工坊记录",
    };
    var still = work.RenderedImagePath != null || work.RenderedImageSha256 != null
      ? Probe(() => ReadArtifact(work.RenderedImagePath, work.RenderedImageSha256, WallpaperKind.Image, work.RenderedWidth, work.RenderedHeight))
      : scene ? Pending : None;
    var expectMovie = settings.AutoGenerateEnabled && settings.AutoGenerateVideo &&
      (scene || (type == WorkshopProjectType.Web && settings.RecordWebWallpapers));
    var motion = work.RenderedVideoPath != null || work.RenderedVideoSha256 != null
      ? Probe(() => ReadArtifact(work.RenderedVideoPath, work.RenderedVideoSha256, kind))
      : expectMovie ? Pending : None;
    // Checked scene manifests can predate the library link. Never search by
    // file name, thumbnail similarity or by the most recent cache entry.
    if (scene && path.Length != 0 && source.Mark is WallpaperHealthMark.Ready or WallpaperHealthMark.Missing)
    {
      if (still == Pending && _manifests.TryReadCached(path, source != Missing, token: token) is { } image)
        still = Probe(() => ReadArtifact(image.Path, image.Sha256, WallpaperKind.Image, image.PixelWidth, image.PixelHeight));
      if (motion == Pending || motion == None)
        foreach (var seconds in new[] { settings.AutoGenerateVideoSeconds, 10, 5, 15, 30 }.Distinct())
          if (_manifests.TryReadCachedVideo(path, seconds, source != Missing, token: token) is { } clip)
          { motion = Probe(() => ReadArtifact(clip.Path, clip.Sha256, WallpaperKind.Scene)); break; }
    }
    return (origin, source, still, motion);
  }

  private WallpaperHealthMedia ReadSource(string path, bool video, WallpaperEngineReference? workshop)
  {
    using var input = WallpaperHealthStorage.Open(path);
    if (input.Length < 12) return Invalid;
    if (!video && input.Length > RenderedSceneFiles.MaximumBytes) return new(WallpaperHealthMark.Unknown, "超过图片上限");
    if (video && input.Length > WallpaperVideoEncoder.MaximumBytes)
    {
      if (workshop == null || input.Length > WorkshopOriginalStream.MaximumBytes) return new(WallpaperHealthMark.Unknown, "超过播放上限");
      if (!WorkshopOriginalStream.TryDescribe(workshop.WorkshopRoot, workshop.WorkshopId, out var item) ||
          !Keys.Equals(path, item.MediaPath)) return Invalid;
    }
    return Decode(input, video);
  }

  private WallpaperHealthMedia ReadArtifact(string? path, string? hash, WallpaperKind kind, int width = 0, int height = 0)
  {
    var image = kind == WallpaperKind.Image;
    if (path == null || hash == null || !IsOwned(cache, path, hash, kind) ||
        (image && !RenderedSceneFiles.ValidMetadata(path, hash, width, height))) return Invalid;
    var key = $"{width}x{height} {path}";
    if (_verified.TryGetValue(key, out var cached)) return cached;
    using var lease = WallpaperHealthStorage.Open(path);
    if (image) RenderedSceneFiles.Validate(new(path, width, height, hash), token);
    else WorkshopMediaFiles.ReadVideo(cache, kind, new() { RenderedVideoPath = path, RenderedVideoSha256 = hash }, token);
    var media = Decode(lease, !image);
    if (media.Mark is WallpaperHealthMark.Ready or WallpaperHealthMark.Blank)
      _verified[key] = media = media with { File = new(path, hash, lease.Length, kind) };
    return media;
  }

  internal static bool IsOwned(string cache, string path, string hash, WallpaperKind kind)
  {
    if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)) return false;
    var ext = Path.GetExtension(path).ToLowerInvariant();
    if (kind switch { WallpaperKind.Image => ext != ".png", WallpaperKind.Scene => ext != ".mp4", _ => ext is not (".mp4" or ".webm") }) return false;
    return Keys.Equals(path, Path.Combine(cache, kind == WallpaperKind.Video ? "source-videos" : "scene-renders", hash + ext));
  }

  private WallpaperHealthMedia Decode(FileStream input, bool video)
  {
    Span<byte> head = stackalloc byte[12];
    input.ReadExactly(head);
    var valid = Path.GetExtension(input.Name).ToLowerInvariant() switch
    {
      ".mp4" => head[4..8].SequenceEqual("ftyp"u8),
      ".webm" => head[..4].SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }),
      ".png" => head[0] == 0x89 && head[1..8].SequenceEqual("PNG\r\n\u001a\n"u8),
      ".jpg" or ".jpeg" => head[0] == 0xff && head[1] == 0xd8 && head[2] == 0xff,
      ".webp" => head[..4].SequenceEqual("RIFF"u8) && head[8..].SequenceEqual("WEBP"u8),
      ".gif" => head[..3].SequenceEqual("GIF"u8),
      _ => false
    };
    if (!valid) return Invalid;
    token.ThrowIfCancellationRequested();
    if (video)
    {
      var frame = WallpaperVideoEncoder.ReadStillFrame(input.Name, token);
      return Sample(WallpaperStill.Blank(frame), frame.Width, frame.Height);
    }
    var image = WallpaperImageSource.Read(input.Name, new Size(480, 480));
    var blank = WallpaperStill.Blank(image.Pixels, token);
    if (blank && (image.OriginalSize.Width > 480 || image.OriginalSize.Height > 480))
    {
      // A downscaled star or small highlight may have vanished. Recheck the
      // native pixels in strips before flagging a perfectly usable image.
      input.Position = 0;
      var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(input,
        System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat, System.Windows.Media.Imaging.BitmapCacheOption.OnDemand);
      blank = WallpaperStill.Blank(decoder.Frames[0], token);
    }
    return Sample(blank, image.OriginalSize.Width, image.OriginalSize.Height);
  }

  private static bool Recoverable(Exception error) => WallpaperStill.Unavailable(error) || error is
    InvalidOperationException or ArgumentException or CryptographicException or JsonException or OverflowException;
  private static WallpaperHealthMedia Probe(Func<WallpaperHealthMedia> read)
  {
    try { return read(); }
    catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return Missing; }
    catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException or OverflowException or
      EndOfStreamException or FileFormatException) { return Invalid; }
    catch (Exception error) when (Recoverable(error)) { return Unknown; }
  }
}
