namespace CodexDreamSkin.Manager;

// The manager owns the catalog, selection and shared cache. This coordinator
// owns viewport residency and per-card work on the catalog's dispatcher.
// Cancelling a scan stops waiting for pixels without cancelling shared decodes.
internal sealed class LibraryThumbnails(WallpaperThumbnailCache cache, IReadOnlyList<WallpaperCard> catalog,
  IReadOnlyList<WallpaperCard> page, Func<WallpaperCard?> selection, CancellationToken lifetime, Action unavailable) : IDisposable
{
  private readonly Dictionary<WallpaperCard, (long Revision, Task Task)> _pending = new();
  private readonly object _gate = new();
  private readonly HashSet<WallpaperCard> _viewport = new();
  private bool _hidden, _disposed;
  private const int WarmLimit = 80;
  internal bool UsesViewport => catalog.Count > WarmLimit;
  internal Task Ready { get; private set; } = Task.CompletedTask;

  // A 352px landscape thumbnail lets a 140-item library stay warm in the
  // 48 MiB cache. Preview and Apply always use the original media.
  internal static WallpaperThumbnailSource Source(WallpaperThumbnailSource source, int count) =>
    count > WarmLimit ? source with { DecodeLimit = 352 } : source;

  internal void Reuse(WallpaperCard card, int count)
  {
    if (count <= WarmLimit && card.Thumbnail is null && cache.TryGet(card.ThumbnailSource, out var cached))
      card.Thumbnail = cached;
  }

  internal void ReleaseSelection(WallpaperCard previous)
  {
    if (UsesViewport && !_viewport.Contains(previous)) previous.Thumbnail = null;
  }

  internal void WarmSelection(WallpaperCard card)
  {
    if (!_disposed && !_hidden && card.Thumbnail is null) _ = LoadThumbnailsAsync([card], lifetime);
  }

  // Keep the catalog, imports and active wallpaper live in the tray. Only
  // decode images for the library once it has a visible surface again.
  internal bool SetVisible(bool visible)
  {
    if (_disposed || _hidden == !visible) return false;
    _hidden = !visible;
    if (!visible) return false;
    Warm(lifetime);
    return true;
  }

  internal void Warm(CancellationToken token)
  {
    if (UsesViewport)
    {
      _viewport.IntersectWith(page);
      if (_viewport.Count == 0) _viewport.UnionWith(page.Take(12));
      ClearDistantThumbnails();
    }
    else _viewport.Clear();
    Ready = _hidden ? Task.CompletedTask :
      LoadThumbnailsAsync(UsesViewport ? _viewport.ToArray() : page.ToArray(), token);
  }

  private async Task LoadThumbnailsAsync(IReadOnlyList<WallpaperCard> cards, CancellationToken token, bool priority = false)
  {
    try
    {
      var next = -1;
      await Task.WhenAll(Worker(), Worker());
      async Task Worker()
      {
        while (!_disposed && !_hidden)
        {
          token.ThrowIfCancellationRequested();
          var index = Interlocked.Increment(ref next);
          if (index >= cards.Count) return;
          var card = cards[index];
          if (UsesViewport && !_viewport.Contains(card) && !ReferenceEquals(card, selection())) continue;
          await EnsureThumbnailAsync(card, priority).WaitAsync(token);
        }
      }
    }
    catch (OperationCanceledException) { }
    catch (Exception error) when (error is IOException or ArgumentException or System.Runtime.InteropServices.ExternalException)
    { if (!_disposed && !token.IsCancellationRequested) unavailable(); }
  }

  internal void Prioritize(IReadOnlyList<WallpaperCard> cards)
  {
    if (_disposed || _hidden) return;
    if (UsesViewport && cards.Count > 0)
    {
      _viewport.Clear();
      _viewport.UnionWith(cards);
      ClearDistantThumbnails();
    }
    // The viewport includes neighboring rows. Warm pixels can be rebound synchronously on scroll.
    foreach (var card in cards.Take(96).Reverse())
    {
      if (card.Thumbnail is not null) continue;
      if (cache.TryGet(card.ThumbnailSource, out var cached)) { card.Thumbnail = cached; continue; }
      cache.Prioritize(card.ThumbnailSource);
      if (!UsesViewport) _ = EnsureThumbnailAsync(card, priority: true);
    }
    // Submit large viewports in pairs, checking membership again before each
    // decode. Fast page/scroll changes should not queue dozens of stale videos.
    if (UsesViewport && cards.Count > 0)
      Ready = LoadThumbnailsAsync(cards, lifetime, priority: true);
  }

  private void ClearDistantThumbnails()
  {
    foreach (var card in page)
      if (card.Thumbnail is not null && !ReferenceEquals(card, selection()) && !_viewport.Contains(card))
        card.Thumbnail = null;
  }

  internal Task EnsureThumbnailAsync(WallpaperCard card, bool priority = false)
  {
    if (card.Thumbnail is not null) return Task.CompletedTask;
    var revision = card.ThumbnailRevision;
    lock (_gate)
    {
      if (_pending.TryGetValue(card, out var pending) && pending.Revision == revision) return pending.Task;
      var task = LoadCardAsync(card.ThumbnailSource);
      if (!task.IsCompleted) _pending[card] = (revision, task);
      return task;
    }

    async Task LoadCardAsync(WallpaperThumbnailSource source)
    {
      try
      {
        // A newer list scan may stop waiting, but unchanged cards can reuse the
        // same in-flight decode instead of starting all thumbnails over again.
        var thumbnail = await cache.GetAsync(source, lifetime, priority);
        if (_disposed || revision != card.ThumbnailRevision || (UsesViewport &&
            !_viewport.Contains(card) && !ReferenceEquals(selection(), card))) return;
        card.Thumbnail = thumbnail;
        card.ThumbnailUnavailable = thumbnail == null;
        if (selection() is { Thumbnail: null } selected && selected.Key.Equals(card.Key, StringComparison.OrdinalIgnoreCase) &&
            selected.ThumbnailSource.SameAs(card.ThumbnailSource)) selected.Thumbnail = thumbnail;
      }
      catch (OperationCanceledException) { }
      catch (Exception error) when (WallpaperStill.Unavailable(error) || error is ArgumentException or InvalidOperationException)
      {
        if (!_disposed && revision == card.ThumbnailRevision) card.ThumbnailUnavailable = true;
        if (!_disposed && revision == card.ThumbnailRevision &&
            (catalog.Contains(card) || ReferenceEquals(card, selection())))
          unavailable();
      }
      finally
      {
        lock (_gate)
          if (_pending.TryGetValue(card, out var current) && current.Revision == revision) _pending.Remove(card);
      }
    }
  }

  public void Dispose()
  {
    _disposed = true;
    _viewport.Clear();
    lock (_gate) _pending.Clear();
  }
}
