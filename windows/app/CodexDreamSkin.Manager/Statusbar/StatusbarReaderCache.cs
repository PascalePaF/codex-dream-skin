namespace CodexDreamSkin.Manager;

// A single source worker owns the two most recently left conversations. Each
// reader retains numeric history and cursors, never an open file or log buffer.
// A resumed reader must still Poll and check the actual file before display.
internal sealed class StatusbarReaderCache
{
  private sealed record Entry(string Id, string Path, StatusbarRollout Metrics, StatusbarCostReader Costs);
  private readonly List<Entry> _paused = new(2);

  internal void Suspend(string? id, string? path, StatusbarRollout? metrics, StatusbarCostReader? costs)
  {
    costs?.Pause();
    if (id == null || path == null || metrics?.Accepted != true || costs == null) return;
    if (_paused.Count == 2) _paused.RemoveAt(0);
    _paused.Add(new(id, path, metrics, costs));
  }

  internal (StatusbarRollout?, StatusbarCostReader?) Open(string? id, string? path)
  {
    if (id == null || path == null) return (null, null);
    for (int i = 0; i < _paused.Count; i++)
    {
      var entry = _paused[i];
      if (entry.Id != id) continue;
      _paused.RemoveAt(i);
      if (string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase))
        return (entry.Metrics, entry.Costs.Idle ? entry.Costs : new StatusbarCostReader(path, id));
      break;
    }
    return (new StatusbarRollout(path, id), new StatusbarCostReader(path, id));
  }
}
