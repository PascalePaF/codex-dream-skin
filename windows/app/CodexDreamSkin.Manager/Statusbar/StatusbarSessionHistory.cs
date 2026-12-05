using System.Text.Json;

namespace CodexStatusbar;

internal readonly record struct TextSpeedSample(long Tokens, long DurationMs)
{
  public double PerSecond => Tokens * 1000d / DurationMs;
}

internal readonly record struct StatusbarRequestCache(long Input, long Cached)
{
  public double Percent => 100d * Cached / Input;
}

internal sealed record StatusbarSessionSnapshot(long Turns, long Steps, long Tools, bool Partial,
  long? RequestInput, long? RequestCached,
  IReadOnlyList<TextSpeedSample> Samples, IReadOnlyList<TextSpeedSample> ModelTurns, long? ToolMs)
{
  internal long? RequestOutput { get; init; }
  internal long? RequestReasoning { get; init; }
  internal StatusbarRequestCache? LastMeasuredCache { get; init; }
}

/// <summary>Numeric observations from this reader only. No message or tool contents are retained.</summary>
internal sealed class StatusbarSessionHistory
{
  private const int HistoryLimit = 14;
  private readonly Queue<TextSpeedSample> _speeds = new(HistoryLimit);
  private readonly Queue<TextSpeedSample> _modelTurns = new(HistoryLimit);
  private readonly Queue<string> _itemOrder = new();
  private readonly HashSet<string> _items = new(StringComparer.Ordinal);
  private readonly List<(long Start, long End)> _toolIntervals = new();
  private IReadOnlyList<TextSpeedSample> _history = Array.Empty<TextSpeedSample>();
  private IReadOnlyList<TextSpeedSample> _modelHistory = Array.Empty<TextSpeedSample>();
  private string? _turn, _modelTurn;
  private bool _started, _hasUntimedTools, _partial;
  private long _turns, _steps, _tools;
  private long? _requestInput, _requestCached, _requestOutput, _requestReasoning;
  private StatusbarRequestCache? _lastMeasuredCache;
  private StatusbarSessionSnapshot? _snapshot;

  public void MarkPartial()
  {
    if (_partial) return;
    _partial = true;
    _snapshot = null;
  }

  public void FollowTurn(string? id, bool started = false)
  {
    if (string.IsNullOrEmpty(id)) return;
    if (id != _turn)
    {
      _turn = id;
      _started = false;
      _hasUntimedTools = false;
      _toolIntervals.Clear();
      _snapshot = null;
    }
    if (!started || _started) return;
    _turns++;
    _started = true;
    _snapshot = null;
  }

  public void ObserveRequest(JsonElement usage)
  {
    var input = Number(usage, "input_tokens");
    var cached = Number(usage, "cached_input_tokens");
    if (cached > input || !input.HasValue) cached = null;
    var output = Number(usage, "output_tokens");
    var reasoning = Number(usage, "reasoning_output_tokens");
    if (reasoning > output || !output.HasValue) reasoning = null;
    // Empty notifications may precede actual usage during generation. A measured zero-hit
    // request still has a positive input count, so zero cached tokens remains a real update.
    if (input is not > 0 && output is not > 0) return;
    if (input == _requestInput && cached == _requestCached && output == _requestOutput && reasoning == _requestReasoning) return;
    if (input is > 0 && cached.HasValue) _lastMeasuredCache = new(input.Value, cached.Value);
    _requestInput = input;
    _requestCached = cached;
    _requestOutput = output;
    _requestReasoning = reasoning;
    _snapshot = null;
  }

  public void CompleteTurn(TpsTracker tracker)
  {
    if (!_started || _turn == _modelTurn || !tracker.TurnItemsComplete || tracker.TurnOutputTokens <= 0 ||
        tracker.TurnGenerationMs <= 0) return;
    var sample = new TextSpeedSample(tracker.TurnOutputTokens, tracker.TurnGenerationMs);
    if (sample.PerSecond > TpsRules.ImplausibleTps) return;
    _modelTurn = _turn;
    _modelHistory = AppendSample(_modelTurns, sample);
    _snapshot = null;
  }

  public void ObserveItem(JsonElement payload, JsonElement item, string type)
  {
    if (item.ValueKind != JsonValueKind.Object) return;
    long? start = Number(payload, "started_at_ms"), end = Number(payload, "completed_at_ms");
    var id = item.TryGetProperty("id", out var key) && key.ValueKind == JsonValueKind.String
      ? key.GetString() : null;
    if (id is not { Length: > 0 and <= 180 })
    {
      if (start == null || end == null) return;
      id = $"{type}/{start}/{end}";
    }
    var identity = _turn + "/" + id;
    if (!_items.Add(identity)) return;
    _itemOrder.Enqueue(identity);
    if (_itemOrder.Count > 512) _items.Remove(_itemOrder.Dequeue());
    _steps++;
    _snapshot = null;
    if (type == "AgentMessage" && Number(payload, "content_token_count") is long count && count > 0 &&
        start is not null && end > start)
    {
      // A completed text item's own official token count and timestamps are self-contained. This
      // remains an exact segment measurement when a long thread was opened in the middle of a turn.
      var sample = new TextSpeedSample(count, end.Value - start.Value);
      if (sample.PerSecond > TpsRules.ImplausibleTps) return;
      _history = AppendSample(_speeds, sample);
    }
    else if (type is "CommandExecution" or "FileChange" or "McpToolCall" or "WebSearch")
    {
      _tools++;
      if (!start.HasValue || !end.HasValue || end < start) _hasUntimedTools = true;
      else if (end > start && !_hasUntimedTools) AddToolInterval(start.Value, end.Value);
    }
  }

  private static IReadOnlyList<TextSpeedSample> AppendSample(Queue<TextSpeedSample> history, TextSpeedSample sample)
  {
    if (history.Count == HistoryLimit) history.Dequeue();
    history.Enqueue(sample);
    return history.ToArray();
  }

  internal void RetainEarlierMeasurements(StatusbarSessionSnapshot earlier)
  {
    foreach (var speed in earlier.Samples) _speeds.Enqueue(speed);
    foreach (var speed in earlier.ModelTurns) _modelTurns.Enqueue(speed);
    _history = earlier.Samples;
    _modelHistory = earlier.ModelTurns;
    _lastMeasuredCache = earlier.LastMeasuredCache;
    _snapshot = null;
  }

  private void AddToolInterval(long start, long end)
  {
    // Parallel tools overlap. Keep the ordered union instead of adding their wall times together.
    int index = 0;
    while (index < _toolIntervals.Count && _toolIntervals[index].End < start) index++;
    while (index < _toolIntervals.Count && _toolIntervals[index].Start <= end)
    {
      var old = _toolIntervals[index];
      start = Math.Min(start, old.Start);
      end = Math.Max(end, old.End);
      _toolIntervals.RemoveAt(index);
    }
    if (_toolIntervals.Count >= 512) { _hasUntimedTools = true; return; }
    _toolIntervals.Insert(index, (start, end));
  }

  public StatusbarSessionSnapshot Snapshot() => _snapshot ??= new(_turns, _steps, _tools, _partial,
    _requestInput, _requestCached, _history, _modelHistory,
    _started && !_hasUntimedTools && _toolIntervals.Count > 0 ? _toolIntervals.Sum(i => i.End - i.Start) : null)
    { RequestOutput = _requestOutput, RequestReasoning = _requestReasoning, LastMeasuredCache = _lastMeasuredCache };

  private static long? Number(JsonElement item, string name) =>
    item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
    value.TryGetInt64(out var count) && count >= 0 ? count : null;
}
