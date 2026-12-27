using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

// One application-owned worker. Closing a picker never cancels this queue.
// Outstanding requests remain on disk until their library commit succeeds;
// after a crash they can safely repeat cache preparation and idempotent import.
internal sealed class ManagerImportQueue : IAsyncDisposable
{
  // Preserve the v1/v2 count and byte limits for each independently checked
  // batch. A v3 envelope atomically queues up to one complete workshop.
  internal const int MaximumJobs = 4096;
  internal const int MaximumOutstanding = WallpaperLibraryState.MaximumItems;
  internal const int MaximumManifestBytes = 8 * 1024 * 1024;
  private const int MaximumBatches = (MaximumOutstanding + MaximumJobs - 1) / MaximumJobs;
  private const int MaximumStateBytes = MaximumBatches * (MaximumManifestBytes + 1) + 64;
  internal const int MaximumCommitSize = 128;
  private static readonly JsonSerializerOptions JsonOptions = new()
  { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 12 };
  private readonly string _path, _directory;
  // Preparing media can be expensive. One preparation yields a short-lived
  // commit operation, invoked separately for every requested destination.
  internal delegate Task<string> Commit(WallpaperImportRequest request, IProgress<string> progress, CancellationToken token);
  internal sealed record PreparedImport(WallpaperImportRequest Request, WallpaperItem Item);
  internal delegate Task<string> CommitBatch(IReadOnlyList<PreparedImport> batch, IProgress<string> progress, CancellationToken token);
  private sealed record Preparation(Commit? Single, WallpaperItem? Item);
  private readonly Func<WallpaperEngineItem, IProgress<string>, CancellationToken, Task<Preparation>> _prepare;
  private readonly CommitBatch? _commitBatch;
  private readonly SemaphoreSlim _gate = new(1, 1), _wake = new(0, 1);
  private readonly CancellationTokenSource _lifetime = new();
  private readonly object _startGate = new();
  private List<Job> _jobs = new();
  private readonly HashSet<string> _targets = new(StringComparer.Ordinal);
  private IReadOnlyList<string> _completedTargets = Array.Empty<string>();
  private IReadOnlyList<WallpaperImportFailure>? _failures;
  private Task? _initialization, _worker, _stop;
  private FileStream? _lease;
  private string? _baselineHash;
  private bool _baselineExists, _multiBatch, _stopping, _stopped, _disposed;
  private int _completed, _cancelled, _batchTotal;
  private Job? _active;
  private Job[] _inFlight = Array.Empty<Job>();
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
    : this(path, async (item, progress, token) => new(await prepare(item, progress, token).ConfigureAwait(false), null), null) { }

  internal ManagerImportQueue(Func<WallpaperEngineItem, IProgress<string>, CancellationToken, Task<WallpaperItem>> prepare,
    CommitBatch commitBatch, string path)
    : this(path, async (item, progress, token) => new(null, await prepare(item, progress, token).ConfigureAwait(false)), commitBatch) { }

  private ManagerImportQueue(string path, Func<WallpaperEngineItem, IProgress<string>, CancellationToken, Task<Preparation>> prepare,
    CommitBatch? commitBatch)
  {
    _path = Path.GetFullPath(path);
    _directory = Path.GetDirectoryName(_path) ?? throw new ArgumentException("导入队列目录无效。", nameof(path));
    _prepare = prepare; _commitBatch = commitBatch;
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
        _jobs = restored; _batchTotal = _jobs.Count(job => job.Error is null); Publish();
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
    var selected = items.Take(MaximumOutstanding + 1).ToArray();
    if (selected.Length > MaximumOutstanding) throw new InvalidDataException($"一次最多添加 {MaximumOutstanding} 个导入任务。");
    return await SubmitAsync(selected, ValidateGroup(targetGroupId), token).ConfigureAwait(false);
  }

  internal Task<WallpaperImportSubmission> RetryFailedAsync() => SubmitAsync(null, null, CancellationToken.None);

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
      var retained = _jobs.Where(job => job.Error is null).ToList();
      await PersistAsync(retained).ConfigureAwait(false);
      _jobs = retained;
      _failures = null; Publish();
    }
    finally { _gate.Release(); }
  }

  private async Task<WallpaperImportSubmission> SubmitAsync(WallpaperEngineItem[]? selected, string? group, CancellationToken token)
  {
    await InitializeAsync().WaitAsync(token).ConfigureAwait(false);
    await _gate.WaitAsync(token).ConfigureAwait(false);
    var pending = new List<Task<WallpaperImportResult>>();
    var added = 0; var duplicate = 0;
    try
    {
      EnsureAccepting();
      // Capture retry candidates under the same lock as the mutation. A change
      // in the selected library group never redirects a previous request.
      // Validate off thread but under the gate. A subsequent removal must not
      // overtake validation and then be undone by a late enqueue.
      var requests = await Task.Run(() => selected is null
        ? _jobs.Where(job => job.Error is not null).Select(job => job.Request).ToArray()
        : selected.Select(item =>
        {
          token.ThrowIfCancellationRequested();
          return new WallpaperImportRequest(ValidateItem(item), group);
        }).ToArray(), token).ConfigureAwait(false);
      EnsureAccepting();
      var seen = new HashSet<Destination>();
      var proposed = new List<Job>(_jobs);
      var existingJobs = _jobs.Select((job, index) => (job.Destination, index)).ToDictionary(pair => pair.Destination, pair => pair.index);
      var wasIdle = !Snapshot.IsBusy;
      foreach (var request in requests)
      {
        var job = new Job(request);
        var key = job.Destination;
        if (!seen.Add(key)) { duplicate++; continue; }
        if (existingJobs.TryGetValue(key, out var index))
        {
          var existing = _jobs[index];
          if (existing.Error is null) { duplicate++; pending.Add(existing.Completion.Task); continue; }
          proposed[index] = job;
        }
        else
        {
          if (proposed.Count >= MaximumOutstanding) throw new InvalidDataException($"队列最多保留 {MaximumOutstanding} 个任务，请先等待导入完成或处理失败记录。");
          proposed.Add(job);
        }
        added++; pending.Add(job.Completion.Task);
      }
      token.ThrowIfCancellationRequested();
      if (added > 0)
      {
        // The whole request replaces one file. Never publish a partial append
        // or clear a previous error before this transaction has committed.
        await PersistAsync(proposed, token: token).ConfigureAwait(false);
        _jobs = proposed;
        if (wasIdle) { _targets.Clear(); _completedTargets = Array.Empty<string>(); _batchTotal = 0; }
        _batchTotal += added;
        _failures = null; Publish();
      }
    }
    finally { _gate.Release(); }
    Wake();
    return new(new(added, duplicate), AggregateAsync(pending.ToArray()));
  }

  internal async Task CancelAsync(Func<WallpaperImportRequest, bool>? predicate = null)
  {
    await InitializeAsync().ConfigureAwait(false);
    Task? cleanup = null;
    await _gate.WaitAsync().ConfigureAwait(false);
    try
    {
      EnsureAccepting();
      var remove = _jobs.Where(job => predicate?.Invoke(job.Request) ?? job.Error is null).ToHashSet();
      if (remove.Count == 0) return;
      var retained = _jobs.Where(job => !remove.Contains(job)).ToList();
      await PersistAsync(retained).ConfigureAwait(false);
      _jobs = retained;
      var processing = _inFlight.ToHashSet();
      foreach (var job in remove)
      {
        if (processing.Contains(job))
        {
          // Keep its completion pending until the processor confirms whether
          // the final library commit already won the cancellation race.
          job.CancelRequested = true; cleanup = _activeFinished?.Task;
        }
        else { job.Finish(new(0, Array.Empty<WallpaperImportFailure>(), true)); _cancelled++; }
      }
      if (cleanup is not null) _activeCancellation?.Cancel();
      _failures = null; Publish();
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
    // Keep prepared media only while another destination for that source is
    // waiting. No bitmap, renderer or generated file is part of the manifest.
    var prepared = new Dictionary<string, Preparation>(StringComparer.Ordinal);
    try
    {
      while (!_lifetime.IsCancellationRequested)
      {
        CancellationTokenSource? cancellation = null;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
          var waiting = _jobs.Where(candidate => candidate.Error is null);
          var first = prepared.Count > 0 ? waiting.FirstOrDefault(candidate => prepared.ContainsKey(candidate.Destination.Source)) : null;
          if (first is null) { prepared.Clear(); first = waiting.FirstOrDefault(); }
          if (first is not null && !_stopping)
          {
            // Preserve the serial renderer, source sharing and per-group
            // order. Only adjacent requests to one group share a library save.
            _inFlight = _commitBatch is not null && prepared.Count == 0
              ? waiting.TakeWhile(candidate => candidate.Request.TargetGroupId == first.Request.TargetGroupId)
                .Take(MaximumCommitSize).ToArray()
              : new[] { first };
            _active = first; _stage = "正在准备";
            _activeCancellation = cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _activeFinished = new(TaskCreationOptions.RunContinuationsAsynchronously); Publish();
          }
        }
        finally { _gate.Release(); }
        if (cancellation is null) { await _wake.WaitAsync(_lifetime.Token).ConfigureAwait(false); continue; }
        await ProcessBatchAsync(prepared, cancellation).ConfigureAwait(false);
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

  private async Task ProcessBatchAsync(Dictionary<string, Preparation> prepared, CancellationTokenSource cancellation)
  {
    var token = cancellation.Token;
    IProgress<string> Updates(Job job) => new InlineProgress<string>(stage => _ = UpdateStageAsync(cancellation, job, stage));
    var ready = new List<Job>();
    var preparationErrors = new Dictionary<string, string>(StringComparer.Ordinal);
    var commitErrors = new Dictionary<Job, string>();
    var saved = new Dictionary<Job, string>();
    var started = System.Diagnostics.Stopwatch.StartNew();
    try
    {
      foreach (var job in _inFlight)
      {
        token.ThrowIfCancellationRequested();
        // Offline scenes can resolve as quickly as ordinary videos. Checkpoint
        // full renders promptly, and bound how long quick items accumulate.
        if (ready.Count + preparationErrors.Count > 0 && started.ElapsedMilliseconds >= 750) break;
        if (!ReferenceEquals(job, _active))
        {
          await _gate.WaitAsync(token).ConfigureAwait(false);
          try { _active = job; _stage = "正在准备"; Publish(); }
          finally { _gate.Release(); }
        }
        var source = job.Destination.Source;
        try
        {
          var item = job.Request.Item;
          SettingsStore.EnsureNoReparsePoints(item.MediaPath);
          if (!File.Exists(item.MediaPath)) throw new FileNotFoundException("工坊源文件暂时不可用。", item.MediaPath);
          if (!prepared.ContainsKey(source)) prepared[source] = await _prepare(item, Updates(job), token).ConfigureAwait(false);
          ready.Add(job);
          if (item.Kind == WallpaperKind.Scene && RenderedSceneFiles.HasReference(prepared[source].Item?.WallpaperEngineReference))
            break;
        }
        catch (Exception) when (token.IsCancellationRequested) { break; }
        catch (Exception error) { preparationErrors[source] = Short(error.Message, 2000); }
      }
      if (ready.Count > 0) await CommitAsync(ready.ToArray()).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }

    await _gate.WaitAsync().ConfigureAwait(false);
    try
    {
      // Appends during preparation share a source failure. A failed save
      // applies only to the affected destination, even after a group rename.
      if (preparationErrors.Count > 0)
        foreach (var job in _jobs)
          if (job.Error is null && preparationErrors.TryGetValue(job.Destination.Source, out var error))
            commitErrors[job] = error;
      foreach (var pair in commitErrors)
        if (!pair.Key.CancelRequested) pair.Key.Error = pair.Value;
      if (commitErrors.Count > 0) _failures = null;
      if (saved.Count > 0)
      {
        _jobs.RemoveAll(saved.ContainsKey); _completed += saved.Count;
        foreach (var target in saved.Values) if (_targets.Add(target)) _completedTargets = _targets.ToArray();
      }
      foreach (var job in _inFlight)
        if (job.CancelRequested && !saved.ContainsKey(job)) _cancelled++;
      if (token.IsCancellationRequested) prepared.Clear();
      else
      {
        var reuse = _jobs.Where(job => job.Error is null && prepared.ContainsKey(job.Destination.Source))
          .Select(job => job.Destination.Source).ToHashSet(StringComparer.Ordinal);
        foreach (var key in prepared.Keys.Where(key => !reuse.Contains(key)).ToArray()) prepared.Remove(key);
      }
      if (saved.Count > 0 || commitErrors.Count > 0)
        await PersistAsync(newFailures: commitErrors.Keys.ToArray()).ConfigureAwait(false);
    }
    finally
    {
      _active = null; _stage = ""; _activeCancellation = null; cancellation.Dispose();
      Publish();
      // A synchronous library commit which won a cancellation race remains
      // successful even if the following manifest checkpoint fails.
      foreach (var job in saved.Keys) job.Finish(new(1, Array.Empty<WallpaperImportFailure>(), false));
      foreach (var job in commitErrors.Keys) if (!job.CancelRequested) job.Finish(job.Failed());
      foreach (var job in _inFlight)
        if (job.CancelRequested && !saved.ContainsKey(job)) job.Finish(new(0, Array.Empty<WallpaperImportFailure>(), true));
      _inFlight = Array.Empty<Job>();
      _activeFinished?.TrySetResult(); _activeFinished = null; _gate.Release();
    }

    async Task CommitAsync(Job[] jobs)
    {
      token.ThrowIfCancellationRequested();
      try
      {
        var first = jobs[0];
        var updates = Updates(_active!);
        var target = _commitBatch is null
          ? await prepared[first.Destination.Source].Single!(first.Request, updates, token).ConfigureAwait(false)
          : await _commitBatch(jobs.Select(job => new PreparedImport(job.Request, prepared[job.Destination.Source].Item!)).ToArray(),
            updates, token).ConfigureAwait(false);
        foreach (var job in jobs) saved[job] = target;
      }
      catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
      catch (InvalidDataException) when (jobs.Length > 1)
      {
        // Isolate malformed items and partial capacity at the library limit.
        var middle = jobs.Length / 2;
        await CommitAsync(jobs[..middle]).ConfigureAwait(false);
        await CommitAsync(jobs[middle..]).ConfigureAwait(false);
      }
      catch (Exception error) { foreach (var job in jobs) commitErrors[job] = Short(error.Message, 2000); }
    }
  }

  private async Task UpdateStageAsync(CancellationTokenSource attempt, Job job, string stage)
  {
    try
    {
      await _gate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
      try
      {
        if (!ReferenceEquals(_activeCancellation, attempt) || !ReferenceEquals(_active, job) || _stopping) return;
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
    var remaining = _jobs.Count - _failures.Count;
    var cancelling = _active is null ? 0 : _inFlight.Count(job => job.CancelRequested);
    Notify(new(remaining - (_active is { CancelRequested: false } ? 1 : 0), _completed,
      _failures.Count, _cancelled, _active is not null, _stopping, _stopped,
      _active?.Request.Item.Name ?? "", _fatalError.Length > 0 ? _fatalError : _stage, _failures)
      { CompletedTargets = _completedTargets, BatchTotalCount = _batchTotal, BatchCompletedCount = _batchTotal - remaining - cancelling });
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
    using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 });
    var root = document.RootElement;
    var jobs = new List<Job>(); var keys = new HashSet<Destination>();
    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Version", out var version) ||
        version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number))
      throw new InvalidDataException("导入队列记录版本无效。");
    if (number == 3)
    {
      if (root.EnumerateObject().Count() != 2 || !root.TryGetProperty("Batches", out var batches) ||
          batches.ValueKind != JsonValueKind.Array || batches.GetArrayLength() is < 2 or > MaximumBatches)
        throw new InvalidDataException("导入队列批次无效。");
      _multiBatch = true;
      foreach (var batch in batches.EnumerateArray())
        ReadBatch(batch, System.Text.Encoding.UTF8.GetByteCount(batch.GetRawText()));
    }
    else ReadBatch(root, bytes.Length);
    return jobs;

    void ReadBatch(JsonElement batch, int length)
    {
      if (length > MaximumManifestBytes || batch.ValueKind != JsonValueKind.Object ||
          !batch.TryGetProperty("Jobs", out var entries) || entries.ValueKind != JsonValueKind.Array ||
          entries.GetArrayLength() > MaximumJobs || jobs.Count + entries.GetArrayLength() > MaximumOutstanding ||
          _multiBatch && entries.GetArrayLength() == 0)
        throw new InvalidDataException("导入队列记录大小无效。");
      CheckDuplicateKeys(batch);
      var stored = batch.Deserialize<StoredState>(JsonOptions) ?? throw new InvalidDataException("导入队列记录无效。");
      if (stored.Version != 2 && (_multiBatch || stored.Version != 1)) throw new InvalidDataException("导入队列记录版本无效。");
      foreach (var entry in stored.Jobs)
      {
        if (entry?.Request is null || entry.Error?.Length > 2000) throw new InvalidDataException("导入队列项目无效。");
        var request = new WallpaperImportRequest(ValidateItem(entry.Request.Item), ValidateGroup(entry.Request.TargetGroupId));
        var job = new Job(request) { Error = entry.Error };
        if (!keys.Add(stored.Version == 1 ? job.Destination with { GroupId = null } : job.Destination))
          throw new InvalidDataException("导入队列包含重复任务。");
        jobs.Add(job);
      }
    }
  }

  private async Task PersistAsync(List<Job>? proposed = null, Job[]? newFailures = null, CancellationToken token = default)
  {
    // Stage every partition under the same lock and use exactly one rename.
    await Task.Run(() =>
    {
      var jobs = proposed ?? _jobs;
      var bytes = Encode(jobs, out var multiBatch);
      if (bytes is null && newFailures is not null)
      {
        // Empty string still denotes a failed target and takes less space
        // than the original null. Never lose a retry because a trace was long.
        foreach (var failed in newFailures) failed.Error = "";
        bytes = Encode(jobs, out multiBatch);
      }
      if (bytes is null)
        throw new InvalidDataException("导入队列记录过大（每批上限 8 MiB，最多 3 批）。已保留原队列，请减少选择或等已有任务完成后重试。");
      WriteState(bytes, token);
      _multiBatch = multiBatch;
    }, token).ConfigureAwait(false);
  }

  private byte[]? Encode(List<Job> jobs, out bool multiBatch)
  {
    multiBatch = false;
    // Include the exact serialized UTF-8 envelope, separators and escaped
    // strings. Removing completed work can only shrink the partition count.
    var header = "{\"Version\":2,\"Jobs\":[]}"u8.Length;
    var ends = new List<int>();
    var start = 0; var size = header;
    for (var i = 0; i < jobs.Count; i++)
    {
      var length = jobs[i].Encoded.Length;
      if (length + header > MaximumManifestBytes) return null;
      if (i - start == MaximumJobs || size + length + (i > start ? 1 : 0) > MaximumManifestBytes)
      {
        if ((!_multiBatch && jobs.Count <= MaximumJobs) || ends.Count + 1 >= MaximumBatches) return null;
        ends.Add(i); start = i; size = header;
      }
      size += length + (i > start ? 1 : 0);
    }
    ends.Add(jobs.Count); multiBatch = ends.Count > 1;
    using var output = new MemoryStream();
    using var writer = new Utf8JsonWriter(output);
    if (multiBatch) { writer.WriteStartObject(); writer.WriteNumber("Version", 3); writer.WriteStartArray("Batches"); }
    start = 0;
    foreach (var end in ends)
    {
      writer.WriteStartObject(); writer.WriteNumber(nameof(StoredState.Version), 2);
      writer.WriteStartArray(nameof(StoredState.Jobs));
      for (; start < end; start++) writer.WriteRawValue(jobs[start].Encoded, skipInputValidation: true);
      writer.WriteEndArray(); writer.WriteEndObject();
    }
    if (multiBatch) { writer.WriteEndArray(); writer.WriteEndObject(); }
    writer.Flush();
    return output.Length > MaximumStateBytes ? null : output.ToArray();
  }
  private void WriteState(byte[] bytes, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    var temporary = Path.Combine(_directory, ".import-queue-" + Guid.NewGuid().ToString("N") + ".tmp");
    try
    {
      SettingsStore.EnsureNoReparsePoints(_directory); SettingsStore.EnsureNoReparsePoints(temporary);
      using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
      { stream.Write(bytes); stream.Flush(flushToDisk: true); }
      var current = ReadCurrent();
      if ((current is not null) != _baselineExists || current is not null && Hash(current) != _baselineHash)
        throw new IOException("导入队列记录已被其他程序修改，请重新启动后继续。");
      token.ThrowIfCancellationRequested();
      SettingsStore.EnsureNoReparsePoints(_path); File.Move(temporary, _path, overwrite: _baselineExists);
      _baselineExists = true; _baselineHash = Hash(bytes);
    }
    finally { if (File.Exists(temporary)) { SettingsStore.EnsureNoReparsePoints(temporary); File.Delete(temporary); } }
  }
  private byte[]? ReadCurrent()
  {
    SettingsStore.EnsureNoReparsePoints(_path);
    if (!File.Exists(_path)) return null;
    using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (stream.Length is <= 0 or > MaximumStateBytes) throw new InvalidDataException("导入队列记录大小无效。");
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
    public WallpaperImportRequest Request { get; } = request;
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
    public TaskCompletionSource<WallpaperImportResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Finish(WallpaperImportResult result) => Completion.TrySetResult(result);
  }
}
