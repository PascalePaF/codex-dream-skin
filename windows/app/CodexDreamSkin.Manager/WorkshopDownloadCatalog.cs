namespace CodexDreamSkin.Manager;

internal static class WorkshopDownloadCatalog
{
  private const int MaximumProjects = WallpaperLibraryState.MaximumItems;

  internal static string ContentRoot(string library) => Path.GetFullPath(Path.Combine(library, "steamapps", "workshop", "content", "431960"));

  internal static IReadOnlyList<WallpaperEngineItem> Merge(IEnumerable<WallpaperEngineItem> original,
    IReadOnlyCollection<string> steamLibraries, CancellationToken token)
  {
    var items = new Dictionary<string, WallpaperEngineItem>(StringComparer.OrdinalIgnoreCase);
    foreach (var item in original) items.TryAdd(item.ProjectDirectory, item);
    var visited = 0;
    foreach (var library in steamLibraries)
    {
      token.ThrowIfCancellationRequested();
      var root = ContentRoot(library);
      if (!Directory.Exists(root)) continue;
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var directory in Directory.EnumerateDirectories(root))
      {
        token.ThrowIfCancellationRequested();
        if (++visited > MaximumProjects) throw new InvalidDataException("工坊项目数量超过本地壁纸库上限。");
        var id = Path.GetFileName(directory);
        if (items.ContainsKey(directory) || id.Length is < 1 or > 20 || !id.All(char.IsAsciiDigit)) continue;
        if (WorkshopProjectedCover.TryRead(root, id, out var project)) items[directory] = project.Item;
        else if (WorkshopOriginalStream.TryDescribe(root, id, out var movie)) items[directory] = movie;
      }
    }
    return items.Values.ToArray();
  }
}
