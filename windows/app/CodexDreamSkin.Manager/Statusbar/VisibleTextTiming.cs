using System.Text.Json;

namespace CodexStatusbar;

/// <summary>Interval between recorded turn-start and the first nonempty assistant text delta on the same turn.</summary>
internal sealed class VisibleTextTiming
{
  private string? _turn;
  private DateTimeOffset? _start;
  public long? Milliseconds { get; private set; }

  public void FollowTurn(string? turn)
  {
    if (turn == null || turn == _turn) return;
    _turn = turn;
    _start = null;
    Milliseconds = null;
  }

  // A malformed escape may throw on string access even after successful
  // document parsing. Leave an in-flight first-text clock available.
  public bool Observe(JsonElement record)
  {
    try { ObserveEvent(record); return true; }
    catch (Exception error) when (error is InvalidOperationException or JsonException) { return false; }
  }

  private void ObserveEvent(JsonElement record)
  {
    if (!record.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object ||
        !payload.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return;
    var turn = payload.TryGetProperty("turn_id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
    DateTimeOffset? stamp = record.TryGetProperty("timestamp", out var value) && value.ValueKind == JsonValueKind.String &&
      value.TryGetDateTimeOffset(out var time) ? time : null;

    switch (type.GetString())
    {
      case "task_started":
        Milliseconds = null;
        _turn = turn;
        _start = string.IsNullOrWhiteSpace(turn) ? null : stamp;
        break;
      case "agent_message_delta":
      case "agent_message_content_delta":
        if (_start is null || stamp is null || Milliseconds.HasValue || (turn != null && turn != _turn)) break;
        if (payload.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(delta.GetString()) && stamp >= _start)
          Milliseconds = (long)(stamp.Value - _start.Value).TotalMilliseconds;
        break;
      case "task_complete":
      case "turn_aborted":
        FollowTurn(turn);
        _start = null;
        break;
      case "item_completed":
        FollowTurn(turn);
        break;
    }

  }
}
