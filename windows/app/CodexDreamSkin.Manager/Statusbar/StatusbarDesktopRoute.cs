using System.Text.Json;

namespace CodexStatusbar;

// The last route belongs to an account, not a particular window. It is only
// evidence after checking the visible title, the window and the local index.
internal readonly record struct DesktopRoute(string Scope, string Id)
{
  internal static string? Parse(string? json)
  {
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
      return id;
    }
    catch (JsonException) { return null; }
    catch (InvalidOperationException) { return null; }
  }
}

internal static partial class StateDatabase
{
  internal static DesktopRoute? ReadDesktopRoute(string database, ReadHandle? reader = null)
  {
    // Do not fetch unrelated settings, use last activity timestamps, or
    // silently accept one account just because another row was malformed.
    const string sql = """
      SELECT CASE WHEN typeof(scope)='text' AND length(CAST(scope AS BLOB)) <= 160
                       AND instr(scope, char(0))=0 THEN scope END,
             CASE WHEN typeof(value)='text' AND length(CAST(value AS BLOB)) BETWEEN 1 AND 4096
                       AND instr(value, char(0))=0 THEN value END
        FROM settings
       WHERE scope GLOB 'electron-owner-atoms:?*' AND key='desktop-last-route-v1' COLLATE BINARY LIMIT 2
      """;
    var rows = QueryRows(database, sql, static statement => (Scope: ReadText(statement, 0), Value: ReadText(statement, 1)), reader: reader);
    return rows.Count == 1 && rows[0].Scope is { } owner && DesktopRoute.Parse(rows[0].Value) is { } id
      ? new DesktopRoute(owner, id) : null;
  }
}
