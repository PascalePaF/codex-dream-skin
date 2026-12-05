namespace CodexStatusbar;

internal sealed record StatusbarChildContext(string Label, long? Used = null, long? Capacity = null)
{
  internal double? Percent => Used is >= 0 && Capacity is > 0
    ? Math.Clamp(100d * Used.Value / Capacity.Value, 0, 100) : null;
}

internal sealed record StatusbarChildUsage(int Count, int Measured, long? Tokens, bool More)
{
  internal IReadOnlyList<StatusbarChildContext> Contexts { get; init; } = [];
}

internal static partial class StateDatabase
{
  private const int ChildLimit = 128;

  public static StatusbarChildUsage? ReadDirectChildren(string database, string parent,
    Func<StateThreadRecord, int, StatusbarChildContext>? context = null)
  {
    if (!Guid.TryParseExact(parent, "D", out _)) return null;
    // Read only each direct edge and its numeric count. Missing child records and older schemas
    // are normal. The extra row distinguishes an exact count from a lower bound.
    var select = $"""
      SELECT e.child_thread_id, t.rollout_path, COALESCE(t.tokens_used, -1)
        FROM (SELECT child_thread_id FROM thread_spawn_edges
               WHERE parent_thread_id = $id AND child_thread_id <> parent_thread_id LIMIT {ChildLimit + 1}) e
        LEFT JOIN threads t ON t.id = e.child_thread_id
      """;
    var rows = Query(database, select + " ORDER BY t.updated_at DESC, e.child_thread_id", parent,
      select + " ORDER BY e.child_thread_id DESC");
    var result = SummarizeChildren(rows);
    if (result == null || result.More || context == null) return result;
    return result with { Contexts = rows.Take(5).Select((child, i) => context(child, i + 1)).ToArray() };
  }

  internal static StatusbarChildUsage? SummarizeChildren(IReadOnlyList<StateThreadRecord> rows)
  {
    if (rows.Count == 0) return null;
    if (rows.Count > ChildLimit) return new(ChildLimit + 1, 0, null, true);
    int measured = 0;
    long? total = 0;
    foreach (var child in rows)
    {
      if (child.TokensUsed <= 0) continue;
      measured++;
      total = total.HasValue && child.TokensUsed <= long.MaxValue - total.Value ? total.Value + child.TokensUsed : null;
    }
    return new(rows.Count, measured, measured > 0 ? total : null, false);
  }
}
