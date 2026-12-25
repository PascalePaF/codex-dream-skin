namespace CodexDreamSkin.Manager;

internal sealed partial class StatusbarCostReader
{
  private enum Admission { New, Duplicate, Full }

  // One reader owns this append-only index. Pages grow without rehashing
  // large arrays or copying old requests. A bucket can refer into ANY page,
  // so replaying a response from the first page never changes a subtotal.
  private sealed class ResponseIndex
  {
    private const int PageSize = 1024, BucketCount = 16384, ShardCount = 8;
    // Only unresolved requests carry a reference to their shared display
    // bucket. No token data, raw IDs, or additional per-response maps.
    private readonly record struct Entry(Key Hash, int Previous, string? PendingModel);
    private readonly List<Entry[]> _pages = new();
    private readonly int[]?[] _heads = new int[ShardCount][];
    internal int Count { get; private set; }

    internal Admission Remember(Key key, string? pendingModel, out string? completedModel)
    {
      completedModel = null;
      var hash = HashCode.Combine(key.A, key.B);
      var heads = _heads[(hash >>> 16) & (ShardCount - 1)] ??= new int[BucketCount];
      var bucket = hash & (BucketCount - 1);
      // One-based references reserve zero for the end of a chain. Compare
      // the whole digest, including on the final page at the hard limit.
      var head = heads[bucket];
      for (int link = head; link != 0;)
      {
        int index = link - 1;
        ref var entry = ref _pages[index / PageSize][index % PageSize];
        if (entry.Hash == key)
        {
          if (pendingModel != null || entry.PendingModel == null) return Admission.Duplicate;
          completedModel = entry.PendingModel;
          entry = entry with { PendingModel = null };
          return Admission.New;
        }
        link = entry.Previous;
      }
      if (Count == MaxRequests) return Admission.Full;
      if (Count % PageSize == 0) _pages.Add(new Entry[PageSize]);
      _pages[^1][Count % PageSize] = new(key, head, pendingModel);
      heads[bucket] = ++Count;
      return Admission.New;
    }

    internal void Clear()
    {
      _pages.Clear();
      Array.Clear(_heads);
      Count = 0;
    }
  }
}
