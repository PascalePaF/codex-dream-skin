using System.Security.Cryptography;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Rendered scenes are ordinary local images. They are kept separately from
// portable theme ZIPs; their 10 MiB package contract is deliberately unchanged.
internal static class RenderedSceneFiles
{
  internal const long MaximumBytes = 64L * 1024 * 1024;
  internal static bool HasReference(WallpaperEngineReference? reference)
  {
    if (reference is null || !ValidMetadata(reference.RenderedImagePath, reference.RenderedImageSha256,
      reference.RenderedWidth, reference.RenderedHeight)) return false;
    try
    {
      SettingsStore.EnsureNoReparsePoints(reference.RenderedImagePath!);
      var file = new FileInfo(reference.RenderedImagePath!);
      return file.Exists && file.Length is > 0 and <= MaximumBytes;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
  }

  internal static bool ValidMetadata(string? path, string? hash, int width, int height) =>
    path is { Length: > 0 and <= 4096 } && Path.IsPathFullyQualified(path) &&
    hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit) &&
    string.Equals(Path.GetFileName(path), hash + ".png", StringComparison.OrdinalIgnoreCase) &&
    width is > 0 and <= 16384 && height is > 0 and <= 16384 && (long)width * height <= 50_000_000;

  internal static WallpaperRenderedScene Read(WallpaperEngineReference reference, CancellationToken token = default)
  {
    var scene = new WallpaperRenderedScene(reference.RenderedImagePath!, reference.RenderedWidth,
      reference.RenderedHeight, reference.RenderedImageSha256!);
    Validate(scene, token);
    return scene;
  }

  internal static void Validate(WallpaperRenderedScene scene, CancellationToken token = default)
  {
    token.ThrowIfCancellationRequested();
    if (!ValidMetadata(scene.Path, scene.Sha256, scene.PixelWidth, scene.PixelHeight))
      throw new InvalidDataException("本地场景图片记录无效，请重新导入。");
    SettingsStore.EnsureNoReparsePoints(scene.Path);
    using var input = new FileStream(scene.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (input.Length is < 1 or > MaximumBytes)
      throw new InvalidDataException("本地场景图片为空或超过 64 MB。");
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var buffer = new byte[65536];
    int count;
    while ((count = input.Read(buffer)) > 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, count); }
    if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), scene.Sha256, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("本地场景图片校验失败，请重新导入。");
    input.Position = 0;
    var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(input,
      System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
      System.Windows.Media.Imaging.BitmapCacheOption.OnDemand);
    if (decoder is not System.Windows.Media.Imaging.PngBitmapDecoder || decoder.Frames.Count != 1 ||
        decoder.Frames[0].PixelWidth != scene.PixelWidth || decoder.Frames[0].PixelHeight != scene.PixelHeight)
      throw new InvalidDataException("本地场景图片的格式或分辨率不符合记录。");
    token.ThrowIfCancellationRequested();
  }

  internal static WallpaperEngineReference Attach(WallpaperEngineReference reference, WallpaperRenderedScene scene) => new()
  {
    WorkshopId = reference.WorkshopId, WorkshopRoot = reference.WorkshopRoot,
    RelativePath = reference.RelativePath, Name = reference.Name, ProjectType = reference.ProjectType,
    RenderedImagePath = scene.Path, RenderedImageSha256 = scene.Sha256,
    RenderedWidth = scene.PixelWidth, RenderedHeight = scene.PixelHeight,
    RenderedVideoPath = reference.RenderedVideoPath, RenderedVideoSha256 = reference.RenderedVideoSha256,
    ExtensionData = reference.ExtensionData is null ? null : new(reference.ExtensionData),
  };

  internal static WallpaperItem AsWallpaper(WallpaperRenderedScene scene, string name,
    WallpaperEngineReference? reference = null)
  {
    var file = new FileInfo(scene.Path);
    return new WallpaperItem(file.FullName, name, ".PNG", WallpaperKind.Image, file.Length, file.LastWriteTime,
      WallpaperSource.RenderedScene, reference);
  }
}

internal sealed class NativeSceneThemeStore(string root)
{
  private const string Prefix = "native-scene-";
  private sealed record Entry(int Schema, string Id, string Name, WallpaperRenderedScene Scene);
  internal static bool Owns(string id) => id.StartsWith(Prefix, StringComparison.Ordinal);
  private string Root => Path.GetFullPath(root);

  internal IReadOnlyList<SavedTheme> List()
  {
    SettingsStore.EnsureNoReparsePoints(Root);
    if (!Directory.Exists(Root)) return Array.Empty<SavedTheme>();
    var files = Directory.EnumerateFiles(Root, "*.json").Take(1001).ToArray();
    if (files.Length > 1000) throw new InvalidDataException("已保存的场景主题过多。");
    return files.Select(path => ReadEntry(Path.GetFileNameWithoutExtension(path)))
      .Select(entry => new SavedTheme(entry.Id, entry.Name, WallpaperKind.Image)).ToArray();
  }

  internal (SavedTheme Theme, WallpaperRenderedScene Scene) Read(string id, CancellationToken token = default)
  {
    var entry = ReadEntry(id);
    RenderedSceneFiles.Validate(entry.Scene, token);
    return (new SavedTheme(entry.Id, entry.Name, WallpaperKind.Image), entry.Scene);
  }

  internal SavedTheme Save(string name, WallpaperRenderedScene scene, CancellationToken token = default)
  {
    name = name.Trim();
    ValidateName(name);
    RenderedSceneFiles.Validate(scene, token);
    SettingsStore.EnsureNoReparsePoints(Root);
    Directory.CreateDirectory(Root);
    SettingsStore.EnsureNoReparsePoints(Root);
    if (Directory.EnumerateFiles(Root, "*.json").Take(1000).Count() >= 1000)
      throw new InvalidDataException("已保存的场景主题过多。");
    var id = Prefix + Guid.NewGuid().ToString("N");
    var temporary = Path.Combine(Root, "." + Guid.NewGuid().ToString("N") + ".tmp");
    try
    {
      var bytes = JsonSerializer.SerializeToUtf8Bytes(new Entry(1, id, name, scene));
      using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      { file.Write(bytes); file.Flush(true); }
      token.ThrowIfCancellationRequested();
      SettingsStore.EnsureNoReparsePoints(Root);
      File.Move(temporary, Path.Combine(Root, id + ".json"));
      return new SavedTheme(id, name, WallpaperKind.Image);
    }
    finally { SettingsStore.EnsureNoReparsePoints(Root); if (File.Exists(temporary)) File.Delete(temporary); }
  }

  private Entry ReadEntry(string id)
  {
    if (!Owns(id) || id.Length != Prefix.Length + 32 || !id.AsSpan(Prefix.Length).ToString().All(char.IsAsciiHexDigit))
      throw new InvalidDataException("场景主题标识无效。");
    var path = Path.Combine(Root, id + ".json");
    SettingsStore.EnsureNoReparsePoints(path);
    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (file.Length is < 1 or > 32768) throw new InvalidDataException("场景主题记录大小无效。");
    using var document = JsonDocument.Parse(file, new JsonDocumentOptions { MaxDepth = 8 });
    ValidateUniqueFields(document.RootElement);
    var entry = document.RootElement.Deserialize<Entry>(new JsonSerializerOptions
      { MaxDepth = 8, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
      ?? throw new InvalidDataException("场景主题记录为空。");
    if (entry.Schema != 1 || entry.Id != id || entry.Scene is null ||
        !RenderedSceneFiles.ValidMetadata(entry.Scene.Path, entry.Scene.Sha256, entry.Scene.PixelWidth, entry.Scene.PixelHeight))
      throw new InvalidDataException("场景主题记录格式无效。");
    ValidateName(entry.Name);
    return entry;
  }

  private static void ValidateName(string? name)
  {
    if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
      throw new InvalidDataException("主题名称请使用 1–120 个可见字符。");
  }

  private static void ValidateUniqueFields(JsonElement value)
  {
    if (value.ValueKind != JsonValueKind.Object) return;
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var field in value.EnumerateObject())
    {
      if (!names.Add(field.Name)) throw new InvalidDataException("场景主题记录包含重复字段。");
      ValidateUniqueFields(field.Value);
    }
  }
}
