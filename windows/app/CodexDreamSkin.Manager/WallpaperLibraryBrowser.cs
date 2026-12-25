namespace CodexDreamSkin.Manager;

internal sealed record LibraryListing(LibraryScope Scope, (WallpaperItem Item, WallpaperThumbnailSource Source)[] Entries);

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
    CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    if (locate is not null) scope = scope.Include(settings, locate);
    var catalog = readCatalog(settings.LibraryPath, scope.Search, token);
    var references = ReadReferencesAsync(settings, scope.Search, token);
    await Task.WhenAll(catalog, references).ConfigureAwait(false);
    token.ThrowIfCancellationRequested();
    return await Task.Run(() =>
    {
      var members = WallpaperLibraryState.Filter(settings, catalog.Result.Concat(references.Result), scope.Group);
      var entries = LibraryQuery.Apply(members, scope.Kind, scope.Origin, scope.Sort, scope.FavoritesOnly, settings.FavoriteWallpaperKeys)
        .Select(item =>
        {
          token.ThrowIfCancellationRequested();
          return (item, WallpaperThumbnailSource.FromCatalog(item));
        }).ToArray();
      token.ThrowIfCancellationRequested();
      return new LibraryListing(scope, entries);
    }, token).ConfigureAwait(false);
  }

  public void Dispose() => Cancel();
}
