using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

// Owns a durable cache-preparation queue only. No library settings, desktop
// client, wallpaper host or source-deletion API is reachable from this class.
internal sealed class WallpaperAutoRenderMonitor : IAsyncDisposable
{
  private const int MaximumJobs = 10000;
  private const int ManifestLimit = 8 * 1024 * 1024;
  private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan StableInterval = TimeSpan.FromSeconds(20);
  private static readonly JsonSerializerOptions JsonOptions = new()
  { MaxDepth = 12, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
  private readonly string _cacheRoot;
  private readonly string _statePath;
  private readonly Func<CancellationToken, Task<IReadOnlyList<WallpaperEngineItem>>> _discover;
  private readonly Func<WallpaperAutoRenderRequest, IProgress<WallpaperAutoRenderProgress>, CancellationToken, Task<WallpaperAutoRenderResult>> _process;
  private readonly IWallpaperAutoRenderClock _clock;
  private readonly IWallpaperPerformanceProbe _performanceProbe;
  private readonly object _sync = new();
  private readonly SemaphoreSlim _cycle = new(1, 1);
  private readonly SemaphoreSlim _wake = new(0, 1);
  private readonly CancellationTokenSource _lifetime = new();
  private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
  private Dictionary<string, Job> _catalogObservations = new(StringComparer.Ordinal);
  private readonly Dictionary<string, VerifiedArtifact> _verified = new(StringComparer.OrdinalIgnoreCase);
  private readonly Dictionary<string, string> _verifiedSources = new(StringComparer.Ordinal);
  private readonly HashSet<string> _announced = new(StringComparer.Ordinal);
  private readonly Func<bool>? _engineRunning;
  private readonly HashSet<string> _steamWaiting = new(StringComparer.Ordinal);
  private Dictionary<string, WallpaperEngineItem> _present = new(StringComparer.Ordinal);
  // Replace the whole snapshot after a committed library edit. Only the
  // automatic queue consults it, never the manual import picker or playback.
  private HashSet<string> _excludedSources = new(StringComparer.OrdinalIgnoreCase);
  private IReadOnlySet<string>? _scannedExclusions;
  private string? _renderingSource;
  private WallpaperAutoRenderOptions _options;
  private WallpaperAutoRenderSnapshot _snapshot;
  private CancellationTokenSource? _loopCancellation;
  private CancellationTokenSource? _operation;
  private Task? _loop;
  private FileStream? _lease;
  private bool _paused, _stopping, _disposed, _loaded;
  private long _generation;
  private string? _stateHash, _manifestFault, _latestFailure;
  private string? _discoveryFailure, _scanFailure, _cycleFailure;
  private DateTimeOffset _lastScan = DateTimeOffset.MinValue;
  private DateTimeOffset _discoveryRetry = DateTimeOffset.MinValue;
  private int _discoveryFailures;
  private long _cacheBytes;
  private int _maintenanceRequests;
  private string? _performancePauseReason;

  public WallpaperAutoRenderMonitor(string cacheRoot,
    Func<CancellationToken, Task<IReadOnlyList<WallpaperEngineItem>>> discover,
    Func<WallpaperAutoRenderRequest, IProgress<WallpaperAutoRenderProgress>, CancellationToken, Task<WallpaperAutoRenderResult>> process,
    WallpaperAutoRenderOptions? options = null, IWallpaperAutoRenderClock? clock = null,
    IWallpaperPerformanceProbe? performanceProbe = null, Func<bool>? engineRunning = null)
  {
    _cacheRoot = LocalPath(cacheRoot); _statePath = Path.Combine(_cacheRoot, "auto-render-state.json");
    SettingsStore.EnsureNoReparsePoints(_cacheRoot);
    _discover = discover ?? throw new ArgumentNullException(nameof(discover));
    _process = process ?? throw new ArgumentNullException(nameof(process));
    _options = options ?? new(); _options.Validate(); _clock = clock ?? new SystemClock();
    _engineRunning = engineRunning;
    _performanceProbe = performanceProbe ?? new WindowsWallpaperPerformanceProbe();
    _snapshot = new(_options.Enabled ? WallpaperAutoRenderPhase.Idle : WallpaperAutoRenderPhase.Disabled,
      0, 0, 0, null, 0, _options.Enabled ? "等待扫描" : "后台监测已关闭", null, 0, _options.Enabled, false, null);
  }

  public event EventHandler<WallpaperAutoRenderSnapshot>? StatusChanged;
  public event Action<WallpaperEngineItem, WallpaperAutoRenderResult>? ItemCompleted;
  public event Action<IReadOnlyList<WallpaperEngineItem>>? DownloadsReady;
  public WallpaperAutoRenderSnapshot Snapshot { get { lock (_sync) return _snapshot; } }

  public void Start()
  {
    lock (_sync)
    {
      ObjectDisposedException.ThrowIf(_disposed, this);
      if (_loop is { IsCompleted: false }) return;
      _stopping = false; _loopCancellation?.Dispose();
      _loopCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
      var token = _loopCancellation.Token;
      _loop = Task.Run(() => RunAsync(token));
    }
  }
  internal void UpdateExcludedSources(IReadOnlyCollection<string> paths)
  {
    var next = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
    CancellationTokenSource? pending = null;
    lock (_sync)
    {
      if (_disposed || _excludedSources.SetEquals(next)) return;
      _excludedSources = next;
      if (_renderingSource is not null && next.Contains(_renderingSource))
      { _generation++; pending = _operation; }
    }
    Cancel(pending);
    Wake();
  }

  public void UpdateOptions(WallpaperAutoRenderOptions options)
  {
    ArgumentNullException.ThrowIfNull(options); options.Validate();
    CancellationTokenSource? pending;
    lock (_sync)
    {
      ObjectDisposedException.ThrowIf(_disposed, this);
      if (_options == options) return;
      _options = options; _performancePauseReason = null; _generation++; pending = _operation;
    }
    Cancel(pending);
    PublishPassive(pending is null ? null : WallpaperAutoRenderPhase.Pausing,
      pending is null ? null : "正在停止当前任务并更新生成设置…");
    Wake();
  }
  public void SetPaused(bool paused)
  {
    CancellationTokenSource? pending;
    lock (_sync)
    {
      ObjectDisposedException.ThrowIf(_disposed, this);
      if (_paused == paused) return;
      _paused = paused; _generation++; pending = _operation;
    }
    if (paused) Cancel(pending);
    PublishPassive(paused && pending is not null ? WallpaperAutoRenderPhase.Pausing : null,
      paused && pending is not null ? "正在停止当前生成，已保存成品会保留…" : null);
    Wake();
  }
  public async Task StopAsync()
  {
    Task? loop; CancellationTokenSource? operation; CancellationTokenSource? loopCancellation;
    lock (_sync)
    {
      if (_disposed) return;
      _stopping = true; _generation++; loop = _loop; operation = _operation; loopCancellation = _loopCancellation;
    }
    PublishPassive(WallpaperAutoRenderPhase.Stopping, "正在停止后台生成…");
    Cancel(operation); Cancel(loopCancellation); Wake();
    if (loop is not null) await loop.ConfigureAwait(false);
    await _cycle.WaitAsync().ConfigureAwait(false);
    try { PublishPassive(WallpaperAutoRenderPhase.Stopped, "后台生成已停止"); }
    finally { _cycle.Release(); }
  }
  public Task PollOnceAsync(CancellationToken cancellationToken = default) => CycleAsync(forceScan: true, cancellationToken);

  // A maintenance lease is separate from the user's pause switch. It cancels
  // in-flight work, awaits its finally cleanup and owns the serial queue until
  // disposed; changing the manual pause switch while waiting remains respected.
  internal async Task<MaintenanceLease> PauseForMaintenanceAsync(CancellationToken token = default)
  {
    CancellationTokenSource? operation;
    lock (_sync)
    {
      ObjectDisposedException.ThrowIf(_disposed, this);
      _maintenanceRequests++; _generation++; operation = _operation;
    }
    Cancel(operation); PublishPassive(); Wake();
    try
    {
      await _cycle.WaitAsync(token).ConfigureAwait(false);
      try
      {
        await Task.Run(LoadState, token).ConfigureAwait(false);
        if (_manifestFault is not null) throw new InvalidDataException(_manifestFault);
        return new MaintenanceLease(this);
      }
      catch { _cycle.Release(); throw; }
    }
    catch
    {
      lock (_sync) _maintenanceRequests--;
      PublishPassive(); Wake(); throw;
    }
  }

  internal async Task<int> ResumeCleanedAsync(CancellationToken token = default)
  {
    await using var lease = await PauseForMaintenanceAsync(token).ConfigureAwait(false);
    var jobs = _jobs.Values.Where(job => job.SuppressedKey.Length > 0).ToArray();
    var previous = jobs.Select(job => job.SuppressedKey).ToArray();
    try { foreach (var job in jobs) job.SuppressedKey = ""; if (jobs.Length > 0) SaveState(); }
    catch { for (var i = 0; i < jobs.Length; i++) jobs[i].SuppressedKey = previous[i]; throw; }
    Publish(WallpaperAutoRenderPhase.MaintainingCache, "已恢复已清理项目的生成资格");
    return jobs.Length;
  }

  internal sealed class MaintenanceLease : IAsyncDisposable
  {
    private WallpaperAutoRenderMonitor? _owner;
    internal MaintenanceLease(WallpaperAutoRenderMonitor owner) => _owner = owner;
    internal void SuppressBeforeDeletion(IReadOnlyCollection<string> paths, IReadOnlyCollection<string> sourcePaths)
    {
      var owner = _owner ?? throw new ObjectDisposedException(nameof(MaintenanceLease));
      var files = new HashSet<string>(paths.Select(LocalPath), StringComparer.OrdinalIgnoreCase);
      var sources = new HashSet<string>(sourcePaths.Select(LocalPath), StringComparer.OrdinalIgnoreCase);
      var affected = owner._jobs.Values.Where(job => job.SourceFingerprint.Length > 0 &&
        (job.Artifacts.Any(artifact => files.Contains(LocalPath(artifact.Path))) || sources.Contains(LocalPath(job.SourcePath)))).ToArray();
      var prior = affected.Select(job => job.SuppressedKey).ToArray();
      try
      {
        foreach (var job in affected) job.SuppressedKey = RequestKey(job, owner._options);
        // Commit before deleting anything. A crash may leave an intact cache
        // temporarily suppressed; it must never trigger immediate regeneration.
        if (affected.Length > 0) owner.SaveState();
        owner.Publish(WallpaperAutoRenderPhase.MaintainingCache, "正在清理闲置缓存，相关项目已暂缓生成");
      }
      catch { for (var i = 0; i < affected.Length; i++) affected[i].SuppressedKey = prior[i]; throw; }
    }
    public ValueTask DisposeAsync()
    {
      var owner = Interlocked.Exchange(ref _owner, null);
      if (owner is null) return ValueTask.CompletedTask;
      lock (owner._sync) owner._maintenanceRequests--;
      owner._cycle.Release(); owner.PublishPassive(); owner.Wake();
      return ValueTask.CompletedTask;
    }
  }

  private async Task RunAsync(CancellationToken token)
  {
    try
    {
      while (!token.IsCancellationRequested)
      {
        var progressed = await CycleAsync(forceScan: false, token).ConfigureAwait(false);
        if (progressed) { await Task.Yield(); continue; }
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var delay = _clock.DelayAsync(ScanInterval, waiting.Token);
        var wake = _wake.WaitAsync(waiting.Token);
        await Task.WhenAny(delay, wake).ConfigureAwait(false);
        waiting.Cancel();
        try { await Task.WhenAll(delay, wake).ConfigureAwait(false); } catch (OperationCanceledException) { }
      }
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
  }

  private async Task<bool> CycleAsync(bool forceScan, CancellationToken caller)
  {
    await _cycle.WaitAsync(caller).ConfigureAwait(false);
    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, caller);
    var token = cancellation.Token;
    WallpaperAutoRenderOptions options; long generation; IReadOnlySet<string> excluded;
    lock (_sync) { options = _options; generation = _generation; _operation = cancellation; excluded = _excludedSources; }
    try
    {
      if (_disposed || _stopping || _maintenanceRequests > 0 || ((_paused || !options.Enabled) && !options.AutoCatalog)) { PublishPassive(); return false; }
      await Task.Run(LoadState, token).ConfigureAwait(false);
      if (_manifestFault is not null) { Publish(WallpaperAutoRenderPhase.Failed, _manifestFault); return false; }
      _performancePauseReason = null;
      var now = _clock.UtcNow;
      if (now < _discoveryRetry) { Publish(WallpaperAutoRenderPhase.WaitingRetry, "等待下次扫描重试", next: _discoveryRetry); return false; }
      var pass = new InspectionPass();
      if (forceScan || !ReferenceEquals(excluded, _scannedExclusions) || now - _lastScan >= ScanInterval)
      {
        Publish(WallpaperAutoRenderPhase.Scanning, "正在检查已下载壁纸…");
        IReadOnlyList<WallpaperEngineItem> discovered;
        try { discovered = await _discover(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
          _discoveryFailure = Clean(error.Message); RefreshLatestFailure(); _discoveryFailures++;
          _discoveryRetry = now + Backoff(_discoveryFailures);
          Publish(WallpaperAutoRenderPhase.WaitingRetry, "壁纸扫描失败，稍后重试", next: _discoveryRetry); return false;
        }
        token.ThrowIfCancellationRequested();
        var ready = await Task.Run(() => Scan(discovered, options, excluded, pass, token), token).ConfigureAwait(false);
        _scannedExclusions = excluded;
        if (options.AutoCatalog && ready.Count > 0) DownloadsReady?.Invoke(ready);
        _lastScan = now; _discoveryFailures = 0; _discoveryRetry = DateTimeOffset.MinValue;
        _discoveryFailure = null; RefreshLatestFailure();
      }
      var canGenerate = !_paused && options.Enabled;
      if (canGenerate) _cacheBytes = await Task.Run(() => WallpaperCacheUsage.Measure(_cacheRoot, token), token).ConfigureAwait(false);
      var budget = new WallpaperCacheBudget(options.CacheLimitBytes, _cacheBytes,
        () => new DriveInfo(Path.GetPathRoot(_cacheRoot)!).AvailableFreeSpace);
      _cycleFailure = null; RefreshLatestFailure();

      var waitingForEngine = false;
      bool? engineRunning = null;
      foreach (var pair in _present.OrderBy(pair => _jobs[pair.Key].StableSinceUtc).ThenBy(pair => pair.Key, StringComparer.Ordinal))
      {
        token.ThrowIfCancellationRequested();
        var item = pair.Value; var job = _jobs[pair.Key]; now = _clock.UtcNow;
        var canGenerateItem = canGenerate && (job.Kind != WallpaperKind.Image ||
          (item.ProjectType == WorkshopProjectType.Web && options.RecordWebWallpapers && options.GenerateVideo));
        if (job.SourceFingerprint.Length > 0 && job.AttemptKey.Length > 0 && job.AttemptKey != RequestKey(job, options))
        { job.Failures = 0; job.NextAttemptUtc = DateTimeOffset.MinValue; job.LastFailure = null; }
        if (_steamWaiting.Contains(job.Key) || job.Observations < 2 || now - job.StableSinceUtc < StableInterval || job.Downloading || now < job.NextAttemptUtc) continue;
        if (!canGenerateItem && (job.CompletedKey.Length == 0 || _announced.Contains(job.Key + ":" + job.CompletedKey))) continue;
        var failureStage = FailureStage.Source;
        try
        {
          var current = pass.Projects.TryGetValue(job.Key, out var seen) ? seen :
            await Task.Run(() => Inspect(item, token, job.SteamManifestObserved, pass), token).ConfigureAwait(false);
          if (Observe(job, current, now)) { SaveState(); continue; }
          if (job.SourceFingerprint.Length == 0 || IsSourceFailure(job) || !_verifiedSources.TryGetValue(job.Key, out var verifiedMetadata) || verifiedMetadata != current.Fingerprint)
          {
            // Persisted size/mtime observations are useful for readiness, but do
            // not prove that the bytes survived an app restart unchanged.
            var fingerprint = await Task.Run(() => SourceHash(item, current.Fingerprint, token), token).ConfigureAwait(false);
            var afterHash = await Task.Run(() => Inspect(item, token, job.SteamManifestObserved), token).ConfigureAwait(false);
            if (Observe(job, afterHash, _clock.UtcNow)) { SaveState(); continue; }
            if (fingerprint != job.SourceFingerprint)
            {
              job.SourceFingerprint = fingerprint; job.CompletedKey = "";
              job.Failures = 0; job.LastFailure = null; job.NextAttemptUtc = DateTimeOffset.MinValue;
              SaveState();
            }
            _verifiedSources[job.Key] = current.Fingerprint;
          }
          var requestKey = RequestKey(job, options);
          if (IsSuppressed(job, options)) continue;
          // An earlier recording remains playable while a new recording length
          // is pending, including when generation is paused or WE is closed.
          if (job.CompletedKey.Length > 0 && job.CompletedKey != requestKey &&
              !_announced.Contains(job.Key + ":" + job.CompletedKey) &&
              await ArtifactsValidAsync(job.Artifacts, token).ConfigureAwait(false))
          {
            _announced.Add(job.Key + ":" + job.CompletedKey);
            NotifyCompleted(item, new(job.Artifacts.ToArray()));
          }
          if (job.CompletedKey == requestKey)
          {
            if (IsSourceFailure(job)) foreach (var artifact in job.Artifacts) _verified.Remove(artifact.Path);
            if (await ArtifactsValidAsync(job.Artifacts, token).ConfigureAwait(false))
            {
              // A recovered source read must clear its persisted error even
              // when valid cached output means no renderer needs to run again.
              ClearRecoveredSourceFailure(job);
              // A prior run may have committed output just before its UI metadata
              // update was interrupted. Replay once without regenerating anything.
              if (_announced.Add(job.Key + ":" + requestKey)) NotifyCompleted(item, new(job.Artifacts.ToArray()));
              continue;
            }
            job.CompletedKey = ""; job.Artifacts = new(); SaveState();
          }
          if (!canGenerateItem) continue;
          ClearRecoveredSourceFailure(job);
          if ((item.Kind == WallpaperKind.Scene || item.ProjectType == WorkshopProjectType.Web) && _engineRunning is not null && !(engineRunning ??= _engineRunning()))
          { waitingForEngine = true; continue; }
          // Keep the original stability timestamp and retry state. The oldest
          // deferred job gets first refusal as soon as enough space returns.
          if (!budget.CanStart(item.Kind, options.GenerateVideo)) continue;
          if (job.AttemptKey != requestKey) { job.Failures = 0; job.NextAttemptUtc = DateTimeOffset.MinValue; }
          _performancePauseReason = ReadPerformanceReason(options);
          if (_performancePauseReason is not null)
          { Publish(WallpaperAutoRenderPhase.WaitingConditions, _performancePauseReason); return false; }
          // A library scan is only scheduling evidence. Steam may have replaced
          // the manifest or changed this download since that observation.
          var before = await Task.Run(() => Inspect(item, token, job.SteamManifestObserved), token).ConfigureAwait(false);
          if (Observe(job, before, _clock.UtcNow)) { SaveState(); continue; }
          // An item can be removed while the scan, hashing or preflight is in flight.
          lock (_sync)
          {
            if (_excludedSources.Contains(job.SourcePath)) continue;
            _renderingSource = job.SourcePath;
          }
          job.AttemptKey = requestKey;
          job.NextAttemptUtc = now + TimeSpan.FromSeconds(30); SaveState();
          Publish(WallpaperAutoRenderPhase.Generating, "正在准备本地成品…", item.Name);
          var progress = new DirectProgress(value =>
          {
            PublishProgress(value, generation, token, cancellation);
          });
          var request = new WallpaperAutoRenderRequest(item, job.SourceFingerprint, options.GenerateVideo, options.VideoSeconds);
          token.ThrowIfCancellationRequested();
          failureStage = FailureStage.Generation;
          var result = await ProcessWithPerformanceChecksAsync(request, progress, options, cancellation).ConfigureAwait(false);
          token.ThrowIfCancellationRequested();
          if (generation != Generation) throw new OperationCanceledException(token);
          ValidateResultShape(result, item.Kind, options.GenerateVideo);
          if (!await ArtifactsValidAsync(result.Artifacts, token).ConfigureAwait(false))
            throw new InvalidDataException("生成的本地成品未通过大小或内容校验。");
          failureStage = FailureStage.Source;
          var after = await Task.Run(() => Inspect(item, token, job.SteamManifestObserved), token).ConfigureAwait(false);
          if (Observe(job, after, _clock.UtcNow)) { SaveState(); continue; }
          _cacheBytes = await Task.Run(() => WallpaperCacheUsage.Measure(_cacheRoot, token), token).ConfigureAwait(false);
          var previousKey = job.CompletedKey; var previousArtifacts = job.Artifacts;
          lock (_sync)
          {
            token.ThrowIfCancellationRequested();
            if (generation != _generation) throw new OperationCanceledException(token);
            job.CompletedKey = requestKey; job.Artifacts = result.Artifacts.ToList();
            ResetFailure(job);
            try { SaveState(); }
            catch { job.CompletedKey = previousKey; job.Artifacts = previousArtifacts; throw; }
          }
          RefreshLatestFailure();
          Publish(WallpaperAutoRenderPhase.Idle, "本地成品已保存", item.Name, 100);
          _announced.Add(job.Key + ":" + requestKey);
          NotifyCompleted(item, result);
          return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || generation != Generation)
        { job.NextAttemptUtc = DateTimeOffset.MinValue; if (_manifestFault is null) SaveState(); throw; }
        catch (WallpaperEngineNotRunningException)
        {
          waitingForEngine = true;
          job.NextAttemptUtc = DateTimeOffset.MinValue;
          SaveState();
        }
        catch (SteamWorkshopBusyException)
        { if (MarkSteamWaiting(job)) SaveState(); }
        catch (Exception error)
        {
          if (_manifestFault is not null) throw;
          RecordFailure(job, error, failureStage); RefreshLatestFailure(); SaveState();
          Publish(WallpaperAutoRenderPhase.WaitingRetry, "生成失败，稍后自动重试", item.Name, next: job.NextAttemptUtc);
          return true; // Other eligible projects may proceed before this retry.
        }
        finally { lock (_sync) _renderingSource = null; }
      }
      var pending = CurrentJobs.Where(job => IsPending(job, options)).ToArray();
      if (!canGenerate)
      {
        // Catalog-only scans also need fresh counts and current errors.
        Publish(options.Enabled ? WallpaperAutoRenderPhase.Paused : WallpaperAutoRenderPhase.Disabled,
          options.Enabled ? "后台生成已暂停" : "后台监测已关闭");
        return false;
      }
      token.ThrowIfCancellationRequested();
      if (budget.DeferredForDisk > 0)
      {
        _cycleFailure = $"磁盘可用空间不足，{budget.DeferredForDisk} 个任务暂缓，稍后自动重试。";
        RefreshLatestFailure();
        Publish(WallpaperAutoRenderPhase.Failed, _cycleFailure); return false;
      }
      if (budget.DeferredForCache > 0)
      {
        Publish(WallpaperAutoRenderPhase.CacheFull, $"缓存余量不足，{budget.DeferredForCache} 个任务暂缓，腾出空间后自动继续。");
        return false;
      }
      if (waitingForEngine)
      {
        Publish(WallpaperAutoRenderPhase.WaitingConditions, "等待打开 Wallpaper Engine，随后自动补全场景");
        return false;
      }
      var retry = pending.Where(job => job.NextAttemptUtc > _clock.UtcNow).Select(job => (DateTimeOffset?)job.NextAttemptUtc).Min();
      var waitingRetry = retry.HasValue && pending.All(job => job.NextAttemptUtc > _clock.UtcNow);
      if (_steamWaiting.Count > 0 && pending.All(job => _steamWaiting.Contains(job.Key) || job.NextAttemptUtc > _clock.UtcNow))
      { Publish(WallpaperAutoRenderPhase.WaitingStable, "Steam 正在更新下载记录，稍后会自动重新检查"); return false; }
      Publish(pending.Length == 0 ? WallpaperAutoRenderPhase.Idle : waitingRetry ? WallpaperAutoRenderPhase.WaitingRetry : WallpaperAutoRenderPhase.WaitingStable,
        pending.Length == 0 ? (CurrentJobs.Any(job => IsSuppressed(job, options)) ? "已清理项目暂缓生成，可手动恢复" : "后台监测中") : waitingRetry ? "生成失败，等待下次自动重试" : "等待文件稳定或 Steam 完成下载", next: retry);
      return false;
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested || generation != Generation)
    { PublishPassive(); return false; }
    catch (Exception error)
    { _cycleFailure = Clean(error.Message); RefreshLatestFailure(); Publish(WallpaperAutoRenderPhase.Failed, _manifestFault ?? _cycleFailure); return false; }
    finally
    {
      lock (_sync) if (ReferenceEquals(_operation, cancellation)) _operation = null;
      _cycle.Release();
    }
  }

  private string? ReadPerformanceReason(WallpaperAutoRenderOptions options)
  {
    if (!WallpaperPerformancePolicy.IsEnabled(options)) return null;
    WallpaperPerformanceState state;
    try { state = _performanceProbe.Capture(); }
    catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
    { state = new(null, null, null); }
    return WallpaperPerformancePolicy.Evaluate(options, state);
  }

  private async Task<WallpaperAutoRenderResult> ProcessWithPerformanceChecksAsync(WallpaperAutoRenderRequest request,
    IProgress<WallpaperAutoRenderProgress> progress, WallpaperAutoRenderOptions options, CancellationTokenSource operation)
  {
    if (!WallpaperPerformancePolicy.IsEnabled(options)) return await _process(request, progress, operation.Token).ConfigureAwait(false);
    using var watching = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
    var watch = WatchAsync();
    try { return await _process(request, progress, operation.Token).ConfigureAwait(false); }
    finally
    {
      watching.Cancel();
      try { await watch.ConfigureAwait(false); } catch (OperationCanceledException) when (watching.IsCancellationRequested) { }
    }
    async Task WatchAsync()
    {
      while (true)
      {
        await _clock.DelayAsync(TimeSpan.FromSeconds(1), watching.Token).ConfigureAwait(false);
        var reason = ReadPerformanceReason(options);
        if (reason is null) continue;
        _performancePauseReason = reason;
        Publish(WallpaperAutoRenderPhase.Pausing, reason + "，正在停止当前生成…");
        operation.Cancel(); return;
      }
    }
  }

  private IReadOnlyList<WallpaperEngineItem> Scan(IReadOnlyList<WallpaperEngineItem> items, WallpaperAutoRenderOptions options,
    IReadOnlySet<string> excluded, InspectionPass pass, CancellationToken token)
  {
    if (items.Count > MaximumJobs) throw new InvalidDataException("已下载壁纸数量超过后台队列上限。");
    var present = new Dictionary<string, WallpaperEngineItem>(StringComparer.Ordinal);
    var catalog = new Dictionary<string, Job>(StringComparer.Ordinal);
    var ready = new List<WallpaperEngineItem>();
    _scanFailure = null;
    var changed = false;
    foreach (var item in items)
    {
      token.ThrowIfCancellationRequested();
      if (item.Kind is not (WallpaperKind.Scene or WallpaperKind.Video) && !WorkshopProjectedCover.IsProject(item)) continue;
      string key;
      try
      {
        var path = LocalPath(item.MediaPath);
        if (excluded.Contains(path)) continue;
        ValidateItem(item); key = HashText(path.ToUpperInvariant());
      }
      catch (Exception error) { _scanFailure = Clean(error.Message); continue; }
      // Keep any already-completed Web job eligible for a one-time cache
      // replay even after its recording option is turned off.
      var recordWeb = item.ProjectType == WorkshopProjectType.Web && ((options.RecordWebWallpapers && options.GenerateVideo) ||
        (_jobs.TryGetValue(key, out var savedWeb) && savedWeb.CompletedKey.Length > 0));
      if ((WorkshopProjectedCover.IsProject(item) && !recordWeb) || WorkshopOriginalStream.IsLargeVideo(item))
      {
        // These are catalog observations only. They do not reserve cache space,
        // hash an entire movie, or run a project through the scene renderer.
        var observed = _catalogObservations.GetValueOrDefault(key) ?? new Job { Key = key };
        if (!catalog.TryAdd(key, observed)) continue;
        try
        {
          var observation = InspectValidated(item, token, observed.SteamManifestObserved, pass);
          Observe(observed, observation, _clock.UtcNow);
          if (ReadyForCatalog(observed, _clock.UtcNow)) ready.Add(item);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (SteamWorkshopBusyException) { observed.Observations = 0; observed.StableSinceUtc = _clock.UtcNow; }
        catch (Exception error) { observed.Observations = 0; observed.StableSinceUtc = _clock.UtcNow; _scanFailure = Clean(error.Message); }
        continue;
      }
      if (!present.TryAdd(key, item)) continue;
      if (!_jobs.TryGetValue(key, out var job))
      {
        if (_jobs.Count >= MaximumJobs) throw new InvalidDataException("后台任务记录超过上限，未丢弃已有完成记录。");
        _jobs[key] = job = new() { Key = key, SourcePath = LocalPath(item.MediaPath), Name = CleanName(item.Name), Kind = item.Kind };
        changed = true;
      }
      if (job.Name != CleanName(item.Name)) { job.Name = CleanName(item.Name); changed = true; }
      if (_clock.UtcNow < job.NextAttemptUtc && job.LastFailure is not null && !IsSourceFailure(job)) continue;
      try
      {
        var observation = InspectValidated(item, token, job.SteamManifestObserved, pass);
        pass.Projects.Add(key, observation);
        _steamWaiting.Remove(key);
        if (IsSourceFailure(job) && job.NextAttemptUtc != DateTimeOffset.MinValue)
        { job.NextAttemptUtc = DateTimeOffset.MinValue; changed = true; }
        changed |= Observe(job, observation, _clock.UtcNow);
        if (ReadyForCatalog(job, _clock.UtcNow)) ready.Add(item);
      }
      catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
      catch (SteamWorkshopBusyException) { changed |= MarkSteamWaiting(job); }
      catch (Exception error) { _steamWaiting.Remove(key); RecordFailure(job, error, FailureStage.Source); changed = true; }
    }
    token.ThrowIfCancellationRequested();
    // Keep durable products, provenance, suppression and retry history. If a
    // removed project returns it must establish stability and verify bytes again.
    foreach (var job in _jobs.Values)
    {
      if (present.ContainsKey(job.Key)) continue;
      if (job.Observations != 0) { job.Observations = 0; changed = true; }
      if (!_present.ContainsKey(job.Key)) continue;
      _verifiedSources.Remove(job.Key);
      foreach (var artifact in job.Artifacts) _verified.Remove(artifact.Path);
      _announced.Remove(job.Key + ":" + job.CompletedKey);
    }
    _catalogObservations = catalog;
    _present = present;
    _steamWaiting.RemoveWhere(key => !present.ContainsKey(key));
    if (changed) SaveState();
    RefreshLatestFailure();
    return ready;
  }
  private bool ReadyForCatalog(Job job, DateTimeOffset now) =>
    job.Observations >= 2 && now - job.StableSinceUtc >= StableInterval &&
    !job.Downloading && !_steamWaiting.Contains(job.Key);

  private static bool Observe(Job job, Observation observation, DateTimeOffset now)
  {
    var steamObserved = observation.SteamManifestPresent && !job.SteamManifestObserved;
    if (steamObserved) job.SteamManifestObserved = true;
    if (job.MetadataFingerprint != observation.Fingerprint || observation.Downloading)
    {
      var changed = job.MetadataFingerprint != observation.Fingerprint || !job.Downloading;
      job.MetadataFingerprint = observation.Fingerprint; job.SourceFingerprint = "";
      job.StableSinceUtc = now; job.Observations = 1; job.Downloading = observation.Downloading;
      if (changed) { job.CompletedKey = ""; ResetFailure(job); }
      return true;
    }
    if (job.Downloading) { job.Downloading = false; job.StableSinceUtc = now; job.Observations = 1; return true; }
    if (job.Observations == 0) job.StableSinceUtc = now;
    if (job.Observations < 2) { job.Observations++; return true; }
    return steamObserved;
  }
  private bool MarkSteamWaiting(Job job)
  {
    _steamWaiting.Add(job.Key);
    var changed = job.Observations != 0;
    job.Observations = 0; job.StableSinceUtc = _clock.UtcNow;
    return changed;
  }
  private static bool IsSourceFailure(Job job) => job.FailureStage == FailureStage.Source ||
    (job.FailureStage == FailureStage.Unknown && IsLegacySteamFailure(job.LastFailure));
  private static bool IsLegacySteamFailure(string? message) => message is not null &&
    ((message.Contains("appworkshop_431960.acf", StringComparison.OrdinalIgnoreCase) &&
      (message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) || message.Contains("另一个进程", StringComparison.Ordinal) ||
       message.Contains("其他进程", StringComparison.Ordinal))) ||
      message is "Steam 下载状态格式无效，等待下次检查。" or "Steam 下载状态文件无效，等待下次检查。");
  private static void ResetFailure(Job job)
  { job.Failures = 0; job.LastFailure = null; job.NextAttemptUtc = DateTimeOffset.MinValue; job.FailedAtUtc = default; job.FailureStage = FailureStage.Unknown; }
  private void ClearRecoveredSourceFailure(Job job)
  {
    if (!IsSourceFailure(job) || job.LastFailure is null) return;
    ResetFailure(job); SaveState(); RefreshLatestFailure();
  }
  private IEnumerable<Job> CurrentJobs => _present.Keys.Select(key => _jobs[key]);
  private void RefreshLatestFailure() => _latestFailure = _manifestFault ?? _cycleFailure ?? _discoveryFailure ?? _scanFailure ??
    CurrentJobs.Where(value => value.LastFailure is not null).OrderByDescending(value => value.FailedAtUtc).FirstOrDefault()?.LastFailure;
  private void RecordFailure(Job job, Exception error, FailureStage stage)
  {
    job.Failures = Math.Min(20, job.Failures + 1); job.FailedAtUtc = _clock.UtcNow;
    // Refresh the active error once after discovery, not once per item if a
    // shared Steam manifest is malformed.
    job.LastFailure = Clean(error.Message); job.FailureStage = stage; job.NextAttemptUtc = _clock.UtcNow + Backoff(job.Failures);
  }
  private static TimeSpan Backoff(int failures) => TimeSpan.FromSeconds(Math.Min(1800, 30 * (1 << Math.Clamp(failures - 1, 0, 6))));
  // Refresh the PNG once. The recorder still keys its movie by source and duration.
  private static string RequestKey(Job job, WallpaperAutoRenderOptions options, int webRevision = 2) => job.SourceFingerprint.Length == 0 ? "pending"
    : HashText(job.SourceFingerprint + (job.Kind == WallpaperKind.Image ? $":web-viewport-3840x2160-30-{options.VideoSeconds}-v{webRevision}" :
      job.Kind == WallpaperKind.Video ? ":original-video-v1" :
      options.GenerateVideo ? $":scene-png-4k30-{options.VideoSeconds}-v1" : ":scene-png-v1"));
  private static bool IsSuppressed(Job job, WallpaperAutoRenderOptions options) => job.SuppressedKey.Length > 0 &&
    (job.SuppressedKey == RequestKey(job, options) ||
     job.Kind == WallpaperKind.Image && job.SuppressedKey == RequestKey(job, options, webRevision: 1));
  private static bool IsPending(Job job, WallpaperAutoRenderOptions options) =>
    (job.Kind != WallpaperKind.Image || (options.RecordWebWallpapers && options.GenerateVideo)) &&
    !IsSuppressed(job, options) && job.CompletedKey != RequestKey(job, options);
  private long Generation { get { lock (_sync) return _generation; } }

  private void PublishProgress(WallpaperAutoRenderProgress value, long generation, CancellationToken token, CancellationTokenSource operation)
  {
    WallpaperAutoRenderSnapshot snapshot;
    lock (_sync)
    {
      if (token.IsCancellationRequested || generation != _generation || !ReferenceEquals(_operation, operation) ||
          _snapshot.Phase != WallpaperAutoRenderPhase.Generating) return;
      var percent = double.IsFinite(value.Percent) ? Math.Clamp(value.Percent, 0, 99) : 0;
      snapshot = _snapshot with { Progress = Math.Max(_snapshot.Progress, percent), Stage = Clean(value.Stage) };
      _snapshot = snapshot;
    }
    NotifyStatus(snapshot);
  }

  private void Publish(WallpaperAutoRenderPhase phase, string stage, string? name = null, double progress = 0, DateTimeOffset? next = null)
  {
    WallpaperAutoRenderSnapshot snapshot;
    lock (_sync)
    {
      var pending = CurrentJobs.Where(job => IsPending(job, _options)).ToArray();
      snapshot = new(phase, CurrentJobs.Count(job => !IsSuppressed(job, _options) && job.CompletedKey.Length > 0 && job.CompletedKey == RequestKey(job, _options)),
        Math.Max(0, pending.Length - (phase == WallpaperAutoRenderPhase.Generating ? 1 : 0)),
        pending.Count(job => job.Observations < 2 || _clock.UtcNow - job.StableSinceUtc < StableInterval || job.Downloading) +
          _steamWaiting.Count(key => pending.All(job => job.Key != key)),
        name, progress, stage, _latestFailure, _cacheBytes, _options.Enabled, _paused, next)
      { PerformancePauseReason = _performancePauseReason, SuppressedCount = CurrentJobs.Count(job => IsSuppressed(job, _options)) };
      _snapshot = snapshot;
    }
    NotifyStatus(snapshot);
  }
  private void PublishPassive(WallpaperAutoRenderPhase? phase = null, string? stage = null)
  {
    WallpaperAutoRenderSnapshot snapshot;
    lock (_sync)
    {
      phase ??= _stopping || _disposed ? WallpaperAutoRenderPhase.Stopped : !_options.Enabled ? WallpaperAutoRenderPhase.Disabled :
        _paused ? WallpaperAutoRenderPhase.Paused : _maintenanceRequests > 0 ? WallpaperAutoRenderPhase.MaintainingCache :
        _performancePauseReason is not null ? WallpaperAutoRenderPhase.WaitingConditions : WallpaperAutoRenderPhase.Idle;
      stage ??= phase == WallpaperAutoRenderPhase.Stopped ? "后台生成已停止" : phase == WallpaperAutoRenderPhase.Disabled ? "后台监测已关闭" :
        phase == WallpaperAutoRenderPhase.Paused ? "后台生成已暂停" : phase == WallpaperAutoRenderPhase.MaintainingCache ? "正在维护缓存" :
        phase == WallpaperAutoRenderPhase.WaitingConditions ? _performancePauseReason : "后台监测中";
      snapshot = _snapshot with { Phase = phase.Value, Stage = stage!, Enabled = _options.Enabled, IsPaused = _paused,
        PerformancePauseReason = _performancePauseReason };
      _snapshot = snapshot;
    }
    NotifyStatus(snapshot);
  }
  private void NotifyStatus(WallpaperAutoRenderSnapshot snapshot)
  {
    if (StatusChanged is not { } observers) return;
    foreach (EventHandler<WallpaperAutoRenderSnapshot> observer in observers.GetInvocationList())
      try { observer(this, snapshot); } catch { /* UI observers cannot abort durable work. */ }
  }
  private void NotifyCompleted(WallpaperEngineItem item, WallpaperAutoRenderResult result)
  {
    if (ItemCompleted is not { } observers) return;
    foreach (Action<WallpaperEngineItem, WallpaperAutoRenderResult> observer in observers.GetInvocationList())
      try { observer(item, result); } catch { /* Completion is already committed. */ }
  }
  private void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { } }
  private static void Cancel(CancellationTokenSource? source) { try { source?.Cancel(); } catch (ObjectDisposedException) { } }
  public async ValueTask DisposeAsync()
  {
    if (_disposed) return;
    await StopAsync().ConfigureAwait(false);
    lock (_sync) _disposed = true;
    _lifetime.Cancel(); _lease?.Dispose(); _loopCancellation?.Dispose(); _lifetime.Dispose();
    _cycle.Dispose(); _wake.Dispose();
  }

  private void LoadState()
  {
    if (_loaded) return;
    _loaded = true;
    try
    {
      SettingsStore.EnsureNoReparsePoints(_cacheRoot); Directory.CreateDirectory(_cacheRoot);
      SettingsStore.EnsureNoReparsePoints(_cacheRoot);
      var leasePath = Path.Combine(_cacheRoot, ".auto-render.lock"); SettingsStore.EnsureNoReparsePoints(leasePath);
      _lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      if (!File.Exists(_statePath)) return;
      var bytes = ReadBounded(_statePath, ManifestLimit); _stateHash = Convert.ToHexString(SHA256.HashData(bytes));
      using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 });
      UniqueFields(document.RootElement);
      var state = document.RootElement.Deserialize<State>(JsonOptions) ?? throw new InvalidDataException("后台任务记录为空。");
      if (state.Schema != 1 || state.Jobs is null || state.Jobs.Count > MaximumJobs) throw new InvalidDataException("后台任务记录版本或数量无效。");
      var retryLegacyWeb = false;
      foreach (var job in state.Jobs)
      {
        ValidateJob(job);
        // A38 could back off for 30 minutes looking for the old browser window.
        // Consume only that exact persisted failure once, keeping previous artifacts.
        if (job.Kind == WallpaperKind.Image && job.FailureStage == FailureStage.Generation &&
            Path.GetFileName(job.SourcePath).Equals(WorkshopProjectedCover.Descriptor, StringComparison.OrdinalIgnoreCase) &&
            job.LastFailure == "独立网页窗口尚未建立可验证的渲染区域。")
        { ResetFailure(job); retryLegacyWeb = true; }
        // A12 did not record provenance, but its exact sharing-violation
        // message proves that this source previously had a Steam manifest.
        if (IsLegacySteamFailure(job.LastFailure)) job.SteamManifestObserved = true;
        if (!_jobs.TryAdd(job.Key, job)) throw new InvalidDataException("后台任务记录包含重复项目。");
      }
      if (retryLegacyWeb) SaveState();
      RefreshLatestFailure();
    }
    catch (Exception error)
    { _jobs.Clear(); _manifestFault = _latestFailure = "后台任务记录无法安全读取，已停止自动生成：" + Clean(error.Message); }
  }
  private void SaveState()
  {
    if (_manifestFault is not null) throw new InvalidDataException(_manifestFault);
    var temporary = Path.Combine(_cacheRoot, ".auto-render-" + Guid.NewGuid().ToString("N") + ".tmp");
    try
    {
      var bytes = JsonSerializer.SerializeToUtf8Bytes(new State { Schema = 1, Jobs = _jobs.Values.OrderBy(job => job.Key).ToList() }, JsonOptions);
      if (bytes.Length > ManifestLimit) throw new InvalidDataException("后台任务记录超过大小上限，未覆盖原记录。");
      SettingsStore.EnsureNoReparsePoints(_statePath);
      var actual = File.Exists(_statePath) ? Convert.ToHexString(SHA256.HashData(ReadBounded(_statePath, ManifestLimit))) : null;
      if (actual != _stateHash) throw new IOException("后台任务记录已被其他程序修改，未覆盖原记录。");
      using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      { file.Write(bytes); file.Flush(true); }
      SettingsStore.EnsureNoReparsePoints(_statePath); SettingsStore.EnsureNoReparsePoints(temporary);
      File.Move(temporary, _statePath, overwrite: true);
      _stateHash = Convert.ToHexString(SHA256.HashData(bytes));
    }
    catch (Exception error)
    { _manifestFault = _latestFailure = "后台任务记录保存失败，已停止自动生成：" + Clean(error.Message); throw; }
    finally
    {
      SettingsStore.EnsureNoReparsePoints(_cacheRoot);
      if (File.Exists(temporary)) { SettingsStore.EnsureNoReparsePoints(temporary); File.Delete(temporary); }
    }
  }
  private void ValidateJob(Job job)
  {
    if (job is null || !Digest(job.Key) || job.SourcePath is null || job.SourcePath.Length > 4096 ||
        job.Key != HashText(LocalPath(job.SourcePath).ToUpperInvariant()) || job.Name is null || job.Name.Length > 256 || job.Name.Any(char.IsControl) ||
        (job.Kind is not (WallpaperKind.Scene or WallpaperKind.Video) &&
         !(job.Kind == WallpaperKind.Image && Path.GetFileName(job.SourcePath).Equals("project.json", StringComparison.OrdinalIgnoreCase))) ||
        !MaybeDigest(job.MetadataFingerprint) || !MaybeDigest(job.SourceFingerprint) ||
        !MaybeDigest(job.AttemptKey) || !MaybeDigest(job.CompletedKey) || !MaybeDigest(job.SuppressedKey) || job.Observations is < 0 or > 2 || job.Failures is < 0 or > 20 ||
        job.Artifacts is null || job.Artifacts.Count > 4 || job.LastFailure?.Length > 1000 || !Enum.IsDefined(job.FailureStage) ||
        job.StableSinceUtc > _clock.UtcNow.AddMinutes(5) || job.NextAttemptUtc > _clock.UtcNow.AddDays(2))
      throw new InvalidDataException("后台任务记录字段无效。");
    foreach (var artifact in job.Artifacts) ValidateArtifact(artifact);
    if (job.CompletedKey.Length > 0 && (job.SourceFingerprint.Length == 0 || job.Artifacts.Count == 0))
      throw new InvalidDataException("已完成任务缺少源指纹或成品记录。");
  }
  private sealed class State { public int Schema { get; set; } public List<Job> Jobs { get; set; } = new(); }
  private sealed class Job
  {
    public string Key { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string Name { get; set; } = "";
    public WallpaperKind Kind { get; set; }
    public string MetadataFingerprint { get; set; } = "";
    public string SourceFingerprint { get; set; } = "";
    public DateTimeOffset StableSinceUtc { get; set; }
    public int Observations { get; set; }
    public bool Downloading { get; set; }
    public bool SteamManifestObserved { get; set; }
    public string AttemptKey { get; set; } = "";
    public string CompletedKey { get; set; } = "";
    public string SuppressedKey { get; set; } = "";
    public List<WallpaperAutoRenderArtifact> Artifacts { get; set; } = new();
    public int Failures { get; set; }
    public DateTimeOffset NextAttemptUtc { get; set; }
    public DateTimeOffset FailedAtUtc { get; set; }
    public string? LastFailure { get; set; }
    public FailureStage FailureStage { get; set; }
  }
  private enum FailureStage { Unknown, Source, Generation }
  private sealed record Observation(string Fingerprint, bool Downloading, bool SteamManifestPresent);
  private sealed record SteamObservation(string Revision, bool Downloading, bool Present);
  private sealed record VerifiedArtifact(long Length, long ModifiedUtcTicks, string Hash);
  private sealed class SystemClock : IWallpaperAutoRenderClock
  { public DateTimeOffset UtcNow => DateTimeOffset.UtcNow; public Task DelayAsync(TimeSpan delay, CancellationToken token) => Task.Delay(delay, token); }
  private sealed class DirectProgress(Action<WallpaperAutoRenderProgress> report) : IProgress<WallpaperAutoRenderProgress>
  { public void Report(WallpaperAutoRenderProgress value) => report(value); }

  private static void ValidateItem(WallpaperEngineItem item)
  {
    if (item.Kind is not (WallpaperKind.Scene or WallpaperKind.Video) && !WorkshopProjectedCover.IsProject(item))
      throw new InvalidDataException("后台生成只接受已下载的场景或视频壁纸。");
    if (item.WorkshopId is null || item.WorkshopId.Length is < 1 or > 20 || !item.WorkshopId.All(char.IsAsciiDigit))
      throw new InvalidDataException("后台壁纸项目编号无效。");
    var root = LocalPath(item.WorkshopRoot); var project = LocalPath(item.ProjectDirectory); var media = LocalPath(item.MediaPath);
    if (!root.EndsWith(Path.DirectorySeparatorChar + Path.Combine("steamapps", "workshop", "content", "431960"), StringComparison.OrdinalIgnoreCase) ||
        !project.Equals(Path.Combine(root, item.WorkshopId), StringComparison.OrdinalIgnoreCase) || !Inside(project, media) ||
        Path.IsPathFullyQualified(item.RelativePath) || item.RelativePath.Split(new[] { '/', '\\' }).Any(part =>
          part is "" or "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
        !LocalPath(Path.Combine(project, item.RelativePath)).Equals(media, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("后台壁纸来源路径不符合 Workshop 项目范围。");
    if (!WorkshopProjectedCover.IsProject(item) && (item.Kind == WallpaperKind.Scene ? !Path.GetFileName(media).Equals("scene.pkg", StringComparison.OrdinalIgnoreCase) :
        !new[] { ".mp4", ".webm" }.Contains(Path.GetExtension(media), StringComparer.OrdinalIgnoreCase)))
      throw new InvalidDataException("后台壁纸来源类型无效。");
    SettingsStore.EnsureNoReparsePoints(media);
  }
  private static Observation Inspect(WallpaperEngineItem item, CancellationToken token, bool requireSteamManifest = false,
    InspectionPass? pass = null)
  {
    ValidateItem(item);
    return InspectValidated(item, token, requireSteamManifest, pass);
  }
  private static Observation InspectValidated(WallpaperEngineItem item, CancellationToken token, bool requireSteamManifest,
    InspectionPass? pass)
  {
    var media = new FileInfo(item.MediaPath);
    if (!media.Exists || media.Length <= 0) throw new IOException("壁纸源文件尚未下载完成。");
    var limit = item.Kind == WallpaperKind.Scene ? 512L * 1024 * 1024 : 128L * 1024 * 1024;
    if (WorkshopProjectedCover.IsProject(item))
    {
      if (!WorkshopProjectedCover.TryRead(item.WorkshopRoot, item.WorkshopId, out var project) ||
          project.Item.ProjectType != item.ProjectType || project.Item.Length != item.Length)
        throw new InvalidDataException("工坊项目描述已变更，等待下载稳定。");
    }
    else if (WorkshopOriginalStream.IsLargeVideo(item)) WorkshopOriginalStream.Validate(item);
    else if (media.Length > limit) throw new InvalidDataException(item.Kind == WallpaperKind.Video
      ? "原视频超过当前播放器的 128 MiB 上限，未重编码或截断。" : "场景包超过 512 MiB，暂不自动处理。");
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var file in TreeFiles(item.ProjectDirectory, 50000, token).OrderBy(file => file.FullName, StringComparer.OrdinalIgnoreCase))
    {
      var text = Path.GetRelativePath(item.ProjectDirectory, file.FullName).ToUpperInvariant() + "\0" + file.Length + "\0" + file.LastWriteTimeUtc.Ticks + "\n";
      hash.AppendData(Encoding.UTF8.GetBytes(text));
    }
    var steam = ReadSteamState(item, token, requireSteamManifest, pass);
    hash.AppendData(Encoding.UTF8.GetBytes("steam-project-revision\0" + steam.Revision));
    return new(Convert.ToHexString(hash.GetHashAndReset()), steam.Downloading, steam.Present);
  }
  private static string SourceHash(WallpaperEngineItem item, string metadata, CancellationToken token)
  {
    if (item.ProjectType == WorkshopProjectType.Web)
      return HashText(metadata + ":" + WallpaperSceneRenderer.WebContentHash(item.ProjectDirectory, token));
    var mediaHash = HashFile(item.MediaPath, item.Kind == WallpaperKind.Scene ? 512L * 1024 * 1024 : 128L * 1024 * 1024, token);
    var project = Path.Combine(item.ProjectDirectory, "project.json");
    var projectHash = File.Exists(project) ? HashFile(project, 4L * 1024 * 1024, token) : "no-project-json";
    return HashText(metadata + ":" + mediaHash + ":" + projectHash);
  }
  internal static void CheckCatalogDownload(WallpaperEngineItem item, CancellationToken token)
  {
    var observed = Inspect(item, token);
    if (observed.Downloading) throw new IOException("Steam 正在下载此项目，请在完成后重试。");
  }
  internal static string ReadSourceFingerprint(WallpaperEngineItem item, CancellationToken token = default)
  {
    token.ThrowIfCancellationRequested();
    var before = Inspect(item, token);
    if (before.Downloading) throw new IOException("Steam 仍在下载此壁纸，暂不能生成本地成品。");
    var fingerprint = SourceHash(item, before.Fingerprint, token);
    var after = Inspect(item, token, before.SteamManifestPresent);
    if (after.Downloading || after.Fingerprint != before.Fingerprint)
      throw new IOException("读取期间壁纸来源发生变化，请等待下载稳定后重试。");
    return fingerprint;
  }
  internal static IEnumerable<FileInfo> TreeFiles(string root, int maximum, CancellationToken token, bool useDirectoryMetadata = false)
  {
    SettingsStore.EnsureNoReparsePoints(root);
    var directories = new Stack<(string Path, int Depth)>(); directories.Push((root, 0)); var count = 0;
    while (directories.Count > 0)
    {
      var current = directories.Pop();
      token.ThrowIfCancellationRequested();
      if (current.Depth > 64) throw new InvalidDataException("壁纸目录层级过深。");
      if (current.Depth > 0) SettingsStore.EnsureNoReparsePoints(current.Path);
      foreach (var entry in new DirectoryInfo(current.Path).EnumerateFileSystemInfos())
      {
        token.ThrowIfCancellationRequested();
        if (++count > maximum) throw new InvalidDataException("壁纸目录包含过多文件。");
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("壁纸目录不能包含链接或重定向路径。");
        if ((entry.Attributes & FileAttributes.Directory) != 0) directories.Push((entry.FullName, current.Depth + 1));
        // Directory enumeration already returns the size on Windows. The
        // aggregate counter needs no second stat per file. Source validation
        // continues to obtain fresh attributes independently.
        else yield return useDirectoryMetadata ? (FileInfo)entry : new FileInfo(entry.FullName);
      }
    }
  }
  private void ValidateResultShape(WallpaperAutoRenderResult result, WallpaperKind kind, bool video)
  {
    if (result?.Artifacts is null || result.Artifacts.Count is < 1 or > 4 ||
        result.Artifacts.Select(artifact => artifact.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Artifacts.Count)
      throw new InvalidDataException("生成结果缺少成品或包含重复路径。");
    foreach (var artifact in result.Artifacts) ValidateArtifact(artifact);
    var image = result.Artifacts.Any(artifact => new[] { ".png", ".jpg", ".jpeg", ".webp" }.Contains(Path.GetExtension(artifact.Path), StringComparer.OrdinalIgnoreCase));
    var movie = result.Artifacts.Any(artifact => new[] { ".mp4", ".webm" }.Contains(Path.GetExtension(artifact.Path), StringComparer.OrdinalIgnoreCase));
    if (kind == WallpaperKind.Scene ? !image || (video && !movie) : !movie)
      throw new InvalidDataException("生成结果未包含要求的静态图片或视频成品。");
  }
  private void ValidateArtifact(WallpaperAutoRenderArtifact artifact)
  {
    if (artifact is null || artifact.Path is null || artifact.Path.Length > 4096 || !Inside(_cacheRoot, LocalPath(artifact.Path)) ||
        artifact.Length is <= 0 or > 512L * 1024 * 1024 || !Digest(artifact.Sha256))
      throw new InvalidDataException("成品记录路径、大小或校验值无效。");
    SettingsStore.EnsureNoReparsePoints(artifact.Path);
  }
  private async Task<bool> ArtifactsValidAsync(IReadOnlyList<WallpaperAutoRenderArtifact> artifacts, CancellationToken token)
  {
    try
    {
      foreach (var artifact in artifacts)
      {
        ValidateArtifact(artifact); var file = new FileInfo(artifact.Path);
        if (!file.Exists || file.Length != artifact.Length) return false;
        if (_verified.TryGetValue(artifact.Path, out var old) && old.Length == file.Length &&
            old.ModifiedUtcTicks == file.LastWriteTimeUtc.Ticks && old.Hash.Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
        var modified = file.LastWriteTimeUtc.Ticks;
        var digest = await Task.Run(() => HashFile(artifact.Path, 512L * 1024 * 1024, token), token).ConfigureAwait(false);
        if (!digest.Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        file.Refresh(); if (!file.Exists || file.Length != artifact.Length || file.LastWriteTimeUtc.Ticks != modified) return false;
        _verified[artifact.Path] = new(file.Length, file.LastWriteTimeUtc.Ticks, digest);
      }
      return artifacts.Count > 0;
    }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { return false; }
  }
  private static string HashFile(string path, long limit, CancellationToken token)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (stream.Length is <= 0 || stream.Length > limit) throw new InvalidDataException("壁纸文件大小超出读取限制。");
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var buffer = new byte[65536]; int read;
    while ((read = stream.Read(buffer)) > 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, read); }
    token.ThrowIfCancellationRequested(); return Convert.ToHexString(hash.GetHashAndReset());
  }
  private static byte[] ReadBounded(string path, int limit)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (stream.Length is < 1 || stream.Length > limit) throw new InvalidDataException("后台状态文件为空或超过大小上限。");
    var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes); return bytes;
  }
  private static string LocalPath(string path)
  {
    if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal))
      throw new InvalidDataException("后台缓存和壁纸来源必须使用完整本地路径。");
    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
  }
  private static bool Inside(string parent, string child) => child.StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
  private static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
  private static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
  private static bool MaybeDigest(string? value) => value == "" || Digest(value);
  private static string Clean(string? value) => new((value ?? "").Where(character => !char.IsControl(character)).Take(1000).ToArray());
  private static string CleanName(string? value) => new((value ?? "").Where(character => !char.IsControl(character)).Take(256).ToArray());
  private static void UniqueFields(JsonElement element)
  {
    if (element.ValueKind == JsonValueKind.Object)
    {
      var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var field in element.EnumerateObject())
      { if (!names.Add(field.Name)) throw new InvalidDataException("后台任务记录包含重复字段。"); UniqueFields(field.Value); }
    }
    else if (element.ValueKind == JsonValueKind.Array) foreach (var value in element.EnumerateArray()) UniqueFields(value);
  }

  // Single-cycle, serial use only. One stable double read and parse per
  // library, including a busy or malformed result. Never reuse a pass for a
  // manual import, a post-hash check or either side of the actual renderer.
  private sealed class InspectionPass
  {
    internal readonly Dictionary<string, Observation> Projects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Lazy<ValveNode?>> _libraries = new(StringComparer.OrdinalIgnoreCase);

    internal ValveNode? Read(string path, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      if (!_libraries.TryGetValue(path, out var snapshot))
      {
        // Bound the number of simultaneously retained 4 MiB manifest trees.
        if (_libraries.Count >= 4) _libraries.Clear();
        _libraries[path] = snapshot = new(() => ReadManifest(path, token));
      }
      return snapshot.Value;
    }
  }
  private static ValveNode? ReadManifest(string path, CancellationToken token)
  {
    var bytes = SteamWorkshopSnapshot.ReadIfPresent(path, false, token);
    if (bytes is null) return null;
    string text;
    try { text = new UTF8Encoding(false, true).GetString(bytes); }
    catch (DecoderFallbackException error) { throw new InvalidDataException("Steam 下载记录不是有效的 UTF-8 文本。", error); }
    var root = new ValveReader(text).Read();
    if (!root.Children.TryGetValue("AppWorkshop", out var app)) throw new InvalidDataException("Steam 下载状态格式无效，等待下次检查。");
    return app;
  }
  private static SteamObservation ReadSteamState(WallpaperEngineItem item, CancellationToken token, bool required,
    InspectionPass? pass)
  {
    var workshop = Directory.GetParent(item.WorkshopRoot)?.Parent?.FullName ?? throw new InvalidDataException("Steam Workshop 路径无效。");
    var downloading = Path.Combine(workshop, "downloads", "431960", item.WorkshopId);
    SettingsStore.EnsureNoReparsePoints(downloading);
    var inProgress = Directory.Exists(downloading) && Directory.EnumerateFileSystemEntries(downloading).Any();
    var acf = Path.Combine(workshop, "appworkshop_431960.acf");
    var app = pass == null ? ReadManifest(acf, token) : pass.Read(acf, token);
    if (app == null)
    {
      // The manifest is shared, but each project has its own Steam history.
      if (required) throw new SteamWorkshopBusyException();
      return new("unknown", inProgress, false);
    }
    app.Children.TryGetValue("WorkshopItemsInstalled", out var installed);
    app.Children.TryGetValue("WorkshopItemDetails", out var details);
    var hasInstalled = installed?.Children.TryGetValue(item.WorkshopId, out _) == true;
    var hasDetails = details?.Children.TryGetValue(item.WorkshopId, out _) == true;
    // An empty/rebuilding manifest is not confirmation that an on-disk source
    // finished downloading. Keep existing cache records while Steam fills it.
    if (!hasInstalled && !hasDetails) throw new SteamWorkshopBusyException();
    var current = hasInstalled ? installed!.Children[item.WorkshopId] : null;
    var detail = hasDetails ? details!.Children[item.WorkshopId] : null;
    var actual = current?.Values.GetValueOrDefault("manifest") ?? "";
    var expected = detail?.Values.GetValueOrDefault("latest_manifest");
    if (string.IsNullOrEmpty(expected) || expected == "0") expected = detail?.Values.GetValueOrDefault("manifest") ?? "";
    if ((hasInstalled && (string.IsNullOrWhiteSpace(actual) || actual == "0")) ||
        (hasDetails && (string.IsNullOrWhiteSpace(expected) || expected == "0"))) throw new SteamWorkshopBusyException();
    // Other projects and global Steam timestamps must not invalidate this one.
    var revision = HashText((hasInstalled ? "installed" : "missing") + "\0" + actual + "\0" + expected);
    var requiresUpdate = current is not null && current.Values.TryGetValue("NeedsUpdate", out var update) && update != "0";
    return new(revision, inProgress || !hasInstalled || requiresUpdate ||
      (actual.Length > 0 && expected.Length > 0 && actual != expected), true);
  }
  private sealed class ValveNode
  {
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ValveNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
  }
  private sealed class ValveReader(string text)
  {
    private int _position, _tokens;
    public ValveNode Read() { var value = Object(0, false); Space(); if (_position != text.Length) throw Invalid(); return value; }
    private ValveNode Object(int depth, bool nested)
    {
      if (depth > 16) throw Invalid(); var result = new ValveNode();
      while (true)
      {
        Space();
        if (_position == text.Length) { if (nested) throw Invalid(); return result; }
        if (text[_position] == '}') { if (!nested) throw Invalid(); _position++; return result; }
        var key = Quoted(); Space();
        if (result.Values.ContainsKey(key) || result.Children.ContainsKey(key)) throw Invalid();
        if (_position < text.Length && text[_position] == '{') { _position++; result.Children.Add(key, Object(depth + 1, true)); }
        else result.Values.Add(key, Quoted());
      }
    }
    private string Quoted()
    {
      Space(); if (++_tokens > 100000 || _position >= text.Length || text[_position++] != '"') throw Invalid();
      var value = new StringBuilder();
      while (_position < text.Length)
      {
        var character = text[_position++]; if (character == '"') return value.ToString();
        if (character == '\\') { if (_position >= text.Length) throw Invalid(); character = text[_position++]; if (character is not ('\\' or '"')) throw Invalid(); }
        if (char.IsControl(character) || value.Length >= 4096) throw Invalid(); value.Append(character);
      }
      throw Invalid();
    }
    private void Space()
    {
      while (_position < text.Length)
      {
        if (char.IsWhiteSpace(text[_position]) || (_position == 0 && text[_position] == '\ufeff')) { _position++; continue; }
        if (_position + 1 < text.Length && text[_position] == '/' && text[_position + 1] == '/')
        { while (_position < text.Length && text[_position] != '\n') _position++; continue; }
        break;
      }
    }
    private static InvalidDataException Invalid() => new("Steam 下载状态文件无效，等待下次检查。");
  }
}
