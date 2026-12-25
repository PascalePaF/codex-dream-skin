using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

/// <summary>Incrementally prices requests in one verified desktop rollout. Keeps only metering metadata.</summary>
internal sealed partial class StatusbarCostReader(string path, string thread)
{
  private const int ReadBudget = 4 * 1024 * 1024, MaxLine = 512 * 1024;
  internal const int MaxRequests = 262_144;
  // One fixed-size SHA-256 value per response, including old turns. An LRU
  // would bill late duplicates twice. Never retain raw response or turn IDs.
  private readonly record struct Key(long A, long B, long C, long D)
  {
    internal static Key Of(string id)
    {
      Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
      if (id.Length <= 96)
      {
        Span<byte> bytes = stackalloc byte[96 * 3];
        SHA256.HashData(bytes[..Encoding.UTF8.GetBytes(id, bytes)], hash);
      }
      else SHA256.HashData(Encoding.UTF8.GetBytes(id), hash);
      return new(BinaryPrimitives.ReadInt64BigEndian(hash), BinaryPrimitives.ReadInt64BigEndian(hash[8..]),
        BinaryPrimitives.ReadInt64BigEndian(hash[16..]), BinaryPrimitives.ReadInt64BigEndian(hash[24..]));
    }
  }
  private readonly record struct Plan(string? Model, string? Tier, string? Retention, string? Provider);
  private readonly Dictionary<Key, Plan> _turns = new();
  private readonly Queue<Key> _turnOrder = new();
  private readonly ResponseIndex _responses = new();
  private readonly SortedDictionary<string, StatusbarModelCost> _modelCosts = new(StringComparer.Ordinal);
  private long _offset, _length = -1, _latestTotal;
  private DateTime _created, _written;
  private readonly byte[] _fileSample = new byte[SHA256.HashSizeInBytes];
  private decimal _observedTokens;
  private string? _provider;
  private bool _verified, _skipLine, _waitingForAppend, _partial, _requestLimit, _missingUsage, _missingPrice, _assumedStandard, _recordedTier;
  private StatusbarApiCost _snapshot = StatusbarApiCost.Empty;
  private StatusbarPriceCatalog _prices = StatusbarPriceCatalog.Bundled;
  private volatile StatusbarApiCost _display = StatusbarApiCost.Empty;
  private CancellationTokenSource? _stop;
  private Task? _catchUp;
  private bool _resuming;
  private bool _modelsChanged;
  internal bool Idle => _catchUp is not { IsCompleted: false };

  internal bool TryResume(string file, string id)
  {
    if (!Idle || !string.Equals(thread, id, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(path, file, StringComparison.OrdinalIgnoreCase)) return false;
    _resuming = true;
    return true;
  }

  // The single source worker owns scheduling. A backlog gets a small, paced read independent
  // of the visual status timer. Only one worker can advance this file's cursor at a time.
  internal StatusbarApiCost ReadForDisplay(StatusbarPriceCatalog? prices = null)
  {
    // Keep every subtotal on one price sheet, including sessions restored from the reader cache.
    // A worker still reading the old rates must finish before its cursor can be reset.
    if (prices != null && !ReferenceEquals(prices, _prices))
    {
      if (!Idle)
      {
        Pause();
        return StatusbarApiCost.Empty with { CaughtUp = false };
      }
      if (!_prices.SameRates(prices)) Reset();
      _prices = prices;
    }
    if (_catchUp is { IsCompleted: false }) return _display;
    _stop?.Dispose();
    _stop = null;
    _display = Poll();
    if (!_display.CaughtUp && _offset < _length && !_waitingForAppend)
    {
      _stop = new();
      _catchUp = CatchUpAsync(_stop.Token);
    }
    return _display;
  }

  private async Task CatchUpAsync(CancellationToken cancellation)
  {
    try
    {
      do
      {
        await Task.Delay(100, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var before = _offset;
        _display = Poll();
        if (_offset == before) break;
      } while (!_display.CaughtUp && !cancellation.IsCancellationRequested);
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
  }

  internal void Pause()
  {
    var stop = _stop;
    if (stop == null) return;
    _stop = null;
    stop.Cancel();
    if (_catchUp is { IsCompleted: false } running)
      _ = running.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    else stop.Dispose();
  }

  internal StatusbarApiCost Poll()
  {
    try
    {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      long length = stream.Length;
      var created = File.GetCreationTimeUtc(stream.SafeFileHandle);
      var written = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
      if (_length >= 0 && (length < _length || _created != created ||
          (length == _length && _written != written) || !HasPreviousBytes(stream))) Reset();
      bool changedLength = length != _length;
      if (changedLength) StatusbarRollout.SampleFile(stream, length, _fileSample);
      if (!_resuming && !changedLength && (_offset == length || _waitingForAppend)) return _snapshot;
      _length = length; _created = created; _written = written;
      if ((_resuming || changedLength || !_verified) && !(_verified = StatusbarRollout.IsDesktopThread(stream, thread)))
      {
        Reset();
        _length = length; _created = created; _written = written;
        _waitingForAppend = true;
        return _snapshot;
      }
      _resuming = false;
      int count = (int)Math.Min(ReadBudget, length - _offset);
      if (count == 0) return _snapshot;
      var buffer = ArrayPool<byte>.Shared.Rent(count);
      try
      {
        stream.Position = _offset;
        int read = stream.ReadAtLeast(buffer.AsSpan(0, count), count, throwOnEndOfStream: false);
        int consumed = 0;
        _waitingForAppend = false;
        while (consumed < read)
        {
          int end = buffer.AsSpan(consumed, read - consumed).IndexOf((byte)'\n');
          if (end < 0)
          {
            // Leave a bounded, unfinished line on disk. Re-read it only when another block is available.
            if (_skipLine || read - consumed > MaxLine)
            {
              if (!_skipLine) ObserveOversize(buffer.AsSpan(consumed, read - consumed));
              _skipLine = true; consumed = read;
            }
            else _waitingForAppend = _offset + read == length;
            break;
          }
          if (!_skipLine)
          {
            if (end <= MaxLine) Observe(buffer.AsMemory(consumed, end));
            else ObserveOversize(buffer.AsSpan(consumed, end));
          }
          _skipLine = false;
          consumed += end + 1;
        }
        _offset += consumed;
      }
      finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
      bool caughtUp = _offset == length || _waitingForAppend;
      bool uncovered = _partial || (_latestTotal > 0 && _observedTokens != _latestTotal);
      // Completing an earlier response also invalidates subtotals even if
      // the number of distinct requests didn't change.
      var models = _modelsChanged ? _modelCosts.Values.ToArray() : _snapshot.ByModel;
      _modelsChanged = false;
      bool missing = _missingUsage || models.Any(m => m.MissingUsage > 0);
      return _snapshot = new(_responses.Count, models,
        _assumedStandard, _recordedTier, caughtUp, uncovered || missing, _missingPrice, missing) { RequestLimitReached = _requestLimit };
    }
    catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
    {
      Reset(); return _snapshot;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
      return (_resuming ? StatusbarApiCost.Empty : _snapshot) with { CaughtUp = false };
    }
  }

  // NTFS can give consecutive rewrites the same timestamps. Compare bytes on the opened
  // stream before returning an old total or advancing an existing cursor after an append.
  private bool HasPreviousBytes(FileStream stream)
  {
    Span<byte> sample = stackalloc byte[SHA256.HashSizeInBytes];
    StatusbarRollout.SampleFile(stream, _length, sample);
    return sample.SequenceEqual(_fileSample);
  }

  private void Reset()
  {
    _offset = 0; _length = -1; _latestTotal = 0;
    _turns.Clear(); _turnOrder.Clear(); _responses.Clear(); _modelCosts.Clear();
    _modelsChanged = false;
    _resuming = _verified = _skipLine = _waitingForAppend = _partial = _requestLimit = _missingUsage = _missingPrice = _assumedStandard = _recordedTier = false;
    _observedTokens = 0;
    _provider = null;
    _snapshot = StatusbarApiCost.Empty;
  }

  // Inspect the top-level discriminator before decoding anything else. User messages, tool output,
  // and event_msg.token_count (a second report of the same requests) do not enter this ledger.
  private enum Record { Other, Header, Turn, Usage }
  private static Record Kind(ReadOnlySpan<byte> line)
  {
    var reader = new Utf8JsonReader(line[..Math.Min(line.Length, 512)], isFinalBlock: false, state: default);
    while (reader.Read())
    {
      if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("type")) continue;
      if (!reader.Read() || reader.TokenType != JsonTokenType.String) break;
      if (reader.ValueTextEquals("token_usage_record")) return Record.Usage;
      if (reader.ValueTextEquals("turn_context")) return Record.Turn;
      return reader.ValueTextEquals("session_meta") ? Record.Header : Record.Other;
    }
    return Record.Other;
  }

  private void ObserveOversize(ReadOnlySpan<byte> prefix)
  {
    try
    {
      var kind = Kind(prefix);
      if (kind == Record.Usage) _partial = _missingUsage = true;
      if (kind == Record.Header) ReadProvider(prefix);
    }
    catch (Exception error) when (error is JsonException or InvalidOperationException) { }
  }

  private void Observe(ReadOnlyMemory<byte> line)
  {
    if (_requestLimit) return; // The displayed prefix is final until a reset.
    Record kind = Record.Other;
    try
    {
      kind = Kind(line.Span);
      if (kind == Record.Other) return;
      if (kind == Record.Header) { ReadProvider(line.Span); return; }
      using var doc = JsonDocument.Parse(line);
      var root = doc.RootElement;
      if (!Object(root, "payload", out var payload)) return;
      if (kind == Record.Turn)
      {
        if (Text(payload, "turn_id") is not { } turn) return;
        var turnKey = Key.Of(turn);
        if (!_turns.ContainsKey(turnKey))
        {
          if (_turnOrder.Count == 256) _turns.Remove(_turnOrder.Dequeue());
          _turnOrder.Enqueue(turnKey);
        }
        _turns[turnKey] = new(Text(payload, "model"), Text(payload, "service_tier"),
          Text(payload, "prompt_cache_retention"), Text(payload, "model_provider"));
        return;
      }
      if (Text(payload, "thread_id") is { } id && !string.Equals(id, thread, StringComparison.OrdinalIgnoreCase)) return;
      if (Text(payload, "response_id") is not { } response) { _partial = _missingUsage = true; return; }
      // Decode before committing a response ID. Even a parsed string can
      // still contain a malformed escape that fails on GetString.
      // The response model takes precedence over the model selected at the start of the turn.
      Plan plan = default;
      if (Text(payload, "turn_id") is { } turnId) _turns.TryGetValue(Key.Of(turnId), out plan);
      var model = Text(payload, "model") ?? plan.Model;
      var tier = Text(payload, "service_tier") ?? plan.Tier;
      var retention = Text(payload, "prompt_cache_retention") ?? plan.Retention;
      var provider = Text(payload, "model_provider") ?? plan.Provider ?? _provider;
      DateTimeOffset? when = root.TryGetProperty("timestamp", out var stamp) && stamp.ValueKind == JsonValueKind.String &&
        stamp.TryGetDateTimeOffset(out var time) ? time : null;
      var currentTotal = Object(payload, "thread_token_usage", out var cumulative) ? Number(cumulative, "total_tokens") : null;
      var usage = ReadUsage(payload);
      var pendingModel = usage.HasValue ? null : ModelKey(model);
      switch (_responses.Remember(Key.Of(response), pendingModel, out var completedModel))
      {
        case Admission.Duplicate: return;
        case Admission.Full: _partial = _requestLimit = true; return;
      }
      if (completedModel != null)
      {
        var previous = _modelCosts[completedModel];
        if (previous.Requests == 1) _modelCosts.Remove(completedModel);
        else _modelCosts[completedModel] = previous with {
          Requests = previous.Requests - 1, MissingUsage = previous.MissingUsage - 1 };
      }
      if (currentTotal.HasValue)
        _latestTotal = completedModel == null ? currentTotal.Value : Math.Max(_latestTotal, currentTotal.Value);
      if (usage is not { } valid) { CountRequest(pendingModel!, null, missingUsage: true); return; }
      _observedTokens += (decimal)valid.Input + valid.Output;
      var quote = provider == null || provider.Equals("openai", StringComparison.OrdinalIgnoreCase)
        ? _prices.Quote(model, tier, retention, when, valid.Input, valid.Cached, valid.Writes, valid.Output) : null;
      CountRequest(ModelKey(model), quote);
      if (quote == null) return;
      if (tier is null or "auto") _assumedStandard = true; else _recordedTier = true;
    }
    catch (Exception error) when (error is JsonException or InvalidOperationException)
    { if (kind == Record.Usage) _partial = _missingUsage = true; }
  }

  private readonly record struct Usage(long Input, long Cached, long? Writes, long Output);

  private static Usage? ReadUsage(JsonElement payload)
  {
    if (!Object(payload, "usage", out var usage)) return null;
    var input = Number(usage, "input_tokens"); var output = Number(usage, "output_tokens");
    var cached = Number(usage, "cached_input_tokens"); var writes = Number(usage, "cache_write_input_tokens");
    var reported = Number(usage, "total_tokens");
    if (input is not >= 0 || output is not >= 0 || cached is not >= 0 || cached > input ||
        writes < 0 || writes > input - cached || (writes == null && input != cached) ||
        (reported.HasValue && reported != (decimal)input.Value + output.Value)) return null;
    return new(input.Value, cached.Value, writes, output.Value);
  }

  private string ModelKey(string? model)
  {
    // Model names come from the local record. Bound both label length and the number of
    // rows, and keep arbitrary text and control characters out of the status popup.
    var key = model is { Length: > 0 and <= 96 } &&
      model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '/' or ':' or '+') ? model : "未知模型";
    if (_modelCosts.TryGetValue(key, out var row)) return row.Model;
    return _modelCosts.Count >= 64 ? "其他模型" : key;
  }

  private void CountRequest(string key, StatusbarCostRange? quote, bool missingUsage = false)
  {
    _modelCosts.TryGetValue(key, out var previous);
    bool noRate = !missingUsage && quote == null;
    _modelsChanged = true;
    _missingPrice |= noRate;
    _modelCosts[key] = new(key, previous.Requests + 1, previous.Low + (quote?.Low ?? 0),
      previous.High + (quote?.High ?? 0), previous.NoRate + (noRate ? 1 : 0),
      previous.MissingUsage + (missingUsage ? 1 : 0));
  }

  private void ReadProvider(ReadOnlySpan<byte> line)
  {
    // Model provider appears before embedded instructions in the desktop header. Never load this whole record.
    var reader = new Utf8JsonReader(line[..Math.Min(line.Length, 65536)], isFinalBlock: false, default);
    while (reader.Read())
    {
      if (reader.CurrentDepth != 2 || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("model_provider")) continue;
      if (reader.Read() && reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 192) _provider = reader.GetString();
      return;
    }
  }

  private static bool Object(JsonElement parent, string name, out JsonElement value) =>
    parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
  private static string? Text(JsonElement item, string name) =>
    item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
    value.GetString() is { Length: > 0 and <= 192 } text ? text : null;
  private static long? Number(JsonElement item, string name) => item.TryGetProperty(name, out var value) &&
    value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
