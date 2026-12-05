using System.Buffers;
using System.Text.Json;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

/// <summary>Reads one verified desktop thread. File bytes, including an incomplete line, stay in the log.</summary>
internal sealed class StatusbarRollout
{
  private const int TailBudget = 4 * 1024 * 1024;
  private const int MaxLine = 1024 * 1024;
  private readonly string _file;
  private readonly string _thread;
  private long _offset;
  private long _seenLength = -1;
  private DateTime _seenCreation, _seenWrite;
  private bool _skipLine;
  private bool _accepted;
  public bool Accepted => _accepted;
  public RolloutStreamState State { get; private set; } = new();

  public StatusbarRollout(string path, string thread) { _file = path; _thread = thread; }

  public bool Poll()
  {
    var info = new FileInfo(_file);
    if (!info.Exists)
    {
      _seenLength = -1;
      _accepted = false;
      State = new();
      return false;
    }
    var length = info.Length;
    var write = info.LastWriteTimeUtc;
    var creation = info.CreationTimeUtc;
    if (length == _seenLength && write == _seenWrite && creation == _seenCreation) return _accepted;
    using var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768);
    length = stream.Length;
    bool reopen = _seenLength < 0 || length < _seenLength || creation != _seenCreation ||
      (length == _seenLength && write != _seenWrite) || length - _offset > TailBudget;
    if (reopen || !_accepted)
    {
      var earlier = _accepted && creation == _seenCreation && length > _seenLength && length - _offset > TailBudget
        ? State.History.Snapshot() : null;
      _accepted = IsDesktopThread(stream, _thread);
      State = new();
      if (_accepted && earlier != null) State.History.RetainEarlierMeasurements(earlier);
      _offset = Math.Max(0, length - TailBudget);
      _skipLine = _offset > 0;
      if (_skipLine) State.History.MarkPartial();
    }
    if (_accepted) ReadNewLines(stream, length);
    _seenLength = length;
    _seenWrite = write;
    _seenCreation = creation;
    return _accepted;
  }

  private void ReadNewLines(FileStream stream, long length)
  {
    var count = checked((int)(length - _offset));
    if (count == 0) return;
    var buffer = ArrayPool<byte>.Shared.Rent(count);
    try
    {
      stream.Position = _offset;
      var read = stream.ReadAtLeast(buffer.AsSpan(0, count), count, throwOnEndOfStream: false);
      var consumed = 0;
      while (consumed < read)
      {
        int relative = buffer.AsSpan(consumed, read - consumed).IndexOf((byte)'\n');
        if (relative < 0)
        {
          if (_skipLine || read - consumed > MaxLine)
          { State.History.MarkPartial(); _skipLine = true; consumed = read; }
          break;
        }
        if (!_skipLine && relative is > 0 and <= MaxLine)
          State.ObserveRecord(buffer.AsMemory(consumed, relative));
        else if (relative > MaxLine && (_offset != 0 || consumed != 0)) State.History.MarkPartial();
        _skipLine = false;
        consumed += relative + 1;
      }
      _offset += consumed;
    }
    finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
  }

  internal static bool MatchesDesktopThread(string path, string thread)
  {
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    return IsDesktopThread(stream, thread);
  }

  internal static bool IsDesktopThread(FileStream stream, string thread)
  {
    // Session metadata can include a large instruction block. Read the first physical line only.
    var maximum = (int)Math.Min(MaxLine, stream.Length);
    if (maximum == 0) return false;
    var buffer = ArrayPool<byte>.Shared.Rent(maximum);
    try
    {
      stream.Position = 0;
      int read = 0, end = -1;
      while (read < maximum && end < 0)
      {
        int chunk = stream.Read(buffer, read, Math.Min(8192, maximum - read));
        if (chunk == 0) break;
        end = Array.IndexOf(buffer, (byte)'\n', read, chunk);
        read += chunk;
      }
      if (end < 0 && stream.Length > read) return IdentifyLargeHeader(buffer.AsSpan(0, read), thread);
      using var doc = JsonDocument.Parse(buffer.AsMemory(0, end < 0 ? read : end));
      var root = doc.RootElement;
      return root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("session_meta") &&
        root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
        string.Equals(id.GetString(), thread, StringComparison.OrdinalIgnoreCase) &&
        payload.TryGetProperty("originator", out var origin) && origin.ValueKind == JsonValueKind.String &&
        string.Equals(origin.GetString(), "Codex Desktop", StringComparison.OrdinalIgnoreCase) &&
        !(payload.TryGetProperty("thread_source", out var originKind) && originKind.ValueKind == JsonValueKind.String &&
          originKind.ValueEquals("subagent")) &&
        !(payload.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object &&
          (source.TryGetProperty("subagent", out _) || source.TryGetProperty("sub_agent", out _)));
    }
    catch (JsonException) { return false; }
    finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
  }

  // Large session headers can end with megabytes of instructions and tool definitions. The
  // identifying fields are near the beginning. Accept only an explicitly desktop, non-agent root.
  private static bool IdentifyLargeHeader(ReadOnlySpan<byte> prefix, string thread)
  {
    var reader = new Utf8JsonReader(prefix, isFinalBlock: false, state: default);
    bool meta = false, id = false, desktop = false, origin = false, payload = false;
    while (reader.Read())
    {
      if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName)
      {
        payload = reader.ValueTextEquals("payload");
        if (reader.ValueTextEquals("type") && reader.Read())
          meta = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("session_meta");
      }
      else if (payload && reader.CurrentDepth == 2 && reader.TokenType == JsonTokenType.PropertyName)
      {
        bool isId = reader.ValueTextEquals("id"), isOrigin = reader.ValueTextEquals("originator");
        bool isSource = reader.ValueTextEquals("source");
        if (!(isId || isOrigin || isSource)) continue;
        if (!reader.Read() || reader.TokenType != JsonTokenType.String) return false;
        if (isId) id = string.Equals(reader.GetString(), thread, StringComparison.OrdinalIgnoreCase);
        if (isOrigin) origin = reader.ValueTextEquals("Codex Desktop");
        if (isSource) desktop = reader.ValueTextEquals("vscode") || reader.ValueTextEquals("desktop");
      }
      if (meta && id && desktop && origin) return true;
    }
    return false;
  }
}
