namespace CodexDreamSkin.Manager;

// The manager owns the catalog, selection and shared cache. This coordinator
// owns viewport residency and per-card work on the catalog's dispatcher.
// Cancelling a scan stops new submissions without cancelling shared decodes.
internal sealed class LibraryThumbnails(WallpaperThumbnailCache cache, IReadOnlyList<WallpaperCard> catalog,
  IReadOnlyList<WallpaperCard> page, Func<WallpaperCard?> selection, CancellationToken lifetime, Action unavailable) : IDisposable
{
  private readonly Dictionary<WallpaperCard, (long Revision, Task Task, bool InWorker)> _pending = new();
  private readonly object _gate = new();
  private readonly HashSet<WallpaperCard> _viewport = new();
  private WallpaperCard[] _nearest = [];
  private readonly Queue<WallpaperCard> _queue = new();
  private TaskCompletionSource? _drained;
  private CancellationToken _scan;
  private int _workers;
  private bool _priority, _hidden, _gridHidden, _resumed, _disposed;
  private const int WarmLimit = 80, InitialCards = 12;
  private bool Inactive => _hidden || _gridHidden;
  // After the first trim, avoid decoding an entire small library again on
  // every restore. Keep the original pixel sizes for both budgets.
  private bool UseViewport(int count) => count > (_resumed ? InitialCards : WarmLimit);
  internal bool UsesViewport => UseViewport(catalog.Count);
  internal Task Ready { get; private set; } = Task.CompletedTask;

  // A 352px landscape thumbnail lets a 140-item library stay warm in the
  // 48 MiB cache. Preview and Apply always use the original media.
  internal static WallpaperThumbnailSource Source(WallpaperThumbnailSource source, int count) =>
    count > WarmLimit ? source with { DecodeLimit = 352 } : source;

  internal void Reuse(WallpaperCard card, int count)
  {
    if (!Inactive && !UseViewport(count) && card.Thumbnail is null && cache.TryGet(card.ThumbnailSource, out var cached))
      card.Thumbnail = cached;
  }

  internal void ReleaseSelection(WallpaperCard previous)
  {
    if (_hidden || (UsesViewport && !_viewport.Contains(previous))) previous.Thumbnail = null;
  }

  internal void WarmSelection(WallpaperCard card)
  {
    if (!_disposed && !_hidden && card.Thumbnail is null) _ = EnsureThumbnailAsync(card, priority: true);
  }

  // Keep the catalog, imports and active wallpaper live in the tray. Only
  // decode images for the library once it has a visible surface again.
  internal bool SetVisible(bool visible)
  {
    if (_disposed || _hidden == !visible) return false;
    _hidden = !visible;
    if (!visible)
    {
      lock (_gate) _queue.Clear();
      // The preview can still need the selected cover. Release all other WPF
      // bindings as well as cold cache entries, even for a single-page library.
      _resumed = true;
      foreach (var card in page)
        if (card.Thumbnail is not null && !ReferenceEquals(card, selection())) card.Thumbnail = null;
      cache.SetGalleryVisible(false, _nearest.Select(card => card.ThumbnailSource).ToArray());
      return false;
    }
    cache.SetGalleryVisible(true, []);
    if (selection() is { } selected) WarmSelection(selected);
    if (_gridHidden) return false;
    Warm(lifetime);
    return true;
  }

  // Settings and the expanded preview temporarily cover the grid. Suspend
  // prefetch without throwing out warm pixels during quick page switches.
  internal bool SetGridVisible(bool visible)
  {
    if (_disposed || _gridHidden == !visible) return false;
    _gridHidden = !visible;
    if (Inactive) { lock (_gate) _queue.Clear(); return false; }
    Warm(lifetime);
    return true;
  }

  internal void Warm(CancellationToken token, bool resetViewport = false)
  {
    if (_disposed) return;
    // The view scrolls a new group to the top. Never spend its first frame
    // warming cards near a previous scroll position shared by both groups.
    if (resetViewport) _nearest = [];
    if (_nearest.Length > 0)
    {
      var retained = page.ToHashSet();
      _nearest = _nearest.Where(retained.Contains).ToArray();
    }
    if (_nearest.Length == 0 && UsesViewport) _nearest = page.Take(InitialCards).ToArray();
    RefreshViewport();
    Schedule(token, priority: false);
  }

  internal void Prioritize(IReadOnlyList<WallpaperCard> cards)
  {
    if (_disposed || Inactive || cards.Count == 0 || (_nearest.SequenceEqual(cards) && !_scan.IsCancellationRequested)) return;
    _nearest = cards.Take(96).ToArray();
    RefreshViewport();
    Schedule(lifetime, priority: true);
  }

  private void RefreshViewport()
  {
    _viewport.Clear();
    _viewport.UnionWith(_nearest);
    if (!UsesViewport) return;
    foreach (var card in page)
      if (card.Thumbnail is not null && !ReferenceEquals(card, selection()) && !_viewport.Contains(card))
        card.Thumbnail = null;
  }

  // Each scroll replaces the unsent part of one list, even while two video
  // thumbnails are slow. Keep active decodes shared with selection and batch
  // color analysis. Rebind cache hits immediately, ahead of all disk work.
  private void Schedule(CancellationToken token, bool priority)
  {
    if (Inactive || token.IsCancellationRequested) return;
    for (var i = _nearest.Length - 1; i >= 0; i--)
    {
      var card = _nearest[i];
      if (card.Thumbnail is null && cache.TryGet(card.ThumbnailSource, out var image)) card.Thumbnail = image;
    }
    int start;
    lock (_gate)
    {
      _queue.Clear();
      _scan = token;
      _priority = priority;
      foreach (var card in _nearest) Enqueue(card);
      if (!UsesViewport)
        foreach (var card in page)
          if (!_viewport.Contains(card)) Enqueue(card);
      start = Math.Min(2 - _workers, _queue.Count);
      if (start == 0) return;
      _workers += start;
      _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
      Ready = _drained.Task;
    }
    for (var i = 0; i < start; i++) _ = WorkerAsync();

    void Enqueue(WallpaperCard card)
    {
      if (card.Thumbnail is not null || (priority && card.ThumbnailUnavailable)) return;
      // A selection may have requested this card independently. Attach a
      // worker to that task so Ready covers the row without starting it twice.
      if (_pending.TryGetValue(card, out var pending) && pending.Revision == card.ThumbnailRevision && pending.InWorker) return;
      _queue.Enqueue(card);
    }
  }

  private async Task WorkerAsync()
  {
    try
    {
      while (true)
      {
        WallpaperCard card;
        bool priority;
        lock (_gate)
        {
          if (_disposed || Inactive || _scan.IsCancellationRequested || _queue.Count == 0)
          {
            FinishWorker();
            return;
          }
          card = _queue.Dequeue();
          priority = _priority;
        }
        await EnsureThumbnailAsync(card, priority, inWorker: true);
      }
    }
    catch (Exception error)
    {
      lock (_gate)
      {
        _queue.Clear();
        _drained?.TrySetException(error);
        FinishWorker();
      }
    }
  }

  private void FinishWorker()
  {
    if (--_workers != 0) return;
    _queue.Clear();
    _drained?.TrySetResult();
    _drained = null;
  }

  private bool WantsPixels(WallpaperCard card) => ReferenceEquals(card, selection()) ||
    (!Inactive && (UsesViewport ? _viewport.Contains(card) : page.Contains(card)));

  internal Task EnsureThumbnailAsync(WallpaperCard card, bool priority = false, bool inWorker = false)
  {
    if (card.Thumbnail is not null) return Task.CompletedTask;
    var revision = card.ThumbnailRevision;
    lock (_gate)
    {
      if (_pending.TryGetValue(card, out var pending) && pending.Revision == revision)
      {
        if (inWorker) _pending[card] = (revision, pending.Task, true);
        if (priority) cache.Prioritize(card.ThumbnailSource);
        return pending.Task;
      }
      var task = LoadCardAsync(card.ThumbnailSource);
      if (!task.IsCompleted) _pending[card] = (revision, task, inWorker);
      return task;
    }

    async Task LoadCardAsync(WallpaperThumbnailSource source)
    {
      try
      {
        // A newer list scan may stop waiting, but unchanged cards can reuse the
        // same in-flight decode instead of starting all thumbnails over again.
        var thumbnail = await cache.GetAsync(source, lifetime, priority);
        if (_disposed || revision != card.ThumbnailRevision || !WantsPixels(card)) return;
        card.Thumbnail = thumbnail;
        card.ThumbnailUnavailable = thumbnail == null;
        if (selection() is { Thumbnail: null } selected && selected.Key.Equals(card.Key, StringComparison.OrdinalIgnoreCase) &&
            selected.ThumbnailSource.SameAs(card.ThumbnailSource)) selected.Thumbnail = thumbnail;
      }
      catch (OperationCanceledException) { }
      catch (Exception error) when (WallpaperStill.Unavailable(error) || error is ArgumentException or InvalidOperationException)
      {
        if (_disposed || revision != card.ThumbnailRevision || !WantsPixels(card)) return;
        card.ThumbnailUnavailable = true;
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
    _nearest = [];
    lock (_gate) { _queue.Clear(); _pending.Clear(); }
  }
}
