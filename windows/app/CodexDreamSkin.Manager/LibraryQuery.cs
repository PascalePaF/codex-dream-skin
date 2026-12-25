namespace CodexDreamSkin.Manager;

internal enum LibraryKindFilter { All, Image, Video, Scene }
internal enum LibraryOriginFilter { All, Local, WallpaperEngine }
internal enum LibrarySortOrder { Newest, Name, Largest }

internal static class LibraryQuery
{
  internal static bool MatchesKind(WallpaperItem item, LibraryKindFilter kind) => kind switch
  {
    LibraryKindFilter.All => true, LibraryKindFilter.Image => item.Kind == WallpaperKind.Image,
    LibraryKindFilter.Video => item.Kind == WallpaperKind.Video, LibraryKindFilter.Scene => item.Kind == WallpaperKind.Scene,
    _ => false
  };
  internal static bool MatchesOrigin(WallpaperItem item, LibraryOriginFilter origin) =>
    origin == LibraryOriginFilter.All || (origin == LibraryOriginFilter.WallpaperEngine) == (item.Source == WallpaperSource.WallpaperEngine);

  internal static IEnumerable<WallpaperItem> Apply(IEnumerable<WallpaperItem> items, LibraryKindFilter kind,
    LibraryOriginFilter origin, LibrarySortOrder sort, bool favoritesOnly, IReadOnlyCollection<string> favorites)
  {
    var favoriteKeys = favoritesOnly ? favorites.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
    var result = items.Where(item => MatchesKind(item, kind) && MatchesOrigin(item, origin) &&
      (favoriteKeys is null || favoriteKeys.Contains(WallpaperLibraryState.KeyFor(item))));
    return sort switch
    {
      LibrarySortOrder.Name => result.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase),
      LibrarySortOrder.Largest => result.OrderByDescending(item => item.Length).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase),
      _ => result.OrderByDescending(item => item.LastWriteTime).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase),
    };
  }
}

internal readonly record struct LibraryScope(string Search, string Group, LibraryKindFilter Kind,
  LibraryOriginFilter Origin, LibrarySortOrder Sort, bool FavoritesOnly)
{
  internal bool CompleteGroup => string.IsNullOrWhiteSpace(Search) && Kind == LibraryKindFilter.All &&
    Origin == LibraryOriginFilter.All && !FavoritesOnly;

  // Relax only constraints that hide the current identity. This is a candidate
  // scope until the caller confirms both the item and the request are current.
  internal LibraryScope Include(AppSettings settings, WallpaperItem item)
  {
    var term = Search.Trim();
    return this with
    {
      Group = Group == WallpaperLibraryState.AllGroupId || WallpaperLibraryState.Filter(settings, [item], Group).Count != 0
        ? Group : WallpaperLibraryState.AllGroupId,
      Kind = LibraryQuery.MatchesKind(item, Kind) ? Kind : LibraryKindFilter.All,
      Origin = LibraryQuery.MatchesOrigin(item, Origin) ? Origin : LibraryOriginFilter.All,
      FavoritesOnly = FavoritesOnly && settings.FavoriteWallpaperKeys.Contains(WallpaperLibraryState.KeyFor(item), StringComparer.OrdinalIgnoreCase),
      Search = item.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
        item.Path.Contains(term, StringComparison.CurrentCultureIgnoreCase) ? Search : ""
    };
  }
}
