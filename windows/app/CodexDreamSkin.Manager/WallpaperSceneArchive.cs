using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal sealed record WallpaperSceneCanvas(int PixelWidth, int PixelHeight);

// Reads only scene.json's original canvas. Rendering and texture decoding are
// owned by Wallpaper Engine, so unsupported TEX formats do not affect this path.
// PKGV table layout independently verified against notscuffed/RePKG PackageReader
// (8005eb271f4cb5b9e375bafa912029a0d67b5eb8, MIT); no external reader is executed.
internal static class WallpaperSceneArchive
{
  internal const long MaximumPackageBytes = 512L * 1024 * 1024;
  internal const int MaximumEntries = 16384;
  internal const long MaximumPixels = 50_000_000;
  internal const int MaximumDimension = 16384;
  private const int MaximumJsonBytes = 8 * 1024 * 1024;
  private static readonly UTF8Encoding StrictUtf8 = new(false, true);

  public static WallpaperSceneCanvas ReadCanvas(string scenePkg, CancellationToken token = default)
  {
    token.ThrowIfCancellationRequested();
    using var archive = Archive.Open(scenePkg, token);
    using var scene = archive.ReadJson("scene.json", token);
    var root = scene.RootElement;
    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("general", out var general) ||
        general.ValueKind != JsonValueKind.Object || !general.TryGetProperty("orthogonalprojection", out var projection) ||
        projection.ValueKind != JsonValueKind.Object)
      throw new InvalidDataException("场景没有可验证的原始画布尺寸，未用预览图尺寸代替。");
    var width = Dimension(projection, "width"); var height = Dimension(projection, "height");
    ValidateSize(width, height);
    return new WallpaperSceneCanvas(width, height);
  }

  private static int Dimension(JsonElement element, string key)
  {
    if (!element.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
      throw new InvalidDataException("场景画布尺寸无效。");
    return number;
  }
  private static void ValidateSize(int width, int height)
  {
    if (width is < 1 or > MaximumDimension || height is < 1 or > MaximumDimension || (long)width * height > MaximumPixels)
      throw new InvalidDataException("场景画布超过 16384 边长或 5000 万像素限制。");
  }

  private static string SafeName(string name)
  {
    if (string.IsNullOrEmpty(name) || name.Length > 2048 || name[0] is '/' or '\\' ||
        name.IndexOfAny(['\\', ':', '\0', '<', '>', '"', '|', '?', '*']) >= 0 || name.Any(char.IsControl))
      throw new InvalidDataException("场景包包含不安全的资源路径。");
    foreach (var part in name.Split('/'))
    {
      if (part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.'))
        throw new InvalidDataException("场景资源路径存在目录逃逸或歧义。");
      var stem = part.Split('.')[0].ToUpperInvariant();
      if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
          (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9'))
        throw new InvalidDataException("场景资源路径包含系统保留名称。");
    }
    return name;
  }

  private sealed record Entry(string Name, long Start, int Length);

  private sealed class Archive : IDisposable
  {
    public FileStream File { get; }
    private readonly Dictionary<string, Entry> _entries;
    private Archive(FileStream file, Dictionary<string, Entry> entries)
    { File = file; _entries = entries; }
    public Entry Entry(string name) => _entries.TryGetValue(SafeName(name), out var entry) ? entry :
      throw new InvalidDataException("场景包缺少 scene.json。");
    public static Archive Open(string path, CancellationToken token)
    {
      if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        throw new InvalidDataException("场景包路径必须是完整路径。");
      var full = Path.GetFullPath(path);
      var project = Path.GetDirectoryName(full); var root = project is null ? null : Path.GetDirectoryName(project);
      var id = project is null ? string.Empty : Path.GetFileName(project);
      if (!Path.GetFileName(full).Equals("scene.pkg", StringComparison.OrdinalIgnoreCase) || id.Length is < 1 or > 20 ||
          !id.All(char.IsAsciiDigit) || root is null || !root.EndsWith(Path.DirectorySeparatorChar +
            Path.Combine("steamapps", "workshop", "content", "431960"), StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("场景画布仅从已下载的 Wallpaper Engine Workshop 项目读取。");
      SettingsStore.EnsureNoReparsePoints(full);
      var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.RandomAccess);
      try
      {
        SettingsStore.EnsureNoReparsePoints(full);
        if (stream.Length is < 16 or > MaximumPackageBytes) throw new InvalidDataException("场景包大小超出 512 MB 读取限制。");
        var reader = new SliceReader(stream, 0, stream.Length);
        if (reader.Int32() != 8) throw new InvalidDataException("场景包魔数长度无效。");
        var magic = StrictUtf8.GetString(reader.Bytes(8));
        if (!magic.StartsWith("PKGV", StringComparison.Ordinal) || !magic.AsSpan(4).ToString().All(char.IsAsciiDigit))
          throw new InvalidDataException("场景包 PKGV 魔数无效。");
        var count = reader.Int32();
        if (count is < 1 or > MaximumEntries) throw new InvalidDataException("场景包条目数量超出限制。");
        var pending = new List<Entry>(count); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var nameBudget = 4 * 1024 * 1024;
        for (var index = 0; index < count; index++)
        {
          token.ThrowIfCancellationRequested();
          var size = reader.Int32();
          if (size is < 1 or > 4096 || (nameBudget -= size) < 0) throw new InvalidDataException("场景包路径表过大。");
          string name;
          try { name = SafeName(StrictUtf8.GetString(reader.Bytes(size))); }
          catch (DecoderFallbackException error) { throw new InvalidDataException("场景包路径必须使用有效 UTF-8 编码。", error); }
          if (!names.Add(name)) throw new InvalidDataException("场景包包含重复或大小写冲突资源。");
          var offset = reader.Int32(); var length = reader.Int32();
          if (offset < 0 || length < 0) throw new InvalidDataException("场景包资源位置无效。");
          pending.Add(new Entry(name, offset, length));
        }
        var dataStart = reader.Position; var dataLength = stream.Length - dataStart; long previousEnd = 0;
        foreach (var entry in pending.OrderBy(item => item.Start).ThenBy(item => item.Length))
        {
          token.ThrowIfCancellationRequested();
          if (entry.Start > dataLength || entry.Length > dataLength - entry.Start || entry.Start < previousEnd)
            throw new InvalidDataException("场景包资源越界或相互重叠。");
          previousEnd = entry.Start + entry.Length;
        }
        return new Archive(stream, pending.ToDictionary(item => item.Name,
          item => item with { Start = dataStart + item.Start }, StringComparer.OrdinalIgnoreCase));
      }
      catch { stream.Dispose(); throw; }
    }
    public byte[] Read(long start, int count, int limit, CancellationToken token)
    {
      if (count < 0 || count > limit || start < 0 || start > File.Length - count) throw new InvalidDataException("场景资源读取越界。");
      File.Position = start; var bytes = new byte[count]; var read = 0;
      while (read < count)
      { token.ThrowIfCancellationRequested(); var n = File.Read(bytes, read, Math.Min(65536, count - read)); if (n == 0) throw new EndOfStreamException(); read += n; }
      return bytes;
    }
    public JsonDocument ReadJson(string name, CancellationToken token)
    {
      var entry = Entry(name); var bytes = Read(entry.Start, entry.Length, MaximumJsonBytes, token);
      var span = bytes.AsSpan(); if (span.StartsWith(new byte[] { 239, 187, 191 })) span = span[3..];
      try
      {
        _ = StrictUtf8.GetCharCount(span);
        var document = JsonDocument.Parse(span.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        try { var remaining = 200000; CheckJson(document.RootElement, ref remaining, token); return document; }
        catch { document.Dispose(); throw; }
      }
      catch (Exception error) when (error is JsonException or DecoderFallbackException)
      { throw new InvalidDataException("场景 JSON 无效或未使用有效 UTF-8。", error); }
    }
    public void Dispose() => File.Dispose();
  }

  private static void CheckJson(JsonElement element, ref int remaining, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    if (--remaining < 0) throw new InvalidDataException("场景 JSON 节点数量超出限制。");
    if (element.ValueKind == JsonValueKind.Object)
    {
      var names = new HashSet<string>(StringComparer.Ordinal);
      foreach (var property in element.EnumerateObject())
      {
        if (!names.Add(property.Name)) throw new InvalidDataException("场景 JSON 包含重复字段。");
        CheckJson(property.Value, ref remaining, token);
      }
    }
    else if (element.ValueKind == JsonValueKind.Array)
      foreach (var item in element.EnumerateArray()) CheckJson(item, ref remaining, token);
  }

  private sealed class SliceReader
  {
    private readonly FileStream _file; private readonly long _end;
    public long Position => _file.Position;
    public SliceReader(FileStream file, long start, long length)
    { _file = file; _file.Position = start; _end = checked(start + length); }
    public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Bytes(4));
    public byte[] Bytes(int count)
    {
      if (count < 0 || count > _end - Position) throw new InvalidDataException("场景资源数据截断。");
      var bytes = new byte[count]; _file.ReadExactly(bytes); return bytes;
    }
  }
}
