using System.Text.Json;

namespace CodexStatusbar;

// The last route belongs to an account, not a particular window. It is only
// evidence after checking the visible title, the window and the local index.
internal readonly record struct DesktopRoute(string Scope, string Id)
{
  internal static string? Parse(string? json) => Parse(json, out _);

  internal static string? Parse(string? json, out bool missing)
  {
    missing = false;
    if (string.IsNullOrEmpty(json) || json.Length > 4096) return null;
    try
    {
      using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 12 });
      if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
      string? id = null;
      foreach (var field in doc.RootElement.EnumerateObject())
      {
        if (!field.NameEquals("route")) continue;
        if (id != null || field.Value.ValueKind != JsonValueKind.String) return null;
        var route = field.Value.GetString();
        const string prefix = "/local/";
        if (route == null || route.Length != prefix.Length + 36 || !route.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(route.AsSpan(prefix.Length), "D", out var guid) || guid == Guid.Empty) return null;
        id = guid.ToString("D");
      }
      missing = id == null;
      return id;
    }
    catch (JsonException) { return null; }
    catch (InvalidOperationException) { return null; }
  }
}

internal enum DesktopRouteIssue { None, MultipleAccounts, Unavailable }
internal readonly record struct DesktopRouteSnapshot(DesktopRoute? Route, DesktopRouteIssue Issue = DesktopRouteIssue.None);

internal static partial class StateDatabase
{
  internal static DesktopRouteSnapshot ReadDesktopRoute(string database, ReadHandle? reader = null)
  {
    // A successful empty query returns a sentinel. A failed query returns no
    // rows. Only the former (or an older client with no database) is evidence
    // that a unique visible name can be used without a saved route.
    const string sql = """
      WITH routes(scope, value) AS (
        SELECT CASE WHEN typeof(scope)='text' AND length(CAST(scope AS BLOB)) <= 160
                         AND instr(scope, char(0))=0 THEN scope END,
               CASE WHEN typeof(value)='text' AND length(CAST(value AS BLOB)) BETWEEN 1 AND 4096
                         AND instr(value, char(0))=0 THEN value END
          FROM settings
         WHERE scope GLOB 'electron-owner-atoms:?*' AND key='desktop-last-route-v1' COLLATE BINARY LIMIT 2
      )
      SELECT scope, value FROM routes
      UNION ALL SELECT '', '' WHERE NOT EXISTS (SELECT 1 FROM routes)
      """;
    var rows = QueryRows(database, sql, static statement => (Scope: ReadText(statement, 0), Value: ReadText(statement, 1)), reader: reader);
    if (rows.Count > 1) return new(null, DesktopRouteIssue.MultipleAccounts);
    if (rows.Count == 0) return File.Exists(database) ? new(null, DesktopRouteIssue.Unavailable) : default;
    if (rows[0].Scope == "") return default;
    if (rows[0].Scope is not { } owner) return new(null, DesktopRouteIssue.Unavailable);
    var id = DesktopRoute.Parse(rows[0].Value, out var missing);
    if (missing) return default;
    return id == null ? new(null, DesktopRouteIssue.Unavailable) : new(new DesktopRoute(owner, id));
  }
}
