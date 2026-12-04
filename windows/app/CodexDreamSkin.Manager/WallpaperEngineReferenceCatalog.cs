namespace CodexDreamSkin.Manager;

internal static class WallpaperEngineReferenceCatalog
{
  private static readonly string WorkshopContentSuffix = Path.Combine(
    "steamapps", "workshop", "content", "431960");

  public static int AddImports(
    IList<WallpaperEngineReference> imports,
    IEnumerable<WallpaperEngineItem> items)
  {
    var added = 0;
    foreach (var item in items)
    {
      if (imports.Any(import => SameReference(import, item)))
      {
        continue;
      }
      imports.Add(new WallpaperEngineReference
      {
        WorkshopId = item.WorkshopId,
        WorkshopRoot = item.WorkshopRoot,
        RelativePath = item.RelativePath,
        Name = item.Name,
        ProjectType = item.ProjectType,
      });
      added++;
    }
    return added;
  }

  public static IReadOnlyList<WallpaperItem> ResolveAndPrune(
    IList<WallpaperEngineReference> imports,
    string? search,
    out bool changed, Func<IReadOnlyCollection<string>>? workshopRoots = null, string? nativeDataRoot = null,
    CancellationToken token = default)
  {
    changed = false;
    var normalizedSearch = search?.Trim();
    var resolved = new List<WallpaperItem>();
    var roots = new Lazy<IReadOnlyCollection<string>>(workshopRoots ?? (() => WallpaperSceneRenderer.SteamLibraries().Select(WorkshopDownloadCatalog.ContentRoot).ToArray()));
    for (var index = imports.Count - 1; index >= 0; index--)
    {
      token.ThrowIfCancellationRequested();
      if (!TryResolve(imports[index], roots, nativeDataRoot, token, out var item))
      {
        imports.RemoveAt(index);
        changed = true;
        continue;
      }
      if (string.IsNullOrWhiteSpace(normalizedSearch) ||
          item.Name.Contains(normalizedSearch, StringComparison.CurrentCultureIgnoreCase) ||
          item.Path.Contains(normalizedSearch, StringComparison.CurrentCultureIgnoreCase))
      {
        resolved.Add(item);
      }
    }
    return resolved
      .OrderByDescending(item => item.LastWriteTime)
      .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
      .ToArray();
  }

  public static string GetPreviewPath(WallpaperItem item)
  {
    if (WorkshopProjectedCover.IsProject(item)) return item.ProjectCoverPath ?? item.Path;
    if (RenderedSceneFiles.HasReference(item.WallpaperEngineReference))
      return item.WallpaperEngineReference!.RenderedImagePath!;
    if (item.Kind != WallpaperKind.Scene)
    {
      return !File.Exists(item.Path) && WorkshopMediaFiles.HasVideo(item.WallpaperEngineReference)
        ? item.WallpaperEngineReference!.RenderedVideoPath! : item.Path;
    }
    return FindScenePreviewPath(item.Path) ?? item.Path;
  }

  public static string? FindScenePreviewPath(string mediaPath)
  {
    try
    {
      var directory = Path.GetDirectoryName(Path.GetFullPath(mediaPath));
      if (directory is null || !Directory.Exists(directory))
      {
        return null;
      }
      var supported = new HashSet<string>(
        new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif" },
        StringComparer.OrdinalIgnoreCase);
      var preview = Directory.EnumerateFiles(directory, "preview.*", SearchOption.TopDirectoryOnly)
        .FirstOrDefault(path => supported.Contains(Path.GetExtension(path)));
      return preview;
    }
    catch (IOException)
    {
      return null;
    }
    catch (UnauthorizedAccessException)
    {
      return null;
    }
  }

  private static bool SameReference(WallpaperEngineReference import, WallpaperEngineItem item) =>
    import.WorkshopId.Equals(item.WorkshopId, StringComparison.Ordinal) &&
    import.WorkshopRoot.Equals(item.WorkshopRoot, StringComparison.OrdinalIgnoreCase) &&
    import.RelativePath.Equals(item.RelativePath, StringComparison.OrdinalIgnoreCase);

  private static bool TryResolve(
    WallpaperEngineReference import, Lazy<IReadOnlyCollection<string>> roots, string? nativeDataRoot, CancellationToken token,
    out WallpaperItem item)
  {
    item = null!;
    try
    {
      if (!IsSafeReference(import))
      {
        return false;
      }
      var workshopRoot = Path.GetFullPath(import.WorkshopRoot).TrimEnd(Path.DirectorySeparatorChar);
      if (import.RelativePath.Equals(WorkshopProjectedCover.Descriptor, StringComparison.OrdinalIgnoreCase))
      {
        return WorkshopProjectedCover.TryResolveReference(import, roots.Value, nativeDataRoot, token, out item);
      }
      var workshopDirectory = Path.Combine(workshopRoot, import.WorkshopId);
      var mediaPath = Path.GetFullPath(Path.Combine(workshopDirectory, import.RelativePath));
      var isScene = Path.GetFileName(mediaPath).Equals("scene.pkg", StringComparison.OrdinalIgnoreCase);
      var hasSource = File.Exists(mediaPath);
      var hasRendered = RenderedSceneFiles.HasReference(import) || WorkshopMediaFiles.HasVideo(import);
      if (!IsInside(workshopRoot, workshopDirectory) || !IsInside(workshopDirectory, mediaPath) ||
          (!hasSource && !hasRendered) || (hasSource && (File.GetAttributes(mediaPath) & FileAttributes.ReparsePoint) != 0) ||
          (!isScene &&
            (!WallpaperCatalog.IsSupported(mediaPath) ||
             WallpaperCatalog.GetKind(mediaPath) != WallpaperKind.Video)))
      {
        return false;
      }
      var name = IsSafeName(import.Name)
        ? import.Name.Trim()
        : Path.GetFileNameWithoutExtension(mediaPath);
      var info = new FileInfo(mediaPath);
      var metadata = hasSource ? info : new FileInfo(RenderedSceneFiles.HasReference(import) ? import.RenderedImagePath! : import.RenderedVideoPath!);
      item = new WallpaperItem(
        info.FullName,
        name,
        info.Extension.ToUpperInvariant(),
        isScene ? WallpaperKind.Scene : WallpaperKind.Video,
        metadata.Length,
        metadata.LastWriteTime,
        WallpaperSource.WallpaperEngine,
        import);
      return true;
    }
    catch (IOException)
    {
      return false;
    }
    catch (UnauthorizedAccessException)
    {
      return false;
    }
  }

  private static bool IsSafeReference(WallpaperEngineReference import)
  {
    if (string.IsNullOrWhiteSpace(import.WorkshopRoot) || string.IsNullOrWhiteSpace(import.WorkshopId) ||
        string.IsNullOrWhiteSpace(import.RelativePath) || !Path.IsPathRooted(import.WorkshopRoot) ||
        Path.IsPathRooted(import.RelativePath) || !System.Text.RegularExpressions.Regex.IsMatch(import.WorkshopId, "^\\d{1,20}$"))
    {
      return false;
    }
    var normalizedRoot = Path.GetFullPath(import.WorkshopRoot).TrimEnd(Path.DirectorySeparatorChar);
    return normalizedRoot.EndsWith(WorkshopContentSuffix, StringComparison.OrdinalIgnoreCase);
  }

  private static bool IsSafeName(string? value) => !string.IsNullOrWhiteSpace(value) &&
    value.Trim().Length <= 120 && !value.Any(char.IsControl);

  private static bool IsInside(string root, string candidate)
  {
    var relative = Path.GetRelativePath(root, candidate);
    return !string.IsNullOrWhiteSpace(relative) && !Path.IsPathRooted(relative) &&
      !relative.Equals("..", StringComparison.Ordinal) &&
      !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
  }
}
