namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel : IWallpaperImportQueue
{
  private readonly bool _enableImportQueue;
  private ManagerImportQueue? _importQueue;
  private int _importStatusPending;
  private WallpaperImportQueueSnapshot _importQueueStatus = WallpaperImportQueueSnapshot.Empty;
  public WallpaperImportQueueSnapshot ImportQueueStatus => _importQueueStatus;
  public bool IsImportQueueBusy => _importQueue?.Snapshot.IsBusy == true;
  public bool CanEnqueueImports => !_disposed && !_stoppingGeneration && !IsUpdateReserved;
  public event EventHandler<WallpaperImportQueueSnapshot>? ImportQueueChanged;

  public async Task InitializeImportQueueAsync()
  {
    if (!_enableImportQueue || _disposed || _stoppingGeneration) return;
    try { await GetImportQueueAsync(); }
    catch (Exception error) { ReportError(error); }
  }

  private async Task<ManagerImportQueue> GetImportQueueAsync()
  {
    if (_disposed || _stoppingGeneration) throw new InvalidOperationException("管理器正在退出，无法添加导入任务。");
    if (_importQueue is null)
    {
      _importQueue = new ManagerImportQueue(PrepareQueuedImportAsync, CommitQueuedImportAsync,
        Path.Combine(_service.NativeDataRoot, "import-queue-state.json"));
      _importQueue.StatusChanged += OnImportQueueChanged;
    }
    await _importQueue.InitializeAsync();
    return _importQueue;
  }

  private void OnImportQueueChanged(object? sender, WallpaperImportQueueSnapshot snapshot)
  {
    // Thousands of quick validations must not flood the dispatcher or
    // retain an entire sequence of old failure pages while the UI is busy.
    if (Interlocked.Exchange(ref _importStatusPending, 1) != 0) return;
    PostToUi(() =>
    {
      Interlocked.Exchange(ref _importStatusPending, 0);
      _importQueueStatus = _importQueue?.Snapshot ?? snapshot;
      Changed(nameof(ImportQueueStatus)); Changed(nameof(IsImportQueueBusy));
      NotifyMaintenanceAvailability();
      ImportQueueChanged?.Invoke(this, _importQueueStatus);
    });
  }

  private async Task<WallpaperImportSubmission> SubmitImportAsync(ManagerImportQueue queue,
    IReadOnlyList<WallpaperEngineItem> items, string? groupId, CancellationToken token)
  {
    if (!CanEnqueueImports) throw new InvalidOperationException("正在准备更新或退出，暂时无法添加导入任务。");
    // Cover off-thread validation and the atomic write before a queued job
    // becomes visible to automatic updates and cache maintenance.
    BeginLibraryOperation();
    try { return await queue.EnqueueAsync(items, groupId, token); }
    finally { EndLibraryOperation(); }
  }

  public async Task<WallpaperImportEnqueueResult> EnqueueWallpaperEngineAsync(IReadOnlyList<WallpaperEngineItem> items,
    CancellationToken cancellationToken = default)
  {
    try
    {
      if (!CanEnqueueImports) throw new InvalidOperationException("正在准备更新或退出，暂时无法添加导入任务。");
      var groupId = SelectedGroup is { CanEditMembers: true } target ? target.Id : null;
      var queue = await GetImportQueueAsync();
      return (await SubmitImportAsync(queue, items, groupId, cancellationToken)).Enqueued;
    }
    catch (OperationCanceledException) { throw; }
    catch (Exception error) { ReportError(error); throw; }
  }

  // Existing callers can still await their batch result. The picker itself
  // uses EnqueueWallpaperEngineAsync and never owns the rendering lifetime.
  public async Task ImportWallpaperEngineAsync(IReadOnlyList<WallpaperEngineItem> imported)
  {
    var result = await ImportWallpaperEngineAsync(imported, null, CancellationToken.None);
    if (result.Failures.Count > 0) ReportError(new InvalidOperationException(result.Failures[0].Message));
  }
  public async Task<WallpaperImportResult> ImportWallpaperEngineAsync(IReadOnlyList<WallpaperEngineItem> imported,
    IProgress<WallpaperImportProgress>? progress, CancellationToken cancellationToken)
  {
    var groupId = SelectedGroup is { CanEditMembers: true } target ? target.Id : null;
    var queue = await GetImportQueueAsync();
    var keys = imported.Select(ManagerImportQueue.KeyFor).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var startCompleted = queue.Snapshot.CompletedCount;
    void Report(object? _, WallpaperImportQueueSnapshot snapshot) => progress?.Report(new(
      Math.Clamp(snapshot.CompletedCount - startCompleted, 0, imported.Count), imported.Count, snapshot.CurrentName, snapshot.Stage));
    queue.StatusChanged += Report;
    try
    {
      var submission = await SubmitImportAsync(queue, imported, groupId, cancellationToken);
      try { return await submission.Completion.WaitAsync(cancellationToken); }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        await queue.CancelAsync(request => request.TargetGroupId == groupId && keys.Contains(ManagerImportQueue.KeyFor(request.Item)));
        return await submission.Completion;
      }
    }
    finally { queue.StatusChanged -= Report; }
  }

  private async Task<WallpaperItem> PrepareQueuedImportAsync(WallpaperEngineItem source, IProgress<string> progress, CancellationToken queueToken)
  {
    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(queueToken, _lifetime.Token);
    var token = cancellation.Token;
    if (IsCacheBusy) progress.Report("等待缓存整理完成");
    await WaitForCacheMaintenanceAsync(token).ConfigureAwait(false);
    var item = await _service.PrepareWallpaperEngineImportAsync(source, token, progress, AutoGenerateVideoSeconds).ConfigureAwait(false);
    token.ThrowIfCancellationRequested();
    return item;
  }

  private async Task<string> CommitQueuedImportAsync(IReadOnlyList<ManagerImportQueue.PreparedImport> batch,
    IProgress<string> progress, CancellationToken queueToken)
  {
    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(queueToken, _lifetime.Token);
    var token = cancellation.Token;
    var group = batch[0].Request.TargetGroupId;
    if (batch.Any(entry => entry.Request.TargetGroupId != group))
      throw new InvalidDataException("导入目标分组不一致。");
    var items = batch.Select(entry => entry.Item).ToArray();
    var destination = "壁纸库";
    await CommitImportOnUiAsync(() =>
    {
      if (_disposed || _stoppingGeneration) throw new OperationCanceledException(token);
      if (batch.Any(entry => _recyclingProjects.Contains(entry.Request.Item.ProjectDirectory)))
        throw new InvalidDataException("这个工坊项目正在移入回收站。");
      SaveSettings(settings =>
      {
        if (group is { } requested && requested != WallpaperLibraryState.FavoritesGroupId &&
            !settings.LibraryGroups.Any(candidate => candidate.Id == requested))
          throw new InvalidOperationException("原目标分组已删除，请在其他分组重新导入。");
        string? automaticId = null;
        if (settings.AutoGroupWallpaperEngine)
        {
          var automatic = FindEngineGroup(settings);
          automaticId = automatic.Id;
          WallpaperLibraryState.AddToGroup(settings, automatic.Id, items);
          destination = automatic.Name;
        }
        else if (group is null or WallpaperLibraryState.FavoritesGroupId)
          WallpaperLibraryState.RestoreToLibrary(settings, items);
        if (group is { } groupId && groupId != automaticId)
        {
          WallpaperLibraryState.AddToGroup(settings, groupId, items);
          destination = WallpaperLibraryState.DisplayName(settings, groupId);
        }
      });
      // Add a newly created import group without replacing the selected group
      // object or notifying a page switch. Existing cards are reconciled by
      // ReloadLibraryAsync, including an active user search.
      try
      {
        AppendMissingGroups();
        _ = ReloadLibraryAsync();
        foreach (var entry in batch)
        {
          AttachPreviouslyCompletedDownload(entry.Request.Item);
          var reference = entry.Item.WallpaperEngineReference;
          if (RenderedSceneFiles.HasReference(reference) || WorkshopMediaFiles.HasVideo(reference))
            NoteWorkshopMediaAvailable(entry.Item.Path);
        }
      }
      catch (Exception error) { ReportError(error); } // The library save already committed.
    }, token).ConfigureAwait(false);
    progress.Report($"已保存到「{destination}」");
    return destination;
  }

  // Cancellation wins until the callback begins. Once its synchronous library
  // save starts, report the committed result rather than a misleading cancel.
  // The cancelled pending callback also lets shutdown drain without pumping UI.
  private Task CommitImportOnUiAsync(Action commit, CancellationToken token)
  {
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var phase = 0;
    var registration = token.Register(() =>
    {
      if (Interlocked.CompareExchange(ref phase, 2, 0) == 0) completion.TrySetCanceled(token);
    });
    void Run()
    {
      if (Interlocked.CompareExchange(ref phase, 1, 0) != 0) return;
      try { commit(); completion.TrySetResult(); }
      catch (Exception error) { completion.TrySetException(error); }
    }
    if (_uiContext is null || ReferenceEquals(SynchronizationContext.Current, _uiContext)) Run();
    else _uiContext.Post(_ => Run(), null);
    return FinishAsync();
    async Task FinishAsync() { try { await completion.Task.ConfigureAwait(false); } finally { registration.Dispose(); } }
  }

  public async Task CancelWallpaperImportsAsync()
  {
    if (_importQueue is not null) await _importQueue.CancelAsync();
  }
  public string DescribeImportTarget(string? groupId) =>
    groupId is null ? "壁纸库" : Groups.FirstOrDefault(group => group.Id == groupId)?.Name ?? "原分组已删除";

  public async Task RetryFailedImportsAsync()
  {
    var queue = await GetImportQueueAsync();
    if (!CanEnqueueImports) throw new InvalidOperationException("正在准备更新或退出，暂时无法重试。");
    BeginLibraryOperation();
    try { await queue.RetryFailedAsync(); }
    finally { EndLibraryOperation(); }
  }

  public async Task ClearFailedImportsAsync()
  {
    var queue = await GetImportQueueAsync();
    if (!CanEnqueueImports) throw new InvalidOperationException("正在准备更新或退出，暂时无法清空失败记录。");
    await queue.ClearFailedAsync();
  }
  public async Task CancelQueuedImportAsync(WallpaperItem item)
  {
    if (_importQueue is null) return;
    await _importQueue.CancelAsync(request => MatchesImport(item, request.Item));
  }
  public async Task CancelQueuedImportProjectAsync(string projectDirectory)
  {
    if (_importQueue is null) return;
    var full = Path.GetFullPath(projectDirectory);
    await _importQueue.CancelAsync(request => string.Equals(Path.GetFullPath(request.Item.ProjectDirectory), full, StringComparison.OrdinalIgnoreCase));
  }
  private static bool MatchesImport(WallpaperItem item, WallpaperEngineItem source)
  {
    var reference = item.WallpaperEngineReference;
    return reference is not null
      ? !string.IsNullOrWhiteSpace(reference.WorkshopRoot) && string.Equals(reference.WorkshopId, source.WorkshopId, StringComparison.Ordinal) &&
        string.Equals(Path.GetFullPath(reference.WorkshopRoot), Path.GetFullPath(source.WorkshopRoot), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(reference.RelativePath.Replace('/', '\\'), source.RelativePath.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase)
      : string.Equals(Path.GetFullPath(item.Path), Path.GetFullPath(source.MediaPath), StringComparison.OrdinalIgnoreCase);
  }
  public async Task StopImportQueueAsync()
  {
    if (_importQueue is not null) await _importQueue.StopAsync();
  }
  private void DisposeImportQueue()
  {
    if (_importQueue is null) return;
    _importQueue.StatusChanged -= OnImportQueueChanged;
    try { _importQueue.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    catch (Exception error) { Program.AppendErrorLog(error); }
  }
}
