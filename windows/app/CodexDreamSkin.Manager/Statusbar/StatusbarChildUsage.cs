namespace CodexStatusbar;

internal sealed record StatusbarChildUsage(int Count, int Measured, long? Tokens, bool More);

internal static partial class StateDatabase
{
  private const int ChildLimit = 128;

  public static StatusbarChildUsage? ReadDirectChildren(string database, string parent)
  {
    if (!Guid.TryParseExact(parent, "D", out _)) return null;
    // Read only each direct edge and its numeric count. Missing child records and older schemas
    // are normal. The extra row distinguishes an exact count from a lower bound.
    var rows = Query(database, $"""
      SELECT e.child_thread_id, NULL, COALESCE(t.tokens_used, -1)
        FROM thread_spawn_edges e LEFT JOIN threads t ON t.id = e.child_thread_id
       WHERE e.parent_thread_id = $id AND e.child_thread_id <> e.parent_thread_id
       LIMIT {ChildLimit + 1}
      """, parent);
    return SummarizeChildren(rows);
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
