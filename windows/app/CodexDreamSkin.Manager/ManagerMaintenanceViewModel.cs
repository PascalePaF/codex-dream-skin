namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private volatile bool _cacheBusy;
  private TaskCompletionSource _cacheIdle = CompletedCacheSignal();
  private string _cacheSummary = "点击刷新，查看缓存占用。";
  private string _cacheResult = "";
  private int _libraryOperations;
  private void BeginLibraryOperation() { Interlocked.Increment(ref _libraryOperations); NotifyMaintenanceAvailability(); }
  private void EndLibraryOperation() { Interlocked.Decrement(ref _libraryOperations); NotifyMaintenanceAvailability(); }
  public bool IsCacheBusy => _cacheBusy;
  public bool CanManageCache => !_cacheBusy && !IsApplying && !IsImportQueueBusy && !IsUpdateReserved && !IsBatchEditing &&
    _recyclingProjects.Count == 0 && _libraryOperations == 0 && _sceneReferenceSync.IsCompleted && !_stoppingGeneration;
  public bool CanEditLibrary => !_cacheBusy && !IsUpdateReserved && !_stoppingGeneration;
  public string CacheDirectory => _service.NativeDataRoot;
  internal WallpaperDisplaySession DisplaySession => _service.DisplaySession;
  public bool LowGpuPlayback
  {
    get => _settings.LowGpuPlayback;
    set
    {
      if (_disposed || !CanSetManualPlayback || value == LowGpuPlayback) return;
      ChangeSettings(s => s.LowGpuPlayback = value, nameof(LowGpuPlayback), invalidatePlaylist: false);
      InitializePlaybackPolicy();
    }
  }
  public bool AdaptivePlayback
  {
    get => _settings.AdaptivePlayback;
    set
    {
      if (_disposed || value == AdaptivePlayback) return;
      ChangeSettings(s => s.AdaptivePlayback = value, nameof(AdaptivePlayback), invalidatePlaylist: false);
      Changed(nameof(CanSetManualPlayback));
      InitializePlaybackPolicy();
    }
  }
  public bool CanSetManualPlayback => !AdaptivePlayback;
  private bool _effectiveLowGpuPlayback;
  public bool EffectiveLowGpuPlayback => _effectiveLowGpuPlayback;
  private string _playbackDecision = "";
  public string PlaybackDecision => _playbackDecision;
  internal void InitializePlaybackPolicy()
  {
    _service.SetPlaybackPolicy(LowGpuPlayback, AdaptivePlayback);
    RefreshPlaybackDecision();
  }
  internal void ObservePlaybackGpu(double? percentage)
  {
    if (_disposed || !AdaptivePlayback) return;
    _service.ObservePlaybackGpu(ShowManagerResourceUsage ? percentage : null);
    RefreshPlaybackDecision();
  }
  internal void RefreshPlaybackDecision()
  {
    if (_disposed) return;
    var status = _service.PlaybackStatus;
    var reduced = AdaptivePlayback ? status?.Reduced == true : LowGpuPlayback;
    Set(ref _effectiveLowGpuPlayback, reduced, nameof(EffectiveLowGpuPlayback));
    Set(ref _playbackDecision, DescribePlaybackDecision(AdaptivePlayback, reduced, status), nameof(PlaybackDecision));
  }

  internal static string DescribePlaybackDecision(bool adaptive, bool reduced, WallpaperAdaptiveStatus? status)
  {
    var mode = (adaptive ? "智能 · " : "手动 · ") + (reduced ? "低 GPU" : "按需播放");
    if (status?.Video is not { } video)
      return mode + " · 应用动态壁纸后显示实际解码尺寸。";
    if (status.Reason.Length > 0) mode += " · " + status.Reason;
    if (adaptive && !status.HasGpuReading) mode += " · GPU 暂无读数，按窗口和供电判断";
    static string Pixels(Size size) => $"{size.Width} × {size.Height}";
    var detail = video.IsProxy ? $"副本 {Pixels(video.DecodedSize)}（原片 {Pixels(video.SourceSize)}）" :
      $"原片 {Pixels(video.DecodedSize)}";
    if (video.IsPreparing) detail += " · 正在准备 " + Pixels(video.TargetSize);
    else if (video.Reason.Length > 0 && (status.Reason.Length == 0 || !video.Reason.StartsWith(status.Reason, StringComparison.Ordinal)))
      detail += " · " + video.Reason;
    return mode + "\n实际解码 · " + detail;
  }
  public string CacheSummary => _cacheSummary;
  public string CacheResult => _cacheResult;
  public int CacheLimitGiB
  {
    get => _settings.CacheLimitGiB;
    set { if (value is >= 1 and <= 1024 && value != CacheLimitGiB) ChangeAutoRenderSettings(s => s.CacheLimitGiB = value, nameof(CacheLimitGiB)); }
  }
  public bool GenerateOnlyOnAcPower
  {
    get => _settings.GenerateOnlyOnAcPower;
    set { if (value != GenerateOnlyOnAcPower) ChangeAutoRenderSettings(s => s.GenerateOnlyOnAcPower = value, nameof(GenerateOnlyOnAcPower)); }
  }
  public bool GenerateOnlyWhenIdle
  {
    get => _settings.GenerateOnlyWhenIdle;
    set { if (value != GenerateOnlyWhenIdle) ChangeAutoRenderSettings(s => s.GenerateOnlyWhenIdle = value, nameof(GenerateOnlyWhenIdle)); }
  }
  public bool PauseGenerationWhenFullscreen
  {
    get => _settings.PauseGenerationWhenFullscreen;
    set { if (value != PauseGenerationWhenFullscreen) ChangeAutoRenderSettings(s => s.PauseGenerationWhenFullscreen = value, nameof(PauseGenerationWhenFullscreen)); }
  }
  public int GenerationIdleSeconds
  {
    get => _settings.GenerationIdleSeconds;
    set { if (value is >= 15 and <= 3600 && value != GenerationIdleSeconds) ChangeAutoRenderSettings(s => s.GenerationIdleSeconds = value, nameof(GenerationIdleSeconds)); }
  }
  internal void NotifyMaintenanceAvailability() => Changed(nameof(CanManageCache));
  internal Task WaitForCacheMaintenanceAsync(CancellationToken token) => Volatile.Read(ref _cacheIdle).Task.WaitAsync(token);
  private static TaskCompletionSource CompletedCacheSignal()
  { var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); signal.SetResult(); return signal; }
  private void SetCacheBusy(bool value)
  {
    if (_cacheBusy == value) return;
    if (value) Volatile.Write(ref _cacheIdle, new(TaskCreationOptions.RunContinuationsAsynchronously));
    _cacheBusy = value;
    if (!value) _cacheIdle.TrySetResult();
    Changed(nameof(IsCacheBusy)); Changed(nameof(CanEditLibrary)); NotifyMaintenanceAvailability(); ApplyAvailabilityChanged();
  }
  private async Task<string[]> CacheProtectionAsync(CancellationToken token)
  {
    var settings = CloneSettings();
    var items = await _loadLibrary(settings.LibraryPath, "", token);
    return settings.LocalWallpaperPaths.Concat(settings.WallpaperEngineImports.Select(reference => reference.RenderedImagePath ?? ""))
      .Concat(settings.WallpaperEngineImports.Select(reference => reference.RenderedVideoPath ?? ""))
      .Concat(items.Select(item => item.Path)).Concat(Wallpapers.Select(card => card.Item.Path))
      .Append(SelectedWallpaper?.Item.Path ?? "").Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
  }
  public async Task RefreshCacheAsync()
  {
    if (!CanManageCache) return;
    SetCacheBusy(true);
    try { await ReadCacheAsync(await CacheProtectionAsync(_lifetime.Token)); }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    catch (Exception error) { ReportError(error); }
    finally { SetCacheBusy(false); }
  }
  private async Task ReadCacheAsync(IReadOnlyCollection<string> protectedPaths)
  {
    var snapshot = await _service.InspectCacheAsync(protectedPaths, _lifetime.Token);
    _cacheSummary = $"共 {Size(snapshot.TotalBytes)} · 图片 {Size(snapshot.ImageBytes)} · 视频 {Size(snapshot.VideoBytes)}\n可清理 {Size(snapshot.ReclaimableBytes)} · 临时文件 {Size(snapshot.TemporaryBytes)}";
    Changed(nameof(CacheSummary));
  }
  public async Task CleanCacheAsync()
  {
    if (!CanManageCache) return;
    SetCacheBusy(true); _cacheResult = "正在检查并清理闲置缓存…"; Changed(nameof(CacheResult));
    try
    {
      var protectedPaths = await CacheProtectionAsync(_lifetime.Token);
      var result = await _service.CleanCacheAsync(protectedPaths, _autoRenderMonitor, _lifetime.Token);
      _cacheResult = $"已清理 {result.DeletedFiles} 个文件，释放 {Size(result.FreedBytes)}。保留 {result.SkippedFiles} 个正在使用或已变化的文件。";
      Changed(nameof(CacheResult)); await ReadCacheAsync(protectedPaths);
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    catch (Exception error) { _cacheResult = "清理未完成，已有文件保留。"; Changed(nameof(CacheResult)); ReportError(error); }
    finally { SetCacheBusy(false); }
  }
  public async Task ResumeCleanedGenerationAsync()
  {
    if (!CanManageCache || _autoRenderMonitor is null) return;
    try { await _autoRenderMonitor.ResumeCleanedAsync(_lifetime.Token); _cacheResult = "已恢复这些项目的自动生成。"; Changed(nameof(CacheResult)); }
    catch (Exception error) { ReportError(error); }
  }
  private static string Size(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):0.00} GiB" : $"{bytes / (1024d * 1024):0.0} MiB";
}

public partial class ManagerWindow
{
  private async void OnRefreshCache(object sender, System.Windows.RoutedEventArgs args) => await _viewModel.RefreshCacheAsync();
  private async void OnCleanCache(object sender, System.Windows.RoutedEventArgs args) => await _viewModel.CleanCacheAsync();
  private async void OnResumeCleaned(object sender, System.Windows.RoutedEventArgs args) => await _viewModel.ResumeCleanedGenerationAsync();
}
