using System.Buffers.Binary;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Direct access to a large original or the verified source of a lost/damaged
// managed copy. Neither needs to be copied to another theme or preview file.
internal sealed class WorkshopOriginalStream
{
  internal const long MaximumBytes = 8L * 1024 * 1024 * 1024;
  private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
  private static readonly string Suffix = Path.Combine("steamapps", "workshop", "content", "431960");
  private readonly WallpaperEngineItem _item;
  private readonly string? _preservedHash;
  private WorkshopOriginalStream(WallpaperEngineItem item, string? preservedHash = null) =>
    (_item, _preservedHash) = (item, preservedHash);
  internal string MediaPath => _item.MediaPath;
  internal static bool IsLargeVideo(WallpaperEngineItem item) => item.Kind == WallpaperKind.Video && item.Length > WallpaperOriginalVideoStore.MaximumBytes;
  internal static bool IsLargeVideo(WallpaperItem item) => item.Kind == WallpaperKind.Video &&
    item.Source == WallpaperSource.WallpaperEngine && item.Length > WallpaperOriginalVideoStore.MaximumBytes;

  internal static bool TryDescribe(string workshopRoot, string workshopId, out WallpaperEngineItem item)
  {
    item = null!;
    try { using var movie = ReadProject(workshopRoot, workshopId, out item); return true; }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
    { return false; }
  }

  internal static void Validate(WallpaperEngineItem item)
  {
    using var movie = ReadProject(item.WorkshopRoot, item.WorkshopId, out var actual);
    Match(item, actual);
  }
  // A picker can inspect the full frame of a small original without making
  // it eligible for direct streaming or replacing a preserved library copy.
  internal static FileStream OpenPreview(WallpaperEngineItem item, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    var movie = ReadProject(item.WorkshopRoot, item.WorkshopId, out var actual, token: token, preview: true);
    try { Match(item, actual); return movie; } catch { movie.Dispose(); throw; }
  }
  internal static WorkshopOriginalStream Bind(WallpaperEngineItem item, Func<string, bool> allowedRoot)
  {
    if (!IsLargeVideo(item) || !allowedRoot(item.WorkshopRoot)) throw new InvalidDataException("工坊原视频来自未登记的 Steam 库。");
    using var movie = ReadProject(item.WorkshopRoot, item.WorkshopId, out var actual);
    Match(item, actual);
    return new(actual);
  }

  internal static WorkshopOriginalStream Bind(WallpaperItem item, Func<string, bool> allowedRoot)
  {
    if (!IsLargeVideo(item))
      throw new InvalidDataException("大型原视频必须来自本机已登记的 Steam 工坊库。");
    return BindCard(item, allowedRoot, null, default);
  }

  internal static WorkshopOriginalStream BindPreserved(WallpaperItem item, Func<string, bool> allowedRoot, CancellationToken token)
  {
    if (item.WallpaperEngineReference?.RenderedVideoSha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit))
      throw new InvalidDataException("工坊原视频缺少有效的下载校验记录。");
    return BindCard(item, allowedRoot, hash, token);
  }

  private static WorkshopOriginalStream BindCard(WallpaperItem item, Func<string, bool> allowedRoot,
    string? preservedHash, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    if (item.Kind != WallpaperKind.Video || item.Source != WallpaperSource.WallpaperEngine ||
        item.WallpaperEngineReference is not { } reference || !allowedRoot(reference.WorkshopRoot))
      throw new InvalidDataException("工坊原视频必须来自本机已登记的 Steam 工坊库。");
    using var movie = ReadProject(reference.WorkshopRoot, reference.WorkshopId, out var actual, preservedHash, token);
    if (!Paths.Equals(item.Path, actual.MediaPath) || item.Length != actual.Length || !Paths.Equals(reference.RelativePath.Replace('/', '\\'), actual.RelativePath))
      throw new InvalidDataException("工坊原视频与下载记录不一致，请刷新后重试。");
    return new(actual, preservedHash);
  }

  internal static bool IsSteamRoot(string candidate) => !string.IsNullOrWhiteSpace(candidate) && WallpaperSceneRenderer.SteamLibraries()
    .Any(root => Paths.Equals(Path.TrimEndingDirectorySeparator(candidate), Path.Combine(root, Suffix)));

  // Hold the file against modification or replacement while a path-based
  // Windows decoder opens it. The caller owns the read lease, never the file.
  internal FileStream OpenRead(CancellationToken token = default)
  {
    token.ThrowIfCancellationRequested();
    var stream = ReadProject(_item.WorkshopRoot, _item.WorkshopId, out var actual, _preservedHash, token);
    try { Match(_item, actual); return stream; } catch { stream.Dispose(); throw; }
  }
  private static void Match(WallpaperEngineItem expected, WallpaperEngineItem actual)
  {
    if (expected.Kind != WallpaperKind.Video || !Paths.Equals(expected.ProjectDirectory, actual.ProjectDirectory) ||
        !Paths.Equals(expected.MediaPath, actual.MediaPath) || !Paths.Equals(expected.RelativePath.Replace('/', '\\'), actual.RelativePath) ||
        expected.Length != actual.Length) throw new InvalidDataException("工坊原视频已改变，请刷新后重试。");
  }
  private static FileStream ReadProject(string workshopRoot, string id, out WallpaperEngineItem item,
    string? preservedHash = null, CancellationToken token = default, bool preview = false)
  {
    item = null!;
    if (string.IsNullOrWhiteSpace(workshopRoot) || workshopRoot.Length > 4096 || !Path.IsPathFullyQualified(workshopRoot) ||
        workshopRoot.StartsWith(@"\\", StringComparison.Ordinal) || id is null || id.Length is < 1 or > 20 || !id.All(char.IsAsciiDigit))
      throw new InvalidDataException("大型工坊视频的来源无效。");
    var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workshopRoot));
    if (!Paths.Equals(Path.TrimEndingDirectorySeparator(workshopRoot), root) ||
        !root.EndsWith(Path.DirectorySeparatorChar + Suffix, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("大型原视频必须位于本机 Wallpaper Engine 工坊目录。");
    var directory = Path.Combine(root, id);
    var manifest = Path.Combine(directory, "project.json");
    SettingsStore.EnsureNoReparsePoints(manifest);
    using var metadata = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (metadata.Length is < 2 or > 2 * 1024 * 1024) throw new InvalidDataException("工坊项目说明大小无效。");
    var json = new byte[(int)metadata.Length]; metadata.ReadExactly(json);
    var skip = json.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
    using var document = JsonDocument.Parse(json.AsMemory(skip), new JsonDocumentOptions { MaxDepth = 64 });
    var project = document.RootElement;
    if (project.ValueKind != JsonValueKind.Object) throw new InvalidDataException("工坊项目说明无效。");
    string? type = null, declared = null, title = null;
    foreach (var field in project.EnumerateObject())
    {
      if (field.NameEquals("type") || field.NameEquals("file"))
      {
        if (field.Value.ValueKind != JsonValueKind.String || (field.NameEquals("type") ? type : declared) is not null)
          throw new InvalidDataException("工坊项目的媒体声明无效或重复。");
        if (field.NameEquals("type")) type = field.Value.GetString(); else declared = field.Value.GetString();
      }
      else if (field.NameEquals("title") && field.Value.ValueKind == JsonValueKind.String) title = field.Value.GetString()?.Trim();
    }
    if (!string.Equals(type, "video", StringComparison.OrdinalIgnoreCase) || declared is null || declared.Length is < 1 or > 1024 ||
        Path.IsPathRooted(declared) || !WorkshopMediaFiles.IsMovie(declared)) throw new InvalidDataException("项目未声明本地 MP4 或 WebM 原视频。");
    var parts = declared.Split('/', '\\');
    if (parts.Length > 32 || parts.Any(part => part.Length is < 1 or > 255 || part.EndsWith('.') || part.EndsWith(' ') ||
          part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsDevice(part)))
      throw new InvalidDataException("工坊原视频路径超出项目目录。");
    var relative = Path.Combine(parts);
    var path = Path.GetFullPath(Path.Combine(directory, relative));
    if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("工坊原视频路径超出项目目录。");
    SettingsStore.EnsureNoReparsePoints(path);
    var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    try
    {
      if (preservedHash is not null)
      {
        if (file.Length is < 12 or > WallpaperOriginalVideoStore.MaximumBytes)
          throw new InvalidDataException("工坊原视频不符合已保存副本的大小范围。");
        WorkshopMediaFiles.VerifyDigest(file, preservedHash, token);
        file.Position = 0;
      }
      else if (preview)
      {
        if (file.Length is < 12 or > MaximumBytes) throw new InvalidDataException("工坊预览视频的大小超出限制。");
      }
      else if (file.Length <= WallpaperOriginalVideoStore.MaximumBytes || file.Length > MaximumBytes)
        throw new InvalidDataException("工坊原视频的直接播放范围为 128 MiB 以上至 8 GiB。");
      CheckContainer(file, Path.GetExtension(path));
      file.Position = 0;
      var name = !string.IsNullOrWhiteSpace(title) && title.Length <= 120 && !title.Any(char.IsControl) ? title : Path.GetFileNameWithoutExtension(path);
      item = new(id, name, root, directory, relative, path, WallpaperKind.Video, file.Length);
      return file;
    }
    catch { file.Dispose(); throw; }
  }
  private static bool IsDevice(string part)
  {
    var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
    return stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
      (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
       "123456789¹²³".Contains(stem[3]));
  }
  internal static void CheckContainer(FileStream file, string extension)
  {
    Span<byte> header = stackalloc byte[12]; file.ReadExactly(header);
    if (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
    {
      var size = BinaryPrimitives.ReadUInt32BigEndian(header);
      if (size < 16 || size > 4096 || !header.Slice(4, 4).SequenceEqual("ftyp"u8))
        throw new InvalidDataException("工坊原文件没有有效的 MP4 文件头。");
      CheckLocalMp4References(file);
      return;
    }
    if (BinaryPrimitives.ReadUInt32BigEndian(header) != 0x1a45dfa3) throw new InvalidDataException("工坊原文件没有有效的 WebM 文件头。");
    file.Position = 4;
    var headerSize = ReadEbmlNumber(file, keepMarker: false);
    if (headerSize is < 7 or > 4096) throw new InvalidDataException("工坊 WebM 的头部大小无效。");
    var end = file.Position + headerSize;
    while (file.Position < end)
    {
      var id = ReadEbmlNumber(file, keepMarker: true);
      var size = ReadEbmlNumber(file, keepMarker: false);
      if (size < 0 || size > end - file.Position) break;
      if (id == 0x4282 && size == 4)
      {
        Span<byte> type = header[..4]; file.ReadExactly(type);
        if (type.SequenceEqual("webm"u8)) return;
        break;
      }
      file.Seek(size, SeekOrigin.Current);
    }
    throw new InvalidDataException("工坊媒体的文件头未声明 WebM 视频。");
  }

  // An ISO media file can name a second file or a network URL for its track
  // data. Inspect the small box headers by seeking across mdat, never reading
  // the footage into memory. Only self-contained data references are played.
  private static void CheckLocalMp4References(Stream file)
  {
    var boxes = 0; var localReferences = 0;
    var words = new byte[16];
    void ReadBoxes(long start, long end, int depth, bool references = false)
    {
      while (start < end)
      {
        if (end - start < 8 || ++boxes > 8192 || depth > 8) throw new InvalidDataException("工坊 MP4 的媒体索引超出限制。");
        file.Position = start; file.ReadExactly(words, 0, 8);
        long size = BinaryPrimitives.ReadUInt32BigEndian(words);
        var type = System.Text.Encoding.ASCII.GetString(words, 4, 4);
        if (size == 1)
        {
          if (end - start < 16) throw new InvalidDataException("工坊 MP4 索引不完整。");
          file.ReadExactly(words, 0, 8); size = BinaryPrimitives.ReadInt64BigEndian(words);
        }
        else if (size == 0) size = end - start;
        var data = file.Position;
        if (size < data - start || size > end - start) throw new InvalidDataException("工坊 MP4 索引无效。");
        var next = start + size;
        if (references)
        {
          // 'url ' full-box flags = 1 denotes media in this same file.
          if (type != "url " || next - data != 4) throw new InvalidDataException("工坊 MP4 引用了其他媒体文件。");
          file.ReadExactly(words, 0, 4);
          if (BinaryPrimitives.ReadUInt32BigEndian(words) != 1) throw new InvalidDataException("工坊 MP4 包含外部媒体地址。");
          localReferences++;
        }
        else if (type is "moov" or "trak" or "mdia" or "minf" or "dinf")
          ReadBoxes(data, next, depth + 1);
        else if (type == "dref")
        {
          if (next - data < 8) throw new InvalidDataException("工坊 MP4 的数据引用表不完整。");
          file.ReadExactly(words, 0, 8);
          var count = BinaryPrimitives.ReadUInt32BigEndian(words.AsSpan(4));
          if (count is 0 or > 256) throw new InvalidDataException("工坊 MP4 的数据引用数量无效。");
          var before = localReferences;
          ReadBoxes(data + 8, next, depth + 1, references: true);
          if (localReferences - before != count) throw new InvalidDataException("工坊 MP4 的数据引用数目不符。");
        }
        else if (type is "rmra" or "cmov") // reference movie or compressed/opaque metadata
          throw new InvalidDataException("工坊 MP4 必须是独立的本地视频。");
        start = next;
      }
    }
    ReadBoxes(0, file.Length, 0);
    if (localReferences == 0) throw new InvalidDataException("工坊 MP4 缺少本地视频数据引用。");
  }
  private static long ReadEbmlNumber(Stream file, bool keepMarker)
  {
    var first = file.ReadByte(); var mask = 0x80; var width = 1;
    while (mask != 0 && (first & mask) == 0) { mask >>= 1; width++; }
    if (first < 1 || width > (keepMarker ? 4 : 8)) throw new InvalidDataException("工坊 WebM 媒体头部无效。");
    long value = keepMarker ? first : first & ~mask;
    for (var i = 1; i < width; i++) { var next = file.ReadByte(); if (next < 0) throw new EndOfStreamException(); value = (value << 8) | (uint)next; }
    return value;
  }
}
