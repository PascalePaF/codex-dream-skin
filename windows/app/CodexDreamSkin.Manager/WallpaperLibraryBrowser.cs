namespace CodexDreamSkin.Manager;

internal sealed record LibraryEntry(string Key, WallpaperItem Item, WallpaperThumbnailSource Source);
internal sealed record LibraryListing(LibraryScope Scope, LibraryEntry[] Entries)
{
  internal LibraryGroupIndex? Index { get; init; }
}

// A single metadata snapshot for browsing. Never used for Apply, file
// operations or batch processing. Only group membership changes on this path.
internal sealed class LibraryGroupIndex(AppSettings settings, LibraryScope scope, LibraryEntry[] entries)
{
  // At most one result array per known group. Entries contain no pixels and
  // the number of member references is bounded by the library settings.
  private readonly Dictionary<string, LibraryEntry[]> _groups = new(StringComparer.Ordinal);
  // When the editor needs an unfiltered view, expire it with the grid index.
  internal LibraryGroupIndex? CompletePlaylist { get; set; }

  internal bool Matches(string libraryPath, LibraryScope destination) =>
    settings.LibraryPath == libraryPath && scope == (destination with { Group = scope.Group });

  internal LibraryListing Select(LibraryScope destination)
  {
    if (destination.Group == WallpaperLibraryState.AllGroupId) return new(destination, entries) { Index = this };
    if (!_groups.TryGetValue(destination.Group, out var subset))
    {
      var includes = WallpaperLibraryState.GroupMembership(settings, destination.Group);
      _groups.Add(destination.Group, subset = entries.Where(entry => includes(entry.Key)).ToArray());
    }
    return new(destination, subset) { Index = this };
  }
}

// Only the interactive browser supersedes older requests. Background checks,
// playlist reads and migrations have their own cancellation lifetimes.
internal sealed class WallpaperLibraryBrowser(
  Func<string, string?, CancellationToken, Task<IReadOnlyList<WallpaperItem>>> readCatalog,
  Func<IReadOnlyCollection<string>> workshopRoots, string nativeDataRoot, CancellationToken lifetime) : IDisposable
{
  private CancellationTokenSource? _request;

  internal Task<IReadOnlyList<WallpaperItem>> ReadCatalogAsync(string path, string? search, CancellationToken token) =>
    readCatalog(path, search, token);

  internal CancellationToken BeginRead()
  {
    Cancel();
    _request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    return _request.Token;
  }

  internal void Cancel()
  {
    var previous = _request;
    _request = null;
    if (previous is null) return;
    try { previous.Cancel(); }
    finally { previous.Dispose(); }
  }

  // ResolveAndPrune may remove missing references. Always pass a private
  // settings snapshot to this method, never the live manager configuration.
  internal Task<WallpaperItem[]> ReadReferencesAsync(AppSettings settings, string? search, CancellationToken token)
  {
    if (settings.WallpaperEngineImports.Count == 0 && settings.LocalWallpaperPaths.Count == 0)
      return Task.FromResult(Array.Empty<WallpaperItem>());
    return Task.Run(() => WallpaperEngineReferenceCatalog.ResolveAndPrune(settings.WallpaperEngineImports, search, out _,
        workshopRoots, nativeDataRoot, token)
      .Concat(WallpaperLibraryState.ResolveLocalReferences(settings, search)).ToArray(), token);
  }

  internal async Task<LibraryListing> ReadAsync(AppSettings settings, LibraryScope scope, WallpaperItem? locate,
    CancellationToken token, bool indexGroups = false)
  {
    token.ThrowIfCancellationRequested();
    if (locate is not null) scope = scope.Include(settings, locate);
    var catalog = readCatalog(settings.LibraryPath, scope.Search, token);
    var references = ReadReferencesAsync(settings, scope.Search, token);
    await Task.WhenAll(catalog, references).ConfigureAwait(false);
    token.ThrowIfCancellationRequested();
    return await Task.Run(() =>
    {
      // Keep the normal per-group size check for oversized directories. Do
      // not turn a valid small group into an over-limit "all" listing.
      var buildIndex = indexGroups && catalog.Result.Count <= WallpaperLibraryState.MaximumItems - references.Result.Length;
      var members = WallpaperLibraryState.Filter(settings, catalog.Result.Concat(references.Result),
        buildIndex ? WallpaperLibraryState.AllGroupId : scope.Group);
      var entries = LibraryQuery.Apply(members, scope.Kind, scope.Origin, scope.Sort, scope.FavoritesOnly, settings.FavoriteWallpaperKeys)
        .Select(item =>
        {
          token.ThrowIfCancellationRequested();
          return new LibraryEntry(WallpaperLibraryState.KeyFor(item), item, WallpaperThumbnailSource.FromCatalog(item));
        }).ToArray();
      token.ThrowIfCancellationRequested();
      return buildIndex ? new LibraryGroupIndex(settings, scope, entries).Select(scope) : new LibraryListing(scope, entries);
    }, token).ConfigureAwait(false);
  }

  public void Dispose() => Cancel();
}
