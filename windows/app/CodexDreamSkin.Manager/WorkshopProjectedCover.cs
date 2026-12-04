using System.Text.Json;

namespace CodexDreamSkin.Manager;

internal enum WorkshopProjectType { Web, Application }

// The descriptor identifies one card. An ordinary cover remains available
// independently of a Web recording. Application projects only expose their cover.
internal sealed record WorkshopProjectedCover(WallpaperEngineItem Item, string? CoverPath)
{
  internal const string Descriptor = "project.json";
  private const int MaximumMetadata = 4 * 1024 * 1024;
  internal const int MaximumCover = 32 * 1024 * 1024;
  private static readonly string[] CoverExtensions = { ".png", ".jpg", ".jpeg", ".webp", ".gif" };
  internal static bool IsProject(WallpaperEngineItem item) => item.Kind == WallpaperKind.Image &&
    string.Equals(item.RelativePath, Descriptor, StringComparison.OrdinalIgnoreCase);
  internal static bool IsProject(WallpaperItem item) => item.Source == WallpaperSource.WallpaperEngine && item.Kind == WallpaperKind.Image &&
    string.Equals(item.WallpaperEngineReference?.RelativePath, Descriptor, StringComparison.OrdinalIgnoreCase);
  internal static string Label(WorkshopProjectType type) => type == WorkshopProjectType.Web ? "网页壁纸" : "程序壁纸";

  internal static bool TryRead(string root, string id, out WorkshopProjectedCover project)
  {
    project = null!;
    try
    {
      if (id is not { Length: > 0 and <= 20 } || !id.All(char.IsAsciiDigit) || !Path.IsPathFullyQualified(root) ||
          root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
      root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
      if (!root.EndsWith(Path.DirectorySeparatorChar + Path.Combine("steamapps", "workshop", "content", "431960"), StringComparison.OrdinalIgnoreCase)) return false;
      var directory = Path.Combine(root, id);
      var path = Path.Combine(directory, Descriptor);
      SettingsStore.EnsureNoReparsePoints(path);
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      if (stream.Length is < 2 or > MaximumMetadata) return false;
      using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 48 });
      if (json.RootElement.ValueKind != JsonValueKind.Object) return false;
      var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
      foreach (var property in json.RootElement.EnumerateObject())
        if (!values.TryAdd(property.Name, property.Value)) return false;
      string? Value(string key) => values.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
      WorkshopProjectType? type = Value("type")?.ToLowerInvariant() switch
      {
        "web" => WorkshopProjectType.Web,
        "application" => WorkshopProjectType.Application,
        _ => null,
      };
      if (type is null) return false;
      var name = Value("title")?.Trim();
      if (string.IsNullOrEmpty(name) || name.Length > 120 || name.Any(char.IsControl)) name = id;
      string? cover = FindCover(directory, Value("preview"));
      if (cover is null)
        foreach (var extension in CoverExtensions)
          if ((cover = FindCover(directory, "preview" + extension)) is not null) break;
      project = new(new(id, name, root, directory, Descriptor, path, WallpaperKind.Image, stream.Length, type), cover);
      return true;
    }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
    { return false; }
  }

  private static string? FindCover(string directory, string? relative)
  {
    if (relative is null || relative.Length is < 1 or > 512 || Path.IsPathRooted(relative) ||
        !CoverExtensions.Contains(Path.GetExtension(relative), StringComparer.OrdinalIgnoreCase) ||
        relative.Split('/', '\\').Any(InvalidPathPart)) return null;
    var path = Path.GetFullPath(Path.Combine(directory, relative));
    if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
    try
    {
      SettingsStore.EnsureNoReparsePoints(path);
      var file = new FileInfo(path);
      if (!file.Exists || file.Length is < 1 or > MaximumCover) return null;
      using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      var image = System.Windows.Media.Imaging.BitmapDecoder.Create(source, System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
        System.Windows.Media.Imaging.BitmapCacheOption.OnDemand).Frames[0];
      WallpaperWindowCapture.ValidateDimensions(image.PixelWidth, image.PixelHeight);
      return path;
    }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
      NotSupportedException or FormatException or System.Runtime.InteropServices.ExternalException) { return null; }
  }

  internal static bool InvalidPathPart(string part)
  {
    if (part.Length is < 1 or > 255 || part.EndsWith(' ') || part.EndsWith('.') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return true;
    var device = part.Split('.')[0].ToUpperInvariant();
    return device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
      (device.Length == 4 && device[..3] is "COM" or "LPT" && "123456789¹²³".Contains(device[3]));
  }

  internal WallpaperItem AsLibraryItem()
  {
    var item = WorkshopMediaFiles.AsLibraryItem(Item);
    return item with { ProjectType = Item.ProjectType, ProjectCoverPath = CoverPath };
  }

  internal static bool TryResolveReference(WallpaperEngineReference reference, IReadOnlyCollection<string> steamRoots,
    string? nativeDataRoot, CancellationToken token, out WallpaperItem item)
  {
    item = null!;
    var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reference.WorkshopRoot));
    if (root.StartsWith(@"\\", StringComparison.Ordinal) || !root.EndsWith(Path.DirectorySeparatorChar +
      Path.Combine("steamapps", "workshop", "content", "431960"), StringComparison.OrdinalIgnoreCase) ||
      reference.WorkshopId.Length is < 1 or > 20 || !reference.WorkshopId.All(char.IsAsciiDigit)) return false;
    WorkshopProjectedCover? live = null;
    if (steamRoots.Contains(root, StringComparer.OrdinalIgnoreCase) && TryRead(root, reference.WorkshopId, out var source)) live = source;
    var type = live?.Item.ProjectType ?? reference.ProjectType;
    if (type is not (WorkshopProjectType.Web or WorkshopProjectType.Application)) return false;
    var savedCover = ReadSavedCover(reference, nativeDataRoot, token);
    if (live is not null)
    {
      item = live.AsLibraryItem() with { WallpaperEngineReference = reference, ProjectCoverPath = savedCover?.Path ?? live.CoverPath };
      return true;
    }
    var usable = savedCover?.Path ?? (type == WorkshopProjectType.Web ? ReadSavedMovie(reference, nativeDataRoot, token) : null);
    if (usable is null) return false;
    var file = new FileInfo(usable);
    item = new(Path.Combine(root, reference.WorkshopId, Descriptor), reference.Name, ".JSON", WallpaperKind.Image, file.Length,
      file.LastWriteTime, WallpaperSource.WallpaperEngine, reference) { ProjectType = type, ProjectCoverPath = savedCover?.Path };
    return true;
  }

  internal static WallpaperRenderedScene? ReadSavedCover(WallpaperEngineReference reference, string? nativeDataRoot, CancellationToken token)
  {
    if (!Owned(reference.RenderedImagePath, reference.RenderedImageSha256, ".png", nativeDataRoot) || !RenderedSceneFiles.HasReference(reference)) return null;
    try { return RenderedSceneFiles.Read(reference, token); }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
      NotSupportedException or FormatException or System.Runtime.InteropServices.ExternalException) { return null; }
  }

  internal static string? ReadSavedMovie(WallpaperEngineReference reference, string? nativeDataRoot, CancellationToken token)
  {
    if (!Owned(reference.RenderedVideoPath, reference.RenderedVideoSha256, ".mp4", nativeDataRoot) || !WorkshopMediaFiles.HasVideo(reference)) return null;
    try { return WorkshopMediaFiles.ReadVideo(nativeDataRoot!, WallpaperKind.Scene, reference, token); }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { return null; }
  }

  private static bool Owned(string? path, string? hash, string extension, string? nativeDataRoot) =>
    nativeDataRoot is not null && hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit) &&
    string.Equals(path, Path.Combine(nativeDataRoot, "scene-renders", hash + extension), StringComparison.OrdinalIgnoreCase);
}
