using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// A session cache only: original media, render results and disk budgets are
// untouched. A bounded worker queue prevents fast scrolling/filtering from
// creating an unbounded number of simultaneous shell/image decoders.
internal sealed class WallpaperThumbnailCache : IDisposable
{
  internal const int PixelLimit = 512;
  private const long BackgroundByteLimit = 12L * 1024 * 1024;
  private readonly object _sync = new();
  // One resident revision per normalized path. The LRU node retains the full
  // source identity so a revision change misses without scanning the cache.
  private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
  private readonly LinkedList<Key> _lru = new();
  private readonly Dictionary<Key, Job> _pending = new();
  private readonly LinkedList<Job> _queue = new();
  private readonly CancellationTokenSource _lifetime = new();
  private readonly CancellationToken _token;
  private readonly Func<WallpaperThumbnailSource, CancellationToken, BitmapSource?> _decode;
  private readonly Func<WallpaperItem, CancellationToken, Task<WallpaperItem>>? _recover;
  private readonly long _byteLimit;
  private readonly int _entryLimit, _workerLimit, _queueLimit;
  private int _workers, _peakWorkers, _peakPending, _decodes, _hits;
  private long _bytes, _residentLimit;
  private bool _disposed;

  internal WallpaperThumbnailCache(Func<WallpaperThumbnailSource, CancellationToken, BitmapSource?>? decode = null,
    long byteLimit = 48L * 1024 * 1024, int entryLimit = 512, int workers = 2, int queued = 512,
    Func<WallpaperItem, CancellationToken, Task<WallpaperItem>>? recover = null)
  {
    if (byteLimit < 1 || entryLimit < 1 || workers is < 1 or > 4 || queued < 1) throw new ArgumentOutOfRangeException(nameof(byteLimit));
    _residentLimit = _byteLimit = byteLimit; _entryLimit = entryLimit; _workerLimit = workers; _queueLimit = queued; _token = _lifetime.Token;
    _decode = decode ?? Decode;
    _recover = recover;
  }
  internal (long Bytes, int Entries, int Decodes, int Hits, int PeakWorkers, int PeakPending) Statistics
  { get { lock (_sync) return (_bytes, _entries.Count, _decodes, _hits, _peakWorkers, _peakPending); } }

  // Reclaim old pixels in the tray. Give the last visible rows precedence over
  // more recent speculative decodes. Batch analysis can still use the cache.
  internal void SetGalleryVisible(bool visible, IReadOnlyList<WallpaperThumbnailSource> nearest)
  {
    lock (_sync)
    {
      if (_disposed) return;
      _residentLimit = visible ? _byteLimit : Math.Min(_byteLimit, BackgroundByteLimit);
      if (_bytes <= _residentLimit) return;
      for (var i = nearest.Count - 1; i >= 0; i--)
        if (Lookup(Key.For(nearest[i])) is { } entry) Touch(entry);
      while (_bytes > _residentLimit) Remove(_lru.Last!.Value.Path);
    }
  }

  private void Touch(Entry entry) { _lru.Remove(entry.Node); _lru.AddFirst(entry.Node); }
  private Entry? Lookup(Key key) => _entries.TryGetValue(key.Path, out var entry) && entry.Node.Value == key ? entry : null;

  internal bool TryGet(WallpaperThumbnailSource source, out BitmapSource? image)
  {
    lock (_sync) return TryGetLocked(Key.For(source), out image);
  }
  private bool TryGetLocked(Key key, out BitmapSource? image)
  {
    image = null;
    if (_disposed || Lookup(key) is not { } entry) return false;
    Touch(entry); _hits++;
    image = entry.Image; return true;
  }
  internal Task<BitmapSource?> GetAsync(WallpaperThumbnailSource source, CancellationToken cancellation, bool priority = false)
  {
    cancellation.ThrowIfCancellationRequested();
    Task<BitmapSource?> result;
    lock (_sync)
    {
      if (_disposed) return Task.FromCanceled<BitmapSource?>(new CancellationToken(true));
      var key = Key.For(source);
      if (TryGetLocked(key, out var image)) return Task.FromResult(image);
      if (!_pending.TryGetValue(key, out var job))
      {
        // Prefer the latest viewport if an unusually fast sequence of filters
        // exhausted the finite queue. Running jobs are never duplicated/killed.
        if (_queue.Count >= _queueLimit)
        {
          var stale = _queue.Last!.Value; _queue.RemoveLast(); _pending.Remove(stale.Key); stale.Node = null;
          stale.Completion.TrySetCanceled();
        }
        job = new(key, source); _pending.Add(key, job);
        job.Node = priority ? _queue.AddFirst(job) : _queue.AddLast(job);
        _peakPending = Math.Max(_peakPending, _pending.Count);
      }
      else if (priority && job.Node is not null) { _queue.Remove(job.Node); job.Node = _queue.AddFirst(job); }
      result = job.Completion.Task;
      while (_workers < _workerLimit && _queue.Count > 0)
      { _workers++; _peakWorkers = Math.Max(_peakWorkers, _workers); _ = Task.Run(Work); }
    }
    return cancellation.CanBeCanceled ? result.WaitAsync(cancellation) : result;
  }
  internal void Prioritize(WallpaperThumbnailSource source)
  {
    lock (_sync)
      if (_pending.TryGetValue(Key.For(source), out var job) && job.Node is not null)
      { _queue.Remove(job.Node); job.Node = _queue.AddFirst(job); }
  }
  private async Task Work()
  {
    while (true)
    {
      Job job;
      lock (_sync)
      {
        if (_disposed || _queue.First is null) { _workers--; if (_disposed && _workers == 0) _lifetime.Dispose(); return; }
        job = _queue.First.Value; _queue.RemoveFirst(); job.Node = null; _decodes++;
      }
      try
      {
        _token.ThrowIfCancellationRequested();
        var source = job.Source;
        var image = _decode(source, _token);
        if (_recover is not null && source.Media is { } item && (image is null || WallpaperStill.Blank(image, _token)))
        {
          // Shell thumbnails may be missing or represent a black lead-in.
          // Only the same verified media resolver used for Apply may substitute a full frame.
          try
          {
            var still = await _recover(item, _token).ConfigureAwait(false);
            if (still.Kind == WallpaperKind.Image && !string.Equals(still.Path, source.Path, StringComparison.OrdinalIgnoreCase))
              image = _decode(WallpaperThumbnailSource.Read(still) with { DecodeLimit = source.DecodeLimit }, _token) ?? image;
          }
          catch (Exception error) when (WallpaperStill.Unavailable(error) || error is InvalidOperationException or ArgumentException)
          { /* A deliberately black picture with no alternate remains a valid thumbnail. */ }
          if (!source.MatchesFile()) image = null;
        }
        _token.ThrowIfCancellationRequested();
        if (image is not null && (!image.IsFrozen || image.PixelWidth > PixelLimit || image.PixelHeight > PixelLimit))
          throw new InvalidDataException("缩略图超出显示缓存的边界。");
        lock (_sync)
        {
          _pending.Remove(job.Key);
          if (!_disposed && image is not null) Remember(job.Key, image);
        }
        job.Completion.TrySetResult(image);
      }
      catch (OperationCanceledException) { lock (_sync) _pending.Remove(job.Key); job.Completion.TrySetCanceled(); }
      catch (Exception error) { lock (_sync) _pending.Remove(job.Key); job.Completion.TrySetException(error); }
    }
  }
  private void Remember(Key key, BitmapSource image)
  {
    var bytes = checked((long)image.PixelWidth * image.PixelHeight * Math.Max(4, (image.Format.BitsPerPixel + 7) / 8));
    if (bytes > _residentLimit) return;
    // Drop older versions of the same source so repeated edits do not consume
    // the entire hot cache. Already displayed cards keep their own image.
    Remove(key.Path);
    while (_entries.Count >= _entryLimit || _bytes + bytes > _residentLimit) Remove(_lru.Last!.Value.Path);
    _entries.Add(key.Path, new(image, bytes, _lru.AddFirst(key))); _bytes += bytes;
  }
  private void Remove(string path)
  {
    if (!_entries.Remove(path, out var entry)) return;
    _lru.Remove(entry.Node); _bytes -= entry.Bytes;
  }
  private static BitmapSource? Decode(WallpaperThumbnailSource source, CancellationToken cancellation)
  {
    if (source.Length < 0) return null;
    cancellation.ThrowIfCancellationRequested();
    if (!source.MatchesFile()) return null;
    var limit = Math.Clamp(source.DecodeLimit, 1, PixelLimit);
    var image = ShellThumbnail.GetSource(source.Path, limit, limit);
    cancellation.ThrowIfCancellationRequested();
    return source.MatchesFile() ? image : null;
  }
  public void Dispose()
  {
    lock (_sync)
    {
      if (_disposed) return;
      _disposed = true; _lifetime.Cancel();
      foreach (var job in _pending.Values) job.Completion.TrySetCanceled();
      _pending.Clear(); _queue.Clear(); _entries.Clear(); _lru.Clear(); _bytes = 0;
      if (_workers == 0) _lifetime.Dispose();
    }
  }
  private readonly record struct Key(string Path, long Length, long Modified, string Content, string? Movie)
  {
    internal static Key For(WallpaperThumbnailSource value) => new(System.IO.Path.GetFullPath(value.Path).ToUpperInvariant(),
      value.Length, value.LastWriteTimeUtc.Ticks, value.ContentIdentity?.ToUpperInvariant() ?? "", value.MovieIdentity);
  }
  private sealed record Entry(BitmapSource Image, long Bytes, LinkedListNode<Key> Node);
  private sealed class Job(Key key, WallpaperThumbnailSource source)
  {
    internal Key Key { get; } = key;
    internal WallpaperThumbnailSource Source { get; } = source;
    internal LinkedListNode<Job>? Node;
    internal TaskCompletionSource<BitmapSource?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }
}
