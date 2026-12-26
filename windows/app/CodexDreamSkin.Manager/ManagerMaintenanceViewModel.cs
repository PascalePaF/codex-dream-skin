namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private volatile bool _cacheBusy;
  private TaskCompletionSource _cacheIdle = CompletedCacheSignal();
  private string _cacheSummary = "点击「检查占用」查看缓存明细，确认后才会清理。";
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
  public bool ThemedConversationScroll
  {
    get => _settings.ThemedConversationScroll;
    set
    {
      if (_disposed || value == ThemedConversationScroll) return;
      ChangeSettings(s => s.ThemedConversationScroll = value, nameof(ThemedConversationScroll));
      _service.SetConversationScroll(ThemedConversationScroll);
      UpdateScrollStatus();
    }
  }
  private string _scrollStatus = "";
  public string ConversationScrollStatus => _scrollStatus;
  private void UpdateScrollStatus() => Set(ref _scrollStatus, ThemedConversationScroll
    ? _service.ConversationScrollStatus ?? "应用壁纸后，在前台展开左侧会话列表。"
    : "仅装饰可定位的会话列表。关闭后恢复原样。", nameof(ConversationScrollStatus));
  public bool LowGpuPlayback
  {
    get => _settings.LowGpuPlayback;
    set
    {
      if (_disposed || !CanSetManualPlayback || value == LowGpuPlayback) return;
      ChangeSettings(s => s.LowGpuPlayback = value, nameof(LowGpuPlayback));
      InitializePlaybackPolicy();
    }
  }
  public bool AdaptivePlayback
  {
    get => _settings.AdaptivePlayback;
    set
    {
      if (_disposed || value == AdaptivePlayback) return;
      ChangeSettings(s => s.AdaptivePlayback = value, nameof(AdaptivePlayback));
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
    _service.SetConversationScroll(ThemedConversationScroll);
    _service.SetPlaybackPolicy(LowGpuPlayback, AdaptivePlayback);
    RefreshPlaybackDecision();
  }
  internal void ObservePlaybackGpu(double? percentage)
  {
    if (_disposed || !AdaptivePlayback) return;
    _service.ObservePlaybackGpu(ShowManagerResourceUsage ? percentage : null);
    RefreshPlaybackDecision();
  }
  private bool _adaptiveVideoPlaying;
  internal bool AdaptiveVideoPlaying => _adaptiveVideoPlaying;
  internal void RefreshPlaybackDecision()
  {
    if (_disposed) return;
    UpdateScrollStatus();
    var status = _service.PlaybackStatus;
    Set(ref _adaptiveVideoPlaying, AdaptivePlayback && status is { IsPlaying: true, Video: not null },
      nameof(AdaptiveVideoPlaying));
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
  private bool _canManageCache = true;
  internal void NotifyMaintenanceAvailability() => Set(ref _canManageCache, CanManageCache, nameof(CanManageCache));
  internal Task WaitForCacheMaintenanceAsync(CancellationToken token) => Volatile.Read(ref _cacheIdle).Task.WaitAsync(token);
  private static TaskCompletionSource CompletedCacheSignal()
  { var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); signal.SetResult(); return signal; }
  private void SetCacheBusy(bool value)
  {
    if (_cacheBusy == value) return;
    if (value) Volatile.Write(ref _cacheIdle, new(TaskCreationOptions.RunContinuationsAsynchronously));
    _cacheBusy = value;
    if (!value) _cacheIdle.TrySetResult();
    Changed(nameof(IsCacheBusy)); Changed(nameof(CanEditLibrary)); NotifyMaintenanceAvailability(); ApplyAvailabilityChanged(); NotifyParameterState();
  }
  private async Task<string[]> CacheProtectionAsync(CancellationToken token)
  {
    var settings = CloneSettings();
    var items = await _library.ReadCatalogAsync(settings.LibraryPath, "", token);
    return settings.LocalWallpaperPaths.Concat(settings.WallpaperEngineImports.Select(reference => reference.RenderedImagePath ?? ""))
      .Concat(settings.WallpaperEngineImports.Select(reference => reference.RenderedVideoPath ?? ""))
      .Concat(items.Select(item => item.Path)).Concat(Wallpapers.Select(card => card.Item.Path))
      .Append(SelectedWallpaper?.Item.Path ?? "").Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
  }
  private CacheReview? _review;
  private bool _includeRenders;
  private int _age;
  private CancellationTokenSource? _cacheInspection;
  public bool InspectingCache => _cacheInspection != null;
  public bool HasCleanupPreview => _review is { Candidates.Length: > 0 };
  public string CleanupNotice => _review is { } review
    ? $"清理以上范围内的 {review.Candidates.Length} 个缓存文件，预计释放 {Size(review.Estimate)}。" : "";
  public static IReadOnlyList<CacheAge> CacheAges { get; } =
    [new(0, "不限时间"), new(7, "7 天以前"), new(30, "30 天以前"), new(90, "90 天以前")];
  public int MinimumCacheAge
  {
    get => _age;
    set { if (!IsCacheBusy && CacheAges.Any(age => age.Value == value) && Set(ref _age, value)) InvalidateCleanup(); }
  }
  public bool IncludeSceneCache
  {
    get => _includeRenders;
    set { if (!IsCacheBusy && Set(ref _includeRenders, value)) InvalidateCleanup(); }
  }
  private void InvalidateCleanup()
  {
    DismissCachePreview();
    _cacheSummary = "清理范围已更改，请重新检查占用。";
    Changed(nameof(CacheSummary)); CacheNotice("");
  }
  private void CacheNotice(string text) { _cacheResult = text; Changed(nameof(CacheResult)); }
  public void DismissCachePreview()
  {
    if (_review is null) return;
    _review = null; Changed(nameof(HasCleanupPreview)); Changed(nameof(CleanupNotice));
  }
  internal void CancelCacheInspection() => _cacheInspection?.Cancel();

  public async Task RefreshCacheAsync()
  {
    if (!CanManageCache) return;
    using var scan = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    var selection = new CacheSelection(IncludeSceneCache, MinimumCacheAge);
    DismissCachePreview(); SetCacheBusy(true);
    _cacheInspection = scan; Changed(nameof(InspectingCache)); CacheNotice("正在核对文件及使用状态…");
    try
    {
      var paths = await CacheProtectionAsync(scan.Token);
      var result = await _service.PreviewCleanupAsync(paths, selection, scan.Token);
      scan.Token.ThrowIfCancellationRequested();
      var totals = result.Totals;
      _cacheSummary = $"缓存目录共 {Size(totals.TotalBytes)}　·　{totals.FileCount:N0} 个文件\n" +
        $"受保护 {Size(result.Protected)}　·　其他保留 {Size(result.Other)}　·　本次可清理 {Size(result.Estimate)}\n" +
        $"可清理明细　节能副本 {Size(result.Proxies)}　·　临时文件 {Size(result.Temporary)}　·　场景成品 {Size(result.Renders)}";
      Changed(nameof(CacheSummary));
      if (result.Candidates.Length > 0) _review = result;
      Changed(nameof(HasCleanupPreview)); Changed(nameof(CleanupNotice));
      CacheNotice(HasCleanupPreview ? "" : "当前范围内没有可清理的缓存。");
    }
    catch (OperationCanceledException) when (scan.IsCancellationRequested) { CacheNotice("已取消检查，未清理文件。"); }
    catch (Exception error) { CacheNotice("检查未完成，未清理文件。"); ReportError(error); }
    finally { _cacheInspection = null; Changed(nameof(InspectingCache)); SetCacheBusy(false); }
  }
  public async Task CleanCacheAsync()
  {
    if (!CanManageCache || _review is not { } approved) return;
    DismissCachePreview(); SetCacheBusy(true); CacheNotice("正在复核并清理已确认的缓存…");
    try
    {
      var protectedPaths = await CacheProtectionAsync(_lifetime.Token);
      var result = await _service.CleanCacheAsync(protectedPaths, _autoRenderMonitor, _lifetime.Token,
        approved, _preferences.VerifyCacheBaseline);
      CacheNotice($"已清理 {result.DeletedFiles} 个文件，释放 {Size(result.FreedBytes)}。跳过 {result.SkippedFiles} 个占用中或已变化的文件。");
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    catch (InvalidOperationException error) { CacheNotice(error.Message); }
    catch (Exception error) { CacheNotice("清理未完成，请重新检查占用。"); ReportError(error); }
    finally
    {
      _cacheSummary = "点击「检查占用」查看最新明细。"; Changed(nameof(CacheSummary));
      SetCacheBusy(false);
    }
  }
  public async Task ResumeCleanedGenerationAsync()
  {
    if (!CanManageCache || _autoRenderMonitor is null) return;
    try { await _autoRenderMonitor.ResumeCleanedAsync(_lifetime.Token); _cacheResult = "已恢复这些项目的自动生成。"; Changed(nameof(CacheResult)); }
    catch (Exception error) { ReportError(error); }
  }
  private static string Size(long bytes) => bytes switch
  {
    0 => "0 B",
    < 1024 => $"{bytes} B",
    < 1024 * 1024 => $"{bytes / 1024d:0.#} KiB",
    _ => bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):0.00} GiB" : $"{bytes / (1024d * 1024):0.0} MiB"
  };
}

public partial class ManagerWindow
{
  private async void OnRefreshCache(object sender, System.Windows.RoutedEventArgs args) => await _viewModel.RefreshCacheAsync();
  private void OnCancelCacheInspection(object sender, System.Windows.RoutedEventArgs args) => _viewModel.CancelCacheInspection();
  private void OnDismissCleanup(object sender, System.Windows.RoutedEventArgs args) => _viewModel.DismissCachePreview();
  private async void OnCleanCache(object sender, System.Windows.RoutedEventArgs args) => await _viewModel.CleanCacheAsync();
  private async void OnResumeCleaned(object sender, System.Windows.RoutedEventArgs args) => await _viewModel.ResumeCleanedGenerationAsync();
}
