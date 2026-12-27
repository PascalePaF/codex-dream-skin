using System.Globalization;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

internal sealed record StatusbarSample(CodexStatusbarReading Reading, string Source)
{
  internal string? ConfirmedThreadId { get; init; }
  internal bool TemporarilyUnavailable { get; init; }
  internal long? IndexedTokens { get; init; }
}

/// <summary>Runs on a single worker while an official desktop window is in use.</summary>
internal sealed class CodexStatusbarSource : IDisposable
{
  private readonly string _sessions, _database;
  private readonly string[] _aliases;
  private readonly CodexIpcActiveThreadMonitor _ipc;
  private readonly CancellationToken _stop;
  private readonly StatusbarConversationResolver _resolver;
  private readonly StatusbarReaderCache _recent;
  internal StatusbarPriceCatalog Prices { get; set; } = StatusbarPriceCatalog.Bundled;
  private readonly StatusbarChildContextReader _childContexts;
  private StatusbarRollout? _reader;
  private StatusbarCostReader? _cost;
  private string? _thread, _path, _lastRoute, _indexedPath;
  private long? _total;
  private StatusbarChildUsage? _children;
  private DateTime _nextChildLookup;
  private bool _hadIpcSelection;
  private readonly Dictionary<string, DateTime> _otherThreads = new(StringComparer.OrdinalIgnoreCase);
  private DateTime _nextLookup;

  public CodexStatusbarSource(CancellationToken stop = default, StatusbarWindowEvidence? windows = null,
    StatusbarReaderCache? recent = null)
    : this(ProfileRoot(), new CodexIpcActiveThreadMonitor(), windows, recent)
  {
    _stop = stop;
    _ipc.Start();
  }

  private static string ProfileRoot()
  {
    var home = Environment.GetEnvironmentVariable("CODEX_HOME");
    return string.IsNullOrWhiteSpace(home)
      ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex") : home;
  }

  internal CodexStatusbarSource(string home, CodexIpcActiveThreadMonitor ipc, StatusbarWindowEvidence? windows = null,
    StatusbarReaderCache? recent = null)
  {
    var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(home));
    if (root.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("需要本机 Codex 数据目录。");
    _sessions = Path.Combine(root, "sessions");
    _database = Path.Combine(root, "state_5.sqlite");
    _resolver = new(root, _database, windows ?? new());
    _recent = recent ?? new();
    _ipc = ipc;
    _aliases = SessionAliases(_sessions);
    if (_aliases.Length == 0) throw new IOException("需要本机 Codex 数据目录。");
    _childContexts = new(_aliases);
  }

  internal StatusbarSample ReadForHeader(string? title, StatusbarWindowTarget? window = null)
  {
    var route = _ipc.GetStatus();
    var selection = _resolver.Resolve(title, route, window);
    if (selection.Thread is { } row)
    {
      var result = ReadCore(row.Id, row);
      bool stillSelected = _resolver.StillSelected(selection, title!, _ipc.GetStatus(), window);
      var after = _ipc.GetStatus();
      if (stillSelected && after.Version == route.Version && after.ActiveWindowCount == route.ActiveWindowCount)
        return result;
    }
    Clear();
    if (window.HasValue && selection.Waiting is { } reason) return new(new(), reason);
    if (window.HasValue && selection.Thread != null) return new(new(), "会话已变化，正在重新核对");
    return new(new(), string.IsNullOrWhiteSpace(title) && route.ActiveWindowCount > 1 ? "多个窗口正在显示会话" : "等待当前会话记录");
  }

  public StatusbarSample Read(string? visibleThreadId = null) => ReadCore(visibleThreadId, null);

  private StatusbarSample ReadCore(string? visibleThreadId, StateThreadRecord? indexed)
  {
    var route = _ipc.GetStatus();
    // The confirmed selection from this exact visible window also works before the first IPC broadcast.
    var visible = Guid.TryParseExact(visibleThreadId, "D", out var verified) ? verified.ToString("D") : null;
    var active = visible ?? route.ThreadId;
    if (route.ThreadId != null) _hadIpcSelection = true;
    if (!route.IsConnected) _hadIpcSelection = false;
    if (visible == null && (route.ActiveWindowCount > 1 || (route.IsConnected && active == null && _hadIpcSelection)))
    {
      Clear();
      return new(new(), route.ActiveWindowCount > 1 ? "多个窗口正在显示会话" : "等待当前会话");
    }
    // Prefer the active desktop thread. SQLite is strictly a labelled recency fallback.
    bool reselecting = active != _lastRoute;
    if (reselecting || (indexed != null && (_indexedPath != indexed.RolloutPath || _path == null)) ||
        DateTime.UtcNow >= _nextLookup)
    {
      var row = indexed ?? (active == null ? FindRecentDesktop() : StateDatabase.TryReadThread(_database, active));
      var id = active ?? row?.Id;
      // A SQLite read can momentarily return no row. When the visible thread id is still
      // confirmed, its previously checked local path can be revalidated directly on disk.
      var candidate = row == null && visible != null && visible == _thread && _reader?.Accepted == true
        ? _path : row?.RolloutPath;
      var path = ResolveRollout(candidate, id);
      if (id != _thread || !string.Equals(path, _path, StringComparison.OrdinalIgnoreCase))
      {
        var next = _recent.Open(id, path);
        _recent.Suspend(_thread, _path, _reader, _cost);
        (_reader, _cost) = next;
        _thread = id;
        _path = path;
        _children = null;
        _nextChildLookup = default;
      }
      // A failed path lookup must not commit a new ID over the old reader.
      _lastRoute = active;
      _indexedPath = row?.RolloutPath;
      _nextLookup = DateTime.UtcNow.AddSeconds(5);
      _total = row?.TokensUsed is > 0 ? row.TokensUsed : null;
    }
    if (indexed != null) _total = indexed.TokensUsed > 0 ? indexed.TokensUsed : null;
    bool ready;
    try { ready = _reader?.Poll(_stop) == true; }
    catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 or 170 or 1237)
    {
      // Only an actual share/byte-range lock, busy or retry response on the same verified
      // file can hold the display. Missing, replaced or malformed files follow the normal
      // empty path, as does a freshly selected thread that has never produced a reading.
      if (!reselecting && visible != null && visible == _thread && _reader?.Accepted == true)
        return new(new(), "会话记录暂不可用") { ConfirmedThreadId = visible, TemporarilyUnavailable = true };
      return new(new(), "会话记录暂不可用");
    }
    if (ready && _reader != null)
    {
      if (DateTime.UtcNow >= _nextChildLookup)
      {
        _nextChildLookup = DateTime.UtcNow.AddSeconds(20);
        _children = StateDatabase.ReadDirectChildren(_database, _thread!,
          (child, index) => _childContexts.Read(_thread!, child, index));
      }
      var reading = CodexStatusbarReading.From(_reader.State, _total) with
        { Children = _children, ApiCost = active != null ? _cost?.ReadForDisplay(Prices) : null };
      return new(reading, active == null ? "最近的桌面会话" : "当前会话") { ConfirmedThreadId = active };
    }
    _cost?.Pause();
    if (indexed != null && (_path == null || !File.Exists(_path)))
    {
      _nextLookup = default;
      return new(new(), "本地日志待同步") { IndexedTokens = _total };
    }
    // With no checked metadata a recency row could belong to Codex CLI or a background agent.
    return new(new(), "等待桌面会话记录");
  }

  private string? ResolveRollout(string? path, string? id)
  {
    foreach (var alias in _aliases)
    {
      var approved = ApprovedPath(alias, path, id);
      if (approved != null && File.Exists(approved)) return approved;
    }
    return FindByDate(id);
  }

  // Only the configured profile, its resolved disk root and an equivalent Windows profile junction
  // are eligible. No path supplied by a database row can introduce another trusted directory.
  internal static string[] SessionAliases(string sessions, string? profileAlias = null)
  {
    var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sessions };
    try
    {
      var physical = ResolveDirectory(sessions);
      if (physical.StartsWith(@"\\", StringComparison.Ordinal)) return [];
      aliases.Add(physical);
      profileAlias ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "sessions");
      if (Directory.Exists(profileAlias) && StringComparer.OrdinalIgnoreCase.Equals(ResolveDirectory(profileAlias), physical))
        aliases.Add(profileAlias);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
    return aliases.ToArray();
  }

  private static string ResolveDirectory(string path)
  {
    var full = Path.GetFullPath(path);
    var current = Path.GetPathRoot(full)!;
    foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
    {
      var dir = new DirectoryInfo(Path.Combine(current, part));
      current = dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)
        ? dir.ResolveLinkTarget(true)?.FullName ?? dir.FullName : dir.FullName;
      if (current.StartsWith(@"\\", StringComparison.Ordinal)) break;
    }
    return current;
  }

  internal static string? ApprovedPath(string root, string? candidate, string? thread)
  {
    if (!Guid.TryParseExact(thread, "D", out _) || string.IsNullOrWhiteSpace(candidate)) return null;
    try
    {
      // SQLite may use the Windows extended drive prefix. Never open a network path.
      if (candidate.StartsWith(@"\\?\", StringComparison.Ordinal) && candidate.Length >= 7 && candidate[5] == ':')
        candidate = candidate[4..];
      if (!Path.IsPathFullyQualified(candidate) || candidate.StartsWith(@"\\", StringComparison.Ordinal)) return null;
      var path = Path.GetFullPath(candidate);
      if (!path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
          StringComparison.OrdinalIgnoreCase)) return null;
      var name = Path.GetFileName(path);
      return name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith("-" + thread + ".jsonl", StringComparison.OrdinalIgnoreCase) ? path : null;
    }
    catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
  }

  private StateThreadRecord? FindRecentDesktop()
  {
    foreach (var row in StateDatabase.RecentThreads(_database))
    {
      var path = ResolveRollout(row.RolloutPath, row.Id);
      if (path == null) continue;
      if (path == _path && _reader?.Accepted == true) return row;
      try
      {
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_otherThreads.TryGetValue(path, out var checkedAt) && checkedAt == stamp) continue;
        if (StatusbarRollout.MatchesDesktopThread(path, row.Id)) return row;
        if (_otherThreads.Count >= 24) _otherThreads.Clear();
        _otherThreads[path] = stamp;
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    return null;
  }

  private string? FindByDate(string? id)
  {
    // Modern thread IDs are UUIDv7. An index row is normally available, so never scan every session.
    if (!Guid.TryParseExact(id, "D", out _) || id![14] != '7' ||
        !long.TryParse(id[..8] + id.Substring(9, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ms) ||
        ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return null;
    var day = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.Date;
    foreach (int shift in new[] { 0, -1, 1 })
    {
      var folder = Path.Combine(_sessions, day.AddDays(shift).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture));
      if (!Directory.Exists(folder)) continue;
      var match = Directory.EnumerateFiles(folder, "rollout-*-" + id + ".jsonl").FirstOrDefault();
      if (match != null) return match;
    }
    return null;
  }

  private void Clear()
  {
    _cost?.Pause();
    // A temporarily missing title must immediately hide all readings. Keep one reader bound
    // to its verified id and file so the same title can recover measured values outside the
    // rolling byte budget. Read replaces it before polling a different id or path.
    _lastRoute = null;
    _total = null;
    _children = null;
    _nextChildLookup = default;
    _nextLookup = default;
  }

  // The owner disposes this source immediately afterwards, closing IPC and
  // SQLite. A new source verifies the route and file again on restore.
  internal void PauseForHide() => _recent.Hide(_reader?.Accepted == true ? _cost : null);

  public void Dispose()
  {
    _cost?.Pause();
    _resolver.Dispose();
    _ipc.Dispose();
  }
}
