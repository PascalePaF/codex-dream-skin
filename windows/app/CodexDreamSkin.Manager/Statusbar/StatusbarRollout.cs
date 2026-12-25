using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

/// <summary>Reads one verified desktop thread. File bytes, including an incomplete line, stay in the log.</summary>
internal sealed class StatusbarRollout
{
  private const int TailBudget = 4 * 1024 * 1024;
  private const int MaxLine = 1024 * 1024;
  private const int MaxBackfillBlocks = 16;
  private readonly string _file;
  private readonly string _thread;
  private long _offset;
  private long _backfillEnd;
  private int _backfillBlocks;
  private long _seenLength = -1;
  private readonly byte[] _fileSample = new byte[SHA256.HashSizeInBytes];
  private DateTime _seenCreation, _seenWrite;
  private bool _skipLine;
  private bool _accepted;
  public bool Accepted => _accepted;
  public RolloutStreamState State { get; private set; }

  public StatusbarRollout(string path, string thread) { _file = path; _thread = thread; State = new(thread); }

  public bool Poll(CancellationToken stop = default)
  {
    stop.ThrowIfCancellationRequested();
    FileStream stream;
    try { stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768); }
    catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
    {
      _seenLength = -1;
      _accepted = false;
      State = new(_thread);
      return false;
    }
    using (stream) return Poll(stream, stop);
  }

  private bool Poll(FileStream stream, CancellationToken stop)
  {
    var length = stream.Length;
    var creation = File.GetCreationTimeUtc(stream.SafeFileHandle);
    var write = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
    Span<byte> checkpoint = stackalloc byte[SHA256.HashSizeInBytes];
    bool continues = _seenLength >= 0 && length >= _seenLength && creation == _seenCreation;
    if (continues)
    {
      SampleFile(stream, _seenLength, checkpoint);
      continues = checkpoint.SequenceEqual(_fileSample);
    }
    if (continues && length == _seenLength && write == _seenWrite)
    {
      if (_accepted) Backfill(stream, stop);
      return _accepted;
    }
    bool reopen = !continues || length == _seenLength || length - _offset > TailBudget;
    if (reopen || !_accepted)
    {
      var earlier = _accepted && continues && length > _seenLength && length - _offset > TailBudget
        ? State.History.Snapshot() : null;
      _accepted = IsDesktopThread(stream, _thread);
      State = new(_thread);
      if (_accepted && earlier != null) State.History.HoldBeforeGap(earlier);
      _offset = Math.Max(0, length - TailBudget);
      _skipLine = _offset > 0;
      _backfillEnd = _offset;
      _backfillBlocks = 0;
      if (_skipLine) State.History.MarkPartial();
    }
    if (_accepted) ReadNewLines(stream, length);
    SampleFile(stream, length, _fileSample);
    _seenLength = length;
    _seenWrite = write;
    _seenCreation = creation;
    if (_accepted) Backfill(stream, stop);
    return _accepted;
  }

  // One earlier block per existing background poll, at most 64 MiB per open. No task,
  // file handle or payload buffer survives a poll. Each subsequent poll checks that
  // the stream still belongs to the same desktop thread before resuming this cursor.
  private void Backfill(FileStream stream, CancellationToken stop)
  {
    if (_backfillEnd <= 0 || _backfillBlocks >= MaxBackfillBlocks || !State.History.NeedsMeasurements) return;
    stop.ThrowIfCancellationRequested();
    int count = (int)Math.Min(_backfillEnd, TailBudget);
    long start = _backfillEnd - count;
    var buffer = ArrayPool<byte>.Shared.Rent(count);
    try
    {
      stream.Position = start;
      stream.ReadExactly(buffer, 0, count);
      var block = buffer.AsSpan(0, count);
      // Parse this window forwards so its newest valid measurement wins. Give the
      // leading fragment to the next (older) block only if the whole line can fit.
      int first = start == 0 ? 0 : block.IndexOf((byte)'\n') + 1;
      long nextEnd = start + (first <= MaxLine + 1 ? first : 0);
      var older = new RolloutStreamState(_thread);
      for (int offset = first; offset < count;)
      {
        stop.ThrowIfCancellationRequested();
        int size = block[offset..].IndexOf((byte)'\n');
        if (size < 0) break;
        if (size is > 0 and <= MaxLine) older.ObserveRecord(buffer.AsMemory(offset, size));
        offset += size + 1;
      }
      stop.ThrowIfCancellationRequested();
      State.History.RetainEarlierMeasurements(older.History.Snapshot());
      _backfillEnd = nextEnd;
      _backfillBlocks++;
    }
    finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
  }

  // A fast rewrite on NTFS can preserve both timestamps and length. Sample the header
  // and the end of the previously consumed bytes on the same open handle as the reader.
  internal static void SampleFile(FileStream stream, long length, Span<byte> digest)
  {
    const int prefix = 2048, suffix = 256;
    int head = (int)Math.Min(length, prefix);
    int tail = (int)Math.Min(length - head, suffix);
    Span<byte> sample = stackalloc byte[prefix + suffix];
    ReadSample(stream, sample[..head], 0);
    ReadSample(stream, sample.Slice(head, tail), length - tail);
    SHA256.HashData(sample[..(head + tail)], digest);
  }

  private static void ReadSample(FileStream stream, Span<byte> remaining, long offset)
  {
    while (!remaining.IsEmpty)
    {
      var count = RandomAccess.Read(stream.SafeFileHandle, remaining, offset);
      if (count == 0) throw new EndOfStreamException();
      remaining = remaining[count..];
      offset += count;
    }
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
        else if (_skipLine && consumed == 0 && _offset == _backfillEnd && relative <= MaxLine)
          _backfillEnd += relative + 1; // Recover the line straddling the initial tail boundary.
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
    var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(8192, maximum));
    try
    {
      stream.Position = 0;
      int read = 0, end = -1;
      while (read < maximum && end < 0)
      {
        if (read == buffer.Length)
        {
          var larger = ArrayPool<byte>.Shared.Rent(Math.Min(maximum, read * 2));
          buffer.AsSpan(0, read).CopyTo(larger);
          ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
          buffer = larger;
        }
        int chunk = stream.Read(buffer, read, Math.Min(buffer.Length, maximum) - read);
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
        (string.Equals(origin.GetString(), "Codex Desktop", StringComparison.OrdinalIgnoreCase) ||
         (origin.ValueEquals("codex_work_desktop") && payload.TryGetProperty("source", out var kind) &&
          kind.ValueKind == JsonValueKind.String && (kind.ValueEquals("vscode") || kind.ValueEquals("desktop")))) &&
        !(payload.TryGetProperty("thread_source", out var originKind) && originKind.ValueKind == JsonValueKind.String &&
          originKind.ValueEquals("subagent")) &&
        !(payload.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object &&
          (source.TryGetProperty("subagent", out _) || source.TryGetProperty("sub_agent", out _)));
    }
    catch (Exception error) when (error is JsonException or InvalidOperationException) { return false; }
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
        if (reader.ValueTextEquals("thread_source") && reader.Read())
        {
          if (reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("subagent")) return false;
          continue;
        }
        bool isId = reader.ValueTextEquals("id"), isOrigin = reader.ValueTextEquals("originator");
        bool isSource = reader.ValueTextEquals("source");
        if (!(isId || isOrigin || isSource)) continue;
        if (!reader.Read() || reader.TokenType != JsonTokenType.String) return false;
        if (isId) id = string.Equals(reader.GetString(), thread, StringComparison.OrdinalIgnoreCase);
        if (isOrigin) origin = reader.ValueTextEquals("Codex Desktop") || reader.ValueTextEquals("codex_work_desktop");
        if (isSource) desktop = reader.ValueTextEquals("vscode") || reader.ValueTextEquals("desktop");
      }
    }
    return meta && id && desktop && origin;
  }
}
