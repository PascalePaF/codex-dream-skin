using System.Buffers;
using System.Globalization;
using System.Text.Json;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

/// <summary>Reads only identity fields and a bounded tail of official numeric usage for direct children.</summary>
internal sealed class StatusbarChildContextReader(string[] sessions)
{
  private const int HeaderBudget = 8 * 1024, TailBudget = 128 * 1024;
  private readonly Dictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
  private string? _parent;
  private sealed record Entry(string Path, long Length, DateTime Creation, DateTime Written,
    string? Nickname, long? Used, long? Capacity);

  internal StatusbarChildContext Read(string parent, StateThreadRecord child, int order)
  {
    var unknown = new StatusbarChildContext($"子智能体 {order}");
    if (_parent != parent) { _parent = parent; _cache.Clear(); }
    try
    {
      foreach (var root in sessions)
      {
        var path = CodexStatusbarSource.ApprovedPath(root, child.RolloutPath, child.Id);
        if (path == null || !InsideSessions(root, path)) continue;
        var info = new FileInfo(path);
        if (!info.Exists) continue;
        var size = info.Length;
        var created = info.CreationTimeUtc;
        var changed = info.LastWriteTimeUtc;
        if (!_cache.TryGetValue(child.Id, out var entry) || entry.Path != path ||
            entry.Length != size || entry.Creation != created || entry.Written != changed)
        {
          var measurement = ReadFile(path, parent, child.Id);
          entry = new(path, size, created, changed, string.IsNullOrWhiteSpace(measurement?.Label) ? null : measurement.Label,
            measurement?.Used, measurement?.Capacity);
          if (_cache.Count >= 10) _cache.Clear();
          _cache[child.Id] = entry;
        }
        return new(entry.Nickname ?? unknown.Label, entry.Used, entry.Capacity);
      }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or
      ArgumentException or NotSupportedException or System.Security.SecurityException) { }
    return unknown;
  }

  private static bool InsideSessions(string root, string path)
  {
    // The configured sessions root itself may be a Windows profile junction. Reject links below
    // that approved root, including the rollout file. Refuse device paths and alternate data streams.
    var relative = Path.GetRelativePath(root, path);
    if (relative.Contains(':') || Path.IsPathRooted(relative)) return false;
    var parts = relative.Split(Path.DirectorySeparatorChar);
    if (parts.Length > 12 || parts.Any(p => p is "" or "." or "..")) return false;
    var current = root;
    foreach (var part in parts)
    {
      current = Path.Combine(current, part);
      if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return false;
    }
    return true;
  }

  private static StatusbarChildContext? ReadFile(string path, string parent, string child)
  {
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    var buffer = ArrayPool<byte>.Shared.Rent(TailBudget);
    try
    {
      int head = stream.ReadAtLeast(buffer.AsSpan(0, HeaderBudget), HeaderBudget, false);
      int newline = Array.IndexOf(buffer, (byte)'\n', 0, head);
      if (!ChildHeader(buffer.AsSpan(0, newline >= 0 ? newline : head), parent, child, out var nickname)) return null;
      long length = stream.Length;
      int count = (int)Math.Min(length, TailBudget);
      long offset = length - count;
      stream.Position = offset;
      count = stream.ReadAtLeast(buffer.AsSpan(0, count), count, false);
      var data = buffer.AsSpan(0, count);
      int end = data.LastIndexOf((byte)'\n');
      while (end > 0)
      {
        int previous = data[..end].LastIndexOf((byte)'\n');
        if (previous < 0 && offset > 0) break;
        var line = data[(previous + 1)..end];
        if (line.IndexOf("\"model_context_window\""u8) >= 0 && line.IndexOf("\"token_count\""u8) >= 0)
        {
          try
          {
            if (RequestWindow(line, out var used, out var limit))
              return new(nickname ?? "", used, limit);
          }
          catch (JsonException) { /* A malformed older line is not evidence of usage. */ }
        }
        end = previous;
      }
      return nickname == null ? null : new(nickname);
    }
    finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
  }

  private static bool ChildHeader(ReadOnlySpan<byte> line, string parent, string child, out string? nickname)
  {
    nickname = null;
    var reader = new Utf8JsonReader(line, isFinalBlock: false, state: default);
    bool payload = false, source = false, subagent = false, spawn = false;
    bool meta = false, id = false, linked = false, conflict = false, desktop = false, agent = false;
    while (reader.Read())
    {
      if (reader.TokenType != JsonTokenType.PropertyName) continue;
      if (reader.CurrentDepth == 1)
      {
        payload = reader.ValueTextEquals("payload");
        if (reader.ValueTextEquals("type") && reader.Read())
          meta = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("session_meta");
      }
      else if (payload && reader.CurrentDepth == 2)
      {
        source = reader.ValueTextEquals("source");
        if (reader.ValueTextEquals("id")) id = SameId(ref reader, child);
        else if (reader.ValueTextEquals("parent_thread_id")) { linked = true; conflict |= !SameId(ref reader, parent); }
        else if (reader.ValueTextEquals("originator")) desktop = reader.Read() && reader.TokenType == JsonTokenType.String &&
          (reader.ValueTextEquals("Codex Desktop") || reader.ValueTextEquals("codex_work_desktop"));
        else if (reader.ValueTextEquals("thread_source"))
        {
          if (reader.Read() && reader.TokenType == JsonTokenType.String)
          {
            bool expected = reader.ValueTextEquals("subagent");
            agent |= expected;
            conflict |= !expected;
          }
        }
        else if (reader.ValueTextEquals("agent_nickname") && reader.Read() && reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 192)
        {
          var name = reader.GetString()?.Trim();
          if (name is { Length: > 0 and <= 48 } &&
              !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)) nickname = name;
        }
      }
      else if (payload && source && reader.CurrentDepth == 3)
        subagent = reader.ValueTextEquals("subagent") || reader.ValueTextEquals("sub_agent");
      else if (payload && source && subagent && reader.CurrentDepth == 4)
        spawn = reader.ValueTextEquals("thread_spawn");
      else if (payload && source && subagent && spawn && reader.CurrentDepth == 5 && reader.ValueTextEquals("parent_thread_id"))
      {
        agent = linked = true;
        conflict |= !SameId(ref reader, parent);
      }
    }
    return meta && id && linked && !conflict && desktop && agent;
  }

  private static bool SameId(ref Utf8JsonReader reader, string expected) =>
    reader.Read() && reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length == 36 &&
    string.Equals(reader.GetString(), expected, StringComparison.OrdinalIgnoreCase);

  private static bool RequestWindow(ReadOnlySpan<byte> line, out long used, out long limit)
  {
    // Only event_msg.token_count.info.last_token_usage, paired with the capacity from the same
    // official event. Never substitute the session's cumulative total for an occupied window.
    used = limit = 0;
    bool eventRecord = false, tokenCount = false, payload = false, info = false, last = false;
    var reader = new Utf8JsonReader(line);
    while (reader.Read())
    {
      if (reader.TokenType != JsonTokenType.PropertyName) continue;
      switch (reader.CurrentDepth)
      {
        case 1:
          payload = reader.ValueTextEquals("payload");
          if (reader.ValueTextEquals("type") && reader.Read())
            eventRecord = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("event_msg");
          break;
        case 2 when payload:
          info = reader.ValueTextEquals("info");
          if (reader.ValueTextEquals("type") && reader.Read())
            tokenCount = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("token_count");
          break;
        case 3 when payload && info:
          last = reader.ValueTextEquals("last_token_usage");
          if (reader.ValueTextEquals("model_context_window")) limit = Number(ref reader);
          break;
        case 4 when payload && info && last:
          if (reader.ValueTextEquals("total_tokens")) used = Number(ref reader);
          break;
      }
    }
    return eventRecord && tokenCount && used > 0 && limit > 0;
  }

  private static long Number(ref Utf8JsonReader reader) =>
    reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var n) && n > 0 ? n : 0;
}
