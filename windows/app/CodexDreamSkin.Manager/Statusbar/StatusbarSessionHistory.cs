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
  internal bool LatestRequestHasCache => LastMeasuredCache is { } pair &&
    RequestInput == pair.Input && RequestCached == pair.Cached;
  internal TextSpeedSample? LatestModelRate { get; init; }
  internal bool ModelRateFromCurrentTurn { get; init; }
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
  private string? _turn, _modelTurn, _lastTextTurn, _lastRateTurn;
  private TextSpeedSample? _latestModelRate;
  private bool _newModelTiming, _newText;
  private bool _started, _hasUntimedTools, _partial;
  private long _turns, _steps, _tools;
  private long? _requestInput, _requestCached, _requestOutput, _requestReasoning;
  private StatusbarRequestCache? _lastMeasuredCache;
  private StatusbarSessionSnapshot? _snapshot;
  private StatusbarSessionSnapshot? _beforeGap;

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
      _newModelTiming = _newText = false;
      _hasUntimedTools = false;
      _toolIntervals.Clear();
      _snapshot = null;
    }
    if (!started || _started) return;
    _turns++;
    _started = true;
    _snapshot = null;
  }

  public void ObserveRequest(JsonElement usage, TpsTracker tracker, bool repeated = false)
  {
    var input = Number(usage, "input_tokens");
    var cached = Number(usage, "cached_input_tokens");
    if (repeated && input == _requestInput && !usage.TryGetProperty("cached_input_tokens", out _))
      cached = _requestCached;
    if (cached > input || !input.HasValue) cached = null;
    var output = Number(usage, "output_tokens");
    var reasoning = Number(usage, "reasoning_output_tokens");
    if (reasoning > output || !output.HasValue) reasoning = null;
    // Empty notifications may precede actual usage during generation. A measured zero-hit
    // request still has a positive input count, so zero cached tokens remains a real update.
    if (input is not > 0 && output is not > 0 && Number(usage, "total_tokens") is not > 0) return;
    if (!repeated && _newModelTiming && !_newText && output is > 0 && MeasuredTurn(tracker) is { } sample)
    {
      // The request supplies an official output count, but only the turn has a measured
      // union of model intervals. Never assign request tokens to a single reasoning item.
      _latestModelRate = sample;
      _lastRateTurn = _turn;
    }
    if (!repeated) _newModelTiming = _newText = false;
    if (input is > 0 && cached.HasValue) _lastMeasuredCache = new(input.Value, cached.Value);
    _requestInput = input;
    _requestCached = cached;
    _requestOutput = output;
    _requestReasoning = reasoning;
    _snapshot = null;
  }

  public void CompleteTurn(TpsTracker tracker)
  {
    if (!_started || _turn == _modelTurn || MeasuredTurn(tracker) is not { } sample) return;
    _modelTurn = _turn;
    _modelHistory = AppendSample(_modelTurns, sample);
    if (_lastTextTurn != _turn || _latestModelRate.HasValue)
    {
      _latestModelRate = sample;
      _lastRateTurn = _turn;
    }
    _snapshot = null;
  }

  private static TextSpeedSample? MeasuredTurn(TpsTracker tracker)
  {
    if (!tracker.TurnItemsComplete || tracker.TurnOutputTokens <= 0 || tracker.TurnGenerationMs <= 0) return null;
    var sample = new TextSpeedSample(tracker.TurnOutputTokens, tracker.TurnGenerationMs);
    return sample.PerSecond <= TpsRules.ImplausibleTps ? sample : null;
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
    var timedModel = type is "AgentMessage" or "Reasoning" && start is >= 0 && end > start &&
      TpsRules.NormalizeItemDuration(start.Value, end.Value) > 0;
    _newModelTiming |= timedModel;
    if (type == "AgentMessage" && timedModel && Number(payload, "content_token_count") is long count && count > 0)
    {
      // A completed text item's own official token count and timestamps are self-contained. This
      // remains an exact segment measurement when a long thread was opened in the middle of a turn.
      var sample = new TextSpeedSample(count, end!.Value - start!.Value);
      if (sample.PerSecond > TpsRules.ImplausibleTps) return;
      _history = AppendSample(_speeds, sample);
      _latestModelRate = null;
      _lastTextTurn = _turn;
      _newText = true;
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

  private bool HasSpeed => _history.Count > 0 || _modelHistory.Count > 0 || _latestModelRate.HasValue;
  internal bool NeedsMeasurements => !HasSpeed || !_lastMeasuredCache.HasValue;

  // Values retained across a large append are a display fallback only. They must not
  // prevent discovery of a newer request between the previous cursor and the live tail.
  internal void HoldBeforeGap(StatusbarSessionSnapshot earlier)
  {
    _beforeGap = earlier;
    _snapshot = null;
  }

  // Older windows can supply either missing measurement independently. Do not replay
  // old turns, totals, request clocks or partial usage into the live stream.
  internal void RetainEarlierMeasurements(StatusbarSessionSnapshot earlier)
  {
    if (!HasSpeed)
    {
      foreach (var speed in earlier.Samples) _speeds.Enqueue(speed);
      foreach (var speed in earlier.ModelTurns) _modelTurns.Enqueue(speed);
      _history = earlier.Samples;
      _modelHistory = earlier.ModelTurns;
      _latestModelRate = earlier.LatestModelRate;
    }
    _lastMeasuredCache ??= earlier.LastMeasuredCache;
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

  public StatusbarSessionSnapshot Snapshot()
  {
    if (_snapshot != null) return _snapshot;
    var previousSpeed = HasSpeed ? null : _beforeGap;
    return _snapshot = new(_turns, _steps, _tools, _partial,
      _requestInput, _requestCached, previousSpeed?.Samples ?? _history, previousSpeed?.ModelTurns ?? _modelHistory,
      _started && !_hasUntimedTools && _toolIntervals.Count > 0 ? _toolIntervals.Sum(i => i.End - i.Start) : null)
      { RequestOutput = _requestOutput, RequestReasoning = _requestReasoning,
        LastMeasuredCache = _lastMeasuredCache ?? _beforeGap?.LastMeasuredCache,
        LatestModelRate = _latestModelRate ?? previousSpeed?.LatestModelRate, ModelRateFromCurrentTurn = _turn != null && _lastRateTurn == _turn };
  }

  private static long? Number(JsonElement item, string name) =>
    item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
    value.TryGetInt64(out var count) && count >= 0 ? count : null;
}
