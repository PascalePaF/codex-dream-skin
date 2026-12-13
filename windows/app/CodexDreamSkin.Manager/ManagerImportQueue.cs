using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

// One application-owned worker. Closing a picker never cancels this queue.
// Outstanding requests remain on disk until their library commit succeeds;
// after a crash they can safely repeat cache preparation and idempotent import.
internal sealed class ManagerImportQueue : IAsyncDisposable
{
  internal const int MaximumJobs = 4096;
  internal const int MaximumManifestBytes = 8 * 1024 * 1024;
  private static readonly JsonSerializerOptions JsonOptions = new()
  { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 12 };
  private readonly string _path, _directory;
  // Preparing media can be expensive. One preparation yields a short-lived
  // commit operation, invoked separately for every requested destination.
  internal delegate Task<string> Commit(WallpaperImportRequest request, IProgress<string> progress, CancellationToken token);
  private readonly Func<WallpaperEngineItem, IProgress<string>, CancellationToken, Task<Commit>> _prepare;
  private readonly SemaphoreSlim _gate = new(1, 1), _wake = new(0, 1);
  private readonly CancellationTokenSource _lifetime = new();
  private readonly object _startGate = new();
  private readonly List<Job> _jobs = new();
  private readonly HashSet<string> _targets = new(StringComparer.Ordinal);
  private IReadOnlyList<string> _completedTargets = Array.Empty<string>();
  private IReadOnlyList<WallpaperImportFailure>? _failures;
  private Task? _initialization, _worker, _stop;
  private FileStream? _lease;
  private string? _baselineHash;
  private bool _baselineExists, _stopping, _stopped, _disposed;
  private int _completed, _cancelled;
  private Job? _active;
  private CancellationTokenSource? _activeCancellation;
  private TaskCompletionSource? _activeFinished;
  private string _stage = "", _fatalError = "";
  private WallpaperImportQueueSnapshot _snapshot = WallpaperImportQueueSnapshot.Empty;
  internal WallpaperImportQueueSnapshot Snapshot => Volatile.Read(ref _snapshot);
  internal event EventHandler<WallpaperImportQueueSnapshot>? StatusChanged;

  internal ManagerImportQueue(string path, Func<WallpaperImportRequest, IProgress<string>, CancellationToken, Task> process)
    : this((_, _, _) => Task.FromResult<Commit>(async (request, progress, token) =>
    {
      await process(request, progress, token).ConfigureAwait(false);
      return request.TargetGroupId ?? "壁纸库";
    }), path) { }

  internal ManagerImportQueue(Func<WallpaperEngineItem, IProgress<string>, CancellationToken, Task<Commit>> prepare, string path)
  {
    _path = Path.GetFullPath(path);
    _directory = Path.GetDirectoryName(_path) ?? throw new ArgumentException("导入队列目录无效。", nameof(path));
    _prepare = prepare;
  }

  internal Task InitializeAsync()
  {
    lock (_startGate)
    {
      if (_initialization is not null) return _initialization;
      if (_stopping || _stopped || _disposed) return Task.FromException(new InvalidOperationException("导入队列已停止。"));
      return _initialization = InitializeCoreAsync();
    }
  }

  private async Task InitializeCoreAsync()
  {
    try
    {
      var restored = await Task.Run(ReadState).ConfigureAwait(false);
      await _gate.WaitAsync().ConfigureAwait(false);
      try
      {
        _jobs.AddRange(restored); Publish();
        if (!_stopping) _worker = Task.Run(RunAsync);
      }
      finally { _gate.Release(); }
      Wake();
    }
    catch (Exception error)
    {
      _fatalError = error.Message; _stopped = true; Publish();
      _lease?.Dispose(); _lease = null;
      throw;
    }
  }

  internal async Task<WallpaperImportSubmission> EnqueueAsync(IEnumerable<WallpaperEngineItem> items,
    string? targetGroupId, CancellationToken token = default)
  {
    token.ThrowIfCancellationRequested();
    var requests = items.Take(MaximumJobs + 1).Select(item => new WallpaperImportRequest(ValidateItem(item), ValidateGroup(targetGroupId))).ToArray();
    if (requests.Length > MaximumJobs) throw new InvalidDataException($"一次最多添加 {MaximumJobs} 个导入任务。");
    return await SubmitAsync(requests, token).ConfigureAwait(false);
  }

  internal Task<WallpaperImportSubmission> RetryFailedAsync() => SubmitAsync(null, CancellationToken.None);

  private void EnsureAccepting()
  {
    if (_stopping || _stopped || _disposed) throw new InvalidOperationException("导入队列正在停止，暂时无法添加任务。");
  }

  internal async Task ClearFailedAsync()
  {
    await InitializeAsync().ConfigureAwait(false);
    await _gate.WaitAsync().ConfigureAwait(false);
    try
    {
      EnsureAccepting();
      if (!_jobs.Any(job => job.Error is not null)) return;
      await PersistAsync(includeFailures: false).ConfigureAwait(false);
      _jobs.RemoveAll(job => job.Error is not null);
      _failures = null; Publish();
    }
    finally { _gate.Release(); }
  }

  private async Task<WallpaperImportSubmission> SubmitAsync(WallpaperImportRequest[]? requests, CancellationToken token)
  {
    await InitializeAsync().WaitAsync(token).ConfigureAwait(false);
    await _gate.WaitAsync(token).ConfigureAwait(false);
    var pending = new List<Task<WallpaperImportResult>>();
    var changes = new List<(Job Job, bool Added, string? OldError, WallpaperImportRequest OldRequest)>();
    var duplicate = 0;
    try
    {
      EnsureAccepting();
      // Capture retry candidates under the same lock as the mutation. A change
      // in the selected library group never redirects a previous request.
      requests ??= _jobs.Where(job => job.Error is not null).Select(job => job.Request).ToArray();
      var seen = new HashSet<Destination>();
      var existingJobs = _jobs.Where(job => !job.CancelRequested).ToDictionary(job => job.Destination);
      var wasIdle = !Snapshot.IsBusy;
      foreach (var request in requests)
      {
        var key = Destination.For(request);
        if (!seen.Add(key)) { duplicate++; continue; }
        existingJobs.TryGetValue(key, out var existing);
        if (existing is not null && existing.Error is null)
        { duplicate++; pending.Add(existing.Completion.Task); continue; }
        if (existing is not null)
        {
          changes.Add((existing, false, existing.Error, existing.Request));
          existing.Error = null; existing.Request = request; existing.NewCompletion(); pending.Add(existing.Completion.Task);
        }
        else
        {
          if (_jobs.Count >= MaximumJobs) throw new InvalidDataException("未完成的导入任务太多，请先处理或取消现有任务。");
          var job = new Job(request); _jobs.Add(job); changes.Add((job, true, null, request)); pending.Add(job.Completion.Task);
        }
      }
      token.ThrowIfCancellationRequested();
      if (changes.Count > 0)
      {
        _failures = null; Publish();
        await PersistAsync().ConfigureAwait(false);
        if (wasIdle) { _targets.Clear(); _completedTargets = Array.Empty<string>(); }
        Publish();
      }
    }
    catch
    {
      foreach (var change in changes)
      {
        if (change.Added) _jobs.Remove(change.Job);
        else { change.Job.Request = change.OldRequest; change.Job.Error = change.OldError; change.Job.Finish(change.Job.Failed()); }
      }
      _failures = null; Publish(); throw;
    }
    finally { _gate.Release(); }
    Wake();
    return new(new(changes.Count, duplicate), AggregateAsync(pending.ToArray()));
  }

  internal async Task CancelAsync(Func<WallpaperImportRequest, bool>? predicate = null)
  {
    await InitializeAsync().ConfigureAwait(false);
    Task? cleanup = null;
    await _gate.WaitAsync().ConfigureAwait(false);
    try
    {
      var remove = _jobs.Where(job => predicate?.Invoke(job.Request) ?? job.Error is null).ToArray();
      if (remove.Length == 0) return;
      foreach (var job in remove)
      {
        if (ReferenceEquals(job, _active))
        {
          // Keep its completion pending until the processor confirms whether
          // the final library commit already won the cancellation race.
          job.CancelRequested = true; _activeCancellation?.Cancel(); cleanup = _activeFinished?.Task;
        }
        else { _jobs.Remove(job); job.Finish(new(0, Array.Empty<WallpaperImportFailure>(), true)); _cancelled++; }
      }
      _failures = null; await PersistAsync().ConfigureAwait(false); Publish();
    }
    finally { _gate.Release(); }
    if (cleanup is not null) await cleanup.ConfigureAwait(false);
  }

  internal Task StopAsync()
  { lock (_startGate) return _stop ??= StopCoreAsync(); }

  private async Task StopCoreAsync()
  {
    // Stop may be called without ever opening the import picker.
    Task? initialization;
    lock (_startGate) { _stopping = true; initialization = _initialization; }
    _lifetime.Cancel(); try { _activeCancellation?.Cancel(); } catch (ObjectDisposedException) { } Wake();
    if (initialization is not null)
      try { await initialization.ConfigureAwait(false); } catch { }
    if (_worker is not null) await _worker.ConfigureAwait(false);
    await _gate.WaitAsync().ConfigureAwait(false);
    try
    {
      foreach (var job in _jobs) job.Finish(new(0, Array.Empty<WallpaperImportFailure>(), true));
      if (_lease is not null) await PersistAsync().ConfigureAwait(false);
    }
    finally { _stopped = true; _stopping = false; Publish(); _gate.Release(); _lease?.Dispose(); _lease = null; }
  }

  private async Task RunAsync()
  {
    string? preparedFor = null;
    Commit? commit = null;
    try
    {
      while (!_lifetime.IsCancellationRequested)
      {
        Job? job;
        CancellationTokenSource? cancellation = null;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
          // Drain every target for this source before dropping its media. This
          // includes requests added while rendering or saving the first group.
          static bool Pending(Job candidate) => candidate.Error is null && !candidate.CancelRequested;
          job = preparedFor is null ? null : _jobs.FirstOrDefault(candidate => Pending(candidate) && candidate.Destination.Source == preparedFor);
          if (job is null)
          {
            preparedFor = null; commit = null;
            job = _jobs.FirstOrDefault(Pending);
          }
          if (job is not null && !_stopping)
          {
            _active = job; _stage = "正在准备";
            _activeCancellation = cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _activeFinished = new(TaskCreationOptions.RunContinuationsAsynchronously); Publish();
          }
          else job = null;
        }
        finally { _gate.Release(); }
        if (job is null) { await _wake.WaitAsync(_lifetime.Token).ConfigureAwait(false); continue; }
        string? failure = null, target = null; var cancelled = false;
        var preparing = true;
        try
        {
          var updates = new InlineProgress<string>(stage => UpdateStage(cancellation!, stage));
          await Task.Run(() =>
          {
            cancellation!.Token.ThrowIfCancellationRequested();
            SettingsStore.EnsureNoReparsePoints(job.Request.Item.MediaPath);
            if (!File.Exists(job.Request.Item.MediaPath)) throw new FileNotFoundException("工坊源文件暂时不可用。", job.Request.Item.MediaPath);
          }, cancellation!.Token).ConfigureAwait(false);
          if (commit is null)
          {
            commit = await _prepare(job.Request.Item, updates, cancellation!.Token).ConfigureAwait(false);
            preparedFor = job.Destination.Source;
          }
          cancellation!.Token.ThrowIfCancellationRequested();
          preparing = false;
          target = await commit(job.Request, updates, cancellation.Token).ConfigureAwait(false);
          // The processor's final operation is the atomic UI library commit.
          // Cancellation after it returns must not relabel that saved result.
        }
        catch (OperationCanceledException) when (cancellation!.IsCancellationRequested) { cancelled = true; }
        catch (Exception) when (cancellation!.IsCancellationRequested) { cancelled = true; }
        catch (Exception error) { failure = Short(error.Message, 2000); }
        WallpaperImportResult? result = null;
        Job[]? failures = null;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
          if (!cancelled && failure is null)
          {
            _jobs.Remove(job); _completed++;
            if (_targets.Add(target!)) _completedTargets = _targets.ToArray();
            result = new(1, Array.Empty<WallpaperImportFailure>(), false);
            await PersistAsync().ConfigureAwait(false);
          }
          else if (failure is not null && !job.CancelRequested)
          {
            // A missing source or failed render affects all current targets.
            // A library commit failure only affects that particular group.
            // Do not retain a preparation error for a later explicit retry.
            failures = preparing ? _jobs.Where(candidate => candidate.Error is null && !candidate.CancelRequested &&
              candidate.Destination.Source == job.Destination.Source).ToArray() : new[] { job };
            foreach (var failed in failures) failed.Error = failure;
            _failures = null;
            await PersistAsync(newFailures: failures).ConfigureAwait(false);
          }
          else if (!_stopping || job.CancelRequested)
          {
            _jobs.Remove(job); _cancelled++;
            result = new(0, Array.Empty<WallpaperImportFailure>(), true);
            await PersistAsync().ConfigureAwait(false);
          }
        }
        finally
        {
          _active = null; _stage = ""; _activeCancellation = null; cancellation!.Dispose();
          Publish();
          // Never strand the waiter of an already committed, detached job
          // when the subsequent queue write fails.
          if (result is not null) job.Finish(result);
          if (failures is not null) foreach (var failed in failures) failed.Finish(failed.Failed());
          _activeFinished?.TrySetResult(); _activeFinished = null; _gate.Release();
        }
      }
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    catch (Exception error)
    {
      await _gate.WaitAsync().ConfigureAwait(false);
      try
      {
        _fatalError = error.Message; _stopped = true;
        foreach (var job in _jobs) job.Finish(new(0, new[] { new WallpaperImportFailure(job.Request.Item.Name, _fatalError, job.Request.TargetGroupId) }, false));
        Publish();
      }
      finally { _gate.Release(); }
    }
  }

  private void UpdateStage(CancellationTokenSource attempt, string stage)
  {
    _ = UpdateStageAsync(attempt, stage);
  }
  private async Task UpdateStageAsync(CancellationTokenSource attempt, string stage)
  {
    try
    {
      await _gate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
      try
      {
        if (!ReferenceEquals(_activeCancellation, attempt) || _stopping) return;
        _stage = Short(stage, 512); Publish();
      }
      finally { _gate.Release(); }
    }
    catch (OperationCanceledException) { }
    catch (ObjectDisposedException) { }
  }
  private void Publish()
  {
    // UI progress can fire many times per second. A stable array also lets
    // the picker keep its current page and scroll position while rendering.
    _failures ??= _jobs.Where(job => job.Error is not null).Select(job => job.Failure!).ToArray();
    Notify(new(_jobs.Count(job => job.Error is null && !job.CancelRequested && !ReferenceEquals(job, _active)), _completed,
      _failures.Count, _cancelled, _active is not null, _stopping, _stopped,
      _active?.Request.Item.Name ?? "", _fatalError.Length > 0 ? _fatalError : _stage, _failures)
      { CompletedTargets = _completedTargets });
  }
  private void Notify(WallpaperImportQueueSnapshot snapshot)
  {
    Volatile.Write(ref _snapshot, snapshot);
    if (StatusChanged is not { } handlers) return;
    foreach (EventHandler<WallpaperImportQueueSnapshot> handler in handlers.GetInvocationList())
      try { handler(this, snapshot); } catch { /* Observers must not fail a durable import. */ }
  }
  private void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { } }

  private List<Job> ReadState()
  {
    SettingsStore.EnsureNoReparsePoints(_directory); Directory.CreateDirectory(_directory); SettingsStore.EnsureNoReparsePoints(_directory);
    var leasePath = Path.Combine(_directory, ".import-queue.lock"); SettingsStore.EnsureNoReparsePoints(leasePath);
    _lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    var bytes = ReadCurrent();
    _baselineExists = bytes is not null; _baselineHash = bytes is null ? null : Hash(bytes);
    if (bytes is null) return new();
    using (var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 })) CheckDuplicateKeys(document.RootElement);
    var stored = JsonSerializer.Deserialize<StoredState>(bytes, JsonOptions) ?? throw new InvalidDataException("导入队列记录无效。");
    if (stored.Version is not (1 or 2) || stored.Jobs is null || stored.Jobs.Count > MaximumJobs) throw new InvalidDataException("导入队列记录版本或大小无效。");
    var jobs = new List<Job>(); var keys = new HashSet<Destination>();
    foreach (var entry in stored.Jobs)
    {
      if (entry?.Request is null || entry.Error?.Length > 2000) throw new InvalidDataException("导入队列项目无效。");
      var request = new WallpaperImportRequest(ValidateItem(entry.Request.Item), ValidateGroup(entry.Request.TargetGroupId));
      var job = new Job(request) { Error = entry.Error };
      if (!keys.Add(stored.Version == 1 ? job.Destination with { GroupId = null } : job.Destination))
        throw new InvalidDataException("导入队列包含重复任务。");
      jobs.Add(job);
    }
    return jobs;
  }
  private async Task PersistAsync(bool includeFailures = true, Job[]? newFailures = null)
  {
    // The caller holds the queue gate throughout. Bound the write by serializing
    // one entry at a time, including escaping and the extra bytes for errors.
    await Task.Run(() =>
    {
      var bytes = Encode(includeFailures);
      if (bytes is null && newFailures is not null)
      {
        // Empty string still denotes a failed target and takes less space
        // than the original null. Never lose a retry because a trace was long.
        foreach (var failed in newFailures) failed.Error = "";
        bytes = Encode(includeFailures);
      }
      WriteState(bytes ?? throw new InvalidDataException("导入队列记录过大，无法安全保存。"));
    }).ConfigureAwait(false);
  }
  private byte[]? Encode(bool includeFailures)
  {
    using var output = new MemoryStream();
    using var writer = new Utf8JsonWriter(output);
    writer.WriteStartObject(); writer.WriteNumber(nameof(StoredState.Version), 2);
    writer.WriteStartArray(nameof(StoredState.Jobs));
    foreach (var job in _jobs)
    {
      if (job.CancelRequested || !includeFailures && job.Error is not null) continue;
      writer.WriteRawValue(job.Encoded, skipInputValidation: true);
      if (writer.BytesCommitted + writer.BytesPending + 2 > MaximumManifestBytes) return null;
    }
    writer.WriteEndArray(); writer.WriteEndObject(); writer.Flush();
    return output.ToArray();
  }
  private void WriteState(byte[] bytes)
  {
    var current = ReadCurrent();
    if ((current is not null) != _baselineExists || current is not null && Hash(current) != _baselineHash)
      throw new IOException("导入队列记录已被其他程序修改，请重新启动后继续。");
    var temporary = Path.Combine(_directory, ".import-queue-" + Guid.NewGuid().ToString("N") + ".tmp");
    try
    {
      SettingsStore.EnsureNoReparsePoints(_directory); SettingsStore.EnsureNoReparsePoints(temporary);
      using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
      { stream.Write(bytes); stream.Flush(flushToDisk: true); }
      SettingsStore.EnsureNoReparsePoints(_path); File.Move(temporary, _path, overwrite: true);
      _baselineExists = true; _baselineHash = Hash(bytes);
    }
    finally { if (File.Exists(temporary)) { SettingsStore.EnsureNoReparsePoints(temporary); File.Delete(temporary); } }
  }
  private byte[]? ReadCurrent()
  {
    SettingsStore.EnsureNoReparsePoints(_path);
    if (!File.Exists(_path)) return null;
    using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (stream.Length is <= 0 or > MaximumManifestBytes) throw new InvalidDataException("导入队列记录大小无效。");
    var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes); return bytes;
  }
  internal static string KeyFor(WallpaperEngineItem item) =>
    Path.GetFullPath(item.WorkshopRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "\n" + item.WorkshopId + "\n" +
    item.RelativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
  private static WallpaperEngineItem ValidateItem(WallpaperEngineItem item)
  {
    if (item is null || item.WorkshopId is not { Length: >= 1 and <= 32 } || !item.WorkshopId.All(char.IsAsciiDigit) ||
        string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 512 || item.Length < 0 ||
        (item.Kind is not (WallpaperKind.Scene or WallpaperKind.Video) && !WorkshopProjectedCover.IsProject(item)))
      throw new InvalidDataException("导入来源元信息无效。");
    static string Full(string value)
    {
      if (string.IsNullOrWhiteSpace(value) || value.Length > 32767 || !Path.IsPathFullyQualified(value) || value.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
        throw new InvalidDataException("导入来源路径无效。");
      return Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
    var root = Full(item.WorkshopRoot); var project = Full(item.ProjectDirectory); var media = Full(item.MediaPath);
    if (!string.Equals(project, Path.Combine(root, item.WorkshopId), StringComparison.OrdinalIgnoreCase) ||
        string.IsNullOrWhiteSpace(item.RelativePath) || item.RelativePath.Length > 1024 || Path.IsPathRooted(item.RelativePath) ||
        item.RelativePath.Split('/', '\\').Any(part => part is "" or "." or ".." || part.Contains(':')) ||
        !string.Equals(media, Path.GetFullPath(Path.Combine(project, item.RelativePath)), StringComparison.OrdinalIgnoreCase) ||
        !media.StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("导入来源不在对应工坊项目目录中。");
    if (!WorkshopProjectedCover.IsProject(item) && (item.Kind == WallpaperKind.Scene ? !Path.GetFileName(media).Equals("scene.pkg", StringComparison.OrdinalIgnoreCase)
      : !new[] { ".mp4", ".webm" }.Contains(Path.GetExtension(media), StringComparer.OrdinalIgnoreCase)))
      throw new InvalidDataException("导入来源不是支持的场景包或视频文件。");
    return item with { WorkshopRoot = root, ProjectDirectory = project, MediaPath = media };
  }
  private static string? ValidateGroup(string? value) => value is null || !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl)
    ? value : throw new InvalidDataException("导入分组无效。");
  private static string Short(string? value, int maximum) => (value ?? "").Length <= maximum ? value ?? "" : value![..maximum];
  private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
  private static void CheckDuplicateKeys(JsonElement element)
  {
    if (element.ValueKind == JsonValueKind.Object)
    {
      var names = new HashSet<string>(StringComparer.Ordinal);
      foreach (var property in element.EnumerateObject())
      { if (!names.Add(property.Name)) throw new InvalidDataException("导入队列记录包含重复字段。"); CheckDuplicateKeys(property.Value); }
    }
    else if (element.ValueKind == JsonValueKind.Array) foreach (var child in element.EnumerateArray()) CheckDuplicateKeys(child);
  }
  private static async Task<WallpaperImportResult> AggregateAsync(Task<WallpaperImportResult>[] tasks)
  {
    var results = await Task.WhenAll(tasks).ConfigureAwait(false);
    return new(results.Sum(result => result.ImportedCount), results.SelectMany(result => result.Failures).ToArray(), results.Any(result => result.Cancelled));
  }
  public async ValueTask DisposeAsync()
  {
    if (_disposed) return;
    try { await StopAsync().ConfigureAwait(false); }
    finally { _disposed = true; _lifetime.Dispose(); _gate.Dispose(); _wake.Dispose(); }
  }
  private sealed record StoredState(int Version, List<StoredJob> Jobs);
  private sealed record StoredJob(WallpaperImportRequest Request, string? Error);
  private readonly record struct Destination(string Source, string? GroupId)
  {
    public static Destination For(WallpaperImportRequest request) =>
      new(KeyFor(request.Item).ToUpperInvariant(), request.TargetGroupId);
  }
  private sealed class Job(WallpaperImportRequest request)
  {
    public Destination Destination { get; } = Destination.For(request);
    public WallpaperImportRequest Request { get; set; } = request;
    private byte[]? _encoded;
    public byte[] Encoded => _encoded ??= JsonSerializer.SerializeToUtf8Bytes(new StoredJob(Request, Error), JsonOptions);
    public WallpaperImportFailure? Failure { get; private set; }
    private string? _error;
    public string? Error
    {
      get => _error;
      set
      {
        _error = value; _encoded = null;
        Failure = value is null ? null : new(Request.Item.Name,
          value.Length > 0 ? value : "导入失败，请重试。", Request.TargetGroupId);
      }
    }
    public WallpaperImportResult Failed() => new(0, new[] { Failure! }, false);
    public bool CancelRequested { get; set; }
    public TaskCompletionSource<WallpaperImportResult> Completion { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void NewCompletion() => Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Finish(WallpaperImportResult result) => Completion.TrySetResult(result);
  }
}
