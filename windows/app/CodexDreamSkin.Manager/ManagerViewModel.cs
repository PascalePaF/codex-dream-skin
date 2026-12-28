using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace CodexDreamSkin.Manager;

// The view owns layout and transient editors. This state layer owns drafts,
// library metadata and operations, and never shows or activates a window.
internal abstract class ObservableState : INotifyPropertyChanged
{
  public event PropertyChangedEventHandler? PropertyChanged;
  protected void Changed([CallerMemberName] string? name = null) =>
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
  protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
  {
    if (EqualityComparer<T>.Default.Equals(field, value)) return false;
    field = value; Changed(name); return true;
  }
}

internal sealed record FitChoice(WallpaperFitMode Value, string Label);

internal sealed partial class ManagerViewModel : ObservableState, IDisposable
{
  private readonly DreamSkinService _service;
  private readonly WallpaperApplication _application;
  private readonly ManagerSettingsSession _preferences;
  private readonly WallpaperPresentationProfiles _presentationStore;
  private readonly Dictionary<string, WallpaperEditHistory> _presentationHistories = new(StringComparer.OrdinalIgnoreCase);
  private Dictionary<string, WallpaperPresentation> _presentations = new(StringComparer.OrdinalIgnoreCase);
  private readonly object _presentationGate = new();
  private readonly object _presentationStorageGate = new();
  private string? _presentationKey;
  private Exception? _presentationLoadError;
  private long _presentationRevision, _savedPresentationRevision;
  private readonly WallpaperLibraryBrowser _library;
  private LibraryGroupIndex? _libraryIndex;
  private long _libraryIndexVersion, _libraryIndexCreated;
  internal Func<long> LibraryClock { get; init; } = static () => Environment.TickCount64;
  internal long LibraryIndexLifetimeMs { get; init; } = 30_000;
  internal Task GroupNavigationReady { get; private set; } = Task.CompletedTask;
  private readonly WallpaperThumbnailCache _thumbnailCache;
  private readonly LibraryThumbnails _thumbnails;
  internal bool UsesViewportThumbnailBudget => _thumbnails.UsesViewport;
  internal (long Bytes, int Entries, int Decodes, int Hits, int PeakWorkers, int PeakPending) ThumbnailStatistics => _thumbnailCache.Statistics;
  private readonly bool _enableStartupIntegration;
  private readonly bool _enableAutoRender;
  private readonly SynchronizationContext? _uiContext;
  private WallpaperAutoRenderMonitor? _autoRenderMonitor;
  private WallpaperAutoRenderSnapshot _autoRenderSnapshot = new(WallpaperAutoRenderPhase.Idle,
    0, 0, 0, null, 0, "等待监测", null, 0, true, false, null);
  private bool _generationPaused;
  private bool _stoppingGeneration;
  private readonly Dictionary<string, WallpaperEngineItem> _pendingGeneratedScenes = new(StringComparer.OrdinalIgnoreCase);
  private Task _sceneReferenceSync = Task.CompletedTask;
  private DateTime _nextSceneReferenceSyncUtc;
  private string? _sceneReferenceSyncError;
  private readonly WallpaperFileRemoval _fileRemoval;
  private readonly HashSet<string> _recyclingProjects = new(StringComparer.OrdinalIgnoreCase);
  private readonly CancellationTokenSource _lifetime = new();
  private AppSettings _settings => _preferences.Current;
  private WallpaperPresentation _draft;
  private WallpaperCard? _selectedWallpaper;
  private LibraryGroup? _selectedGroup;
  private string _searchText = "";
  private string _message = "";
  private bool _isErrorMessage;
  private bool _isApplying;
  private bool _isPaused;
  private bool _hasWallpaper;
  private bool _clientRunning;
  private bool _runtimeStatusError;
  private bool _wallpaperAutomaticallyPaused;
  private WallpaperApplyState _applyState;
  private double _applyProgress;
  private string _applyStatusText = "";
  private bool _isSettingsPage;
  private bool _libraryExpanded = true;
  private bool _initialized;
  private bool _disposed;
  private long _draftRevision;
  private long _savedSelectionRevision;
  private long _messageRevision;
  private string? _shownHostError;
  private bool _failedAfterApply;
  private string _clientStatus = "";
  private string _wallpaperStatus = "";
  private string? _activeWallpaperName;

  public ManagerViewModel(DreamSkinService service, SettingsStore store, bool enableStartupIntegration = true,
    WallpaperFileRemoval? fileRemoval = null,
    Func<string, string?, CancellationToken, Task<IReadOnlyList<WallpaperItem>>>? loadLibrary = null,
    bool enableAutoRender = false, bool enableImportQueue = false, WallpaperThumbnailCache? thumbnailCache = null)
  {
    _service = service; _enableStartupIntegration = enableStartupIntegration;
    _application = new(service.ApplySelectionAsync, () => service.DisplaySession.PauseReason is not null);
    _enableAutoRender = enableAutoRender; _enableImportQueue = enableImportQueue; _uiContext = SynchronizationContext.Current;
    var catalog = new WallpaperCatalog();
    _library = new(loadLibrary ?? catalog.LoadAsync, service.WorkshopContentRoots, service.NativeDataRoot, _lifetime.Token);
    _loadPlaylistLibrary = loadLibrary ?? catalog.LoadForPlaylistAsync;
    _thumbnailCache = thumbnailCache ?? new WallpaperThumbnailCache(
      recover: (item, token) => service.GetPreviewWallpaperAsync(item, token, WallpaperMediaMode.Still));
    _thumbnails = new(_thumbnailCache, Wallpapers, LibraryPageCards, () => SelectedWallpaper, _lifetime.Token,
      () => SetMessage("部分缩略图暂时无法读取。", true));
    _fileRemoval = fileRemoval ?? new WallpaperFileRemoval(Path.Combine(service.NativeDataRoot, "file-removal-journal"));
    _preferences = new(store, enableStartupIntegration ? AutoStartManager.SetEnabled : null);
    _service.AllowTemporarySceneCover = _settings.AllowTemporarySceneCover;
    InitializePlaybackPolicy();
    _draft = WallpaperPresentation.Default;
    _presentationStore = new WallpaperPresentationProfiles(Path.Combine(service.NativeDataRoot, "wallpaper-presentations.json"));
    try { _presentations = _presentationStore.Load(); }
    catch (Exception error) { _presentationLoadError = error; }
    _editorFile = new(Path.Combine(service.NativeDataRoot, EditorMemory.FileName));
    try { _editorMemory = _editorFile.Load(EditorMemory.Load); }
    catch (Exception error) { _editorError = error; _editorMemory = new(); }
    RefreshGroups();
    RestorePlaylistMemory();
  }

  public static IReadOnlyList<FitChoice> FitChoices { get; } = new[]
  {
    new FitChoice(WallpaperFitMode.Fill, "填充"), new FitChoice(WallpaperFitMode.Fit, "适应"),
    new FitChoice(WallpaperFitMode.Stretch, "拉伸"), new FitChoice(WallpaperFitMode.Center, "居中"),
    new FitChoice(WallpaperFitMode.Tile, "平铺"), new FitChoice(WallpaperFitMode.SmartFill, "智能铺满"),
    new FitChoice(WallpaperFitMode.MirrorFit, "镜像延展"),
  };
  public LibraryCardCollection Wallpapers { get; } = new();
  internal SharedWallpaperVideo? VideoForPreview(WallpaperCard card) => _service.VideoForPreview(card.Item, DraftPresentation);
  public ObservableCollection<LibraryGroup> Groups { get; } = new();
  public Task ThumbnailsReady => _thumbnails.Ready;
  public WallpaperCard? SelectedWallpaper
  {
    get => _selectedWallpaper;
    set
    {
      // A list clearing its selection during filtering must not clear a draft.
      if (value is null || ReferenceEquals(value, _selectedWallpaper) || IsCacheBusy || IsUpdateReserved) return;
      SelectWallpaper(value);
    }
  }
  public LibraryGroup? SelectedGroup
  {
    get => _selectedGroup;
    set
    {
      if (value is null || _selectedGroup?.Id == value.Id) return;
      _selectedGroup = value; BeginLibraryScope(); PlaylistGroupChanged(); Changed(); IsSettingsPage = false;
      GroupNavigationReady = LoadLibraryScopeAsync(reportErrors: true, locate: null, switchGroup: true);
    }
  }
  public string SearchText
  {
    get => _searchText;
    set
    {
      if (!Set(ref _searchText, value ?? "")) return;
      BeginLibraryScope();
      // Invalidate immediately, not after the debounce: an older scan must not
      // repaint the library while the user is already typing a different query.
      _ = LoadLibraryScopeAsync(reportErrors: true, locate: null, debounce: true);
    }
  }
  public int RevealPercent
  {
    get => _draft.RevealPercent;
    set
    {
      value = Math.Clamp(value, 0, 100);
      SetDraft(_draft with { RevealPercent = value });
      Changed(nameof(DisplayExplanation));
      Changed(nameof(RevealWarning));
    }
  }
  public WallpaperFitMode FitMode
  {
    get => _draft.Fit;
    set
    {
      if (!Enum.IsDefined(value) || value == _draft.Fit) return;
      SetDraft(_draft with { Fit = value });
    }
  }
  public bool IsApplying { get => _isApplying; private set { if (Set(ref _isApplying, value)) { ApplyAvailabilityChanged(); NotifyMaintenanceAvailability(); } } }
  public WallpaperPresentation DraftPresentation => _draft;
  public double ZoomPercent
  {
    get => _draft.ZoomPercent;
    set => SetDraft(_draft with { ZoomPercent = value });
  }
  public double OffsetXPercent
  {
    get => _draft.OffsetXPercent;
    set => SetDraft(_draft with { OffsetXPercent = value });
  }
  public double OffsetYPercent
  {
    get => _draft.OffsetYPercent;
    set => SetDraft(_draft with { OffsetYPercent = value });
  }
  public double CropLeftPercent
  {
    get => _draft.CropLeftPercent;
    set => SetDraft(_draft with { CropLeftPercent = value });
  }
  public double CropRightPercent
  {
    get => _draft.CropRightPercent;
    set => SetDraft(_draft with { CropRightPercent = value });
  }
  public double CropTopPercent
  {
    get => _draft.CropTopPercent;
    set => SetDraft(_draft with { CropTopPercent = value });
  }
  public double CropBottomPercent
  {
    get => _draft.CropBottomPercent;
    set => SetDraft(_draft with { CropBottomPercent = value });
  }
  public bool HasManualCrop => _draft.HasManualCrop;
  public string FitPreviewHint => FitMode switch
  {
    WallpaperFitMode.Fill => "等比铺满窗口，超出窗口的部分会被裁掉。",
    WallpaperFitMode.SmartFill when HasManualCrop => "按手动裁切的范围等比铺满，已暂停自动识别黑边。",
    WallpaperFitMode.SmartFill => "先尝试识别并去除素材黑边，再等比铺满窗口。",
    WallpaperFitMode.MirrorFit when HasManualCrop => "手动裁切后用镜像延展画面边缘，已暂停自动识别黑边。",
    WallpaperFitMode.MirrorFit => "先尝试去除素材黑边，再用镜像延展画面边缘。",
    WallpaperFitMode.Fit => "等比适应窗口，画面比例不同时会留边。",
    WallpaperFitMode.Stretch => "沿两个方向拉伸到窗口大小，画面比例可能改变。",
    WallpaperFitMode.Center => "按原始像素居中，超出窗口的部分不可见。",
    WallpaperFitMode.Tile => "按原始像素重复排列画面。",
    _ => ""
  };
  internal void ResetManualCrop()
  {
    if (!CanEditParameters || !HasManualCrop) return;
    FinishSettingsEdit();
    SetDraft(_draft.WithoutManualCrop(), notifyAll: true);
  }
  public int Brightness
  {
    get => _draft.Brightness;
    set => SetDraft(_draft with { Brightness = value });
  }
  public double Exposure
  {
    get => _draft.Exposure;
    set => SetDraft(_draft with { Exposure = value });
  }
  public int Temperature
  {
    get => _draft.Temperature;
    set => SetDraft(_draft with { Temperature = value });
  }
  public int Tint
  {
    get => _draft.Tint;
    set => SetDraft(_draft with { Tint = value });
  }
  public int Highlights
  {
    get => _draft.Highlights;
    set => SetDraft(_draft with { Highlights = value });
  }
  public int Shadows
  {
    get => _draft.Shadows;
    set => SetDraft(_draft with { Shadows = value });
  }
  public int Whites
  {
    get => _draft.Whites;
    set => SetDraft(_draft with { Whites = value });
  }
  public int Blacks
  {
    get => _draft.Blacks;
    set => SetDraft(_draft with { Blacks = value });
  }
  public int Vibrance
  {
    get => _draft.Vibrance;
    set => SetDraft(_draft with { Vibrance = value });
  }
  public int Contrast
  {
    get => _draft.Contrast;
    set => SetDraft(_draft with { Contrast = value });
  }
  public int Saturation
  {
    get => _draft.Saturation;
    set => SetDraft(_draft with { Saturation = value });
  }
  public int Hue
  {
    get => _draft.Hue;
    set => SetDraft(_draft with { Hue = value });
  }
  public double Gamma
  {
    get => _draft.Gamma;
    set => SetDraft(_draft with { Gamma = value });
  }
  public double PlaybackSpeed
  {
    get => _draft.PlaybackSpeed;
    set => SetDraft(_draft with { PlaybackSpeed = value });
  }
  public bool IsMuted
  {
    get => _draft.IsMuted;
    set => SetDraft(_draft with { IsMuted = value });
  }
  public bool PauseWhenFullscreen
  {
    get => _draft.PauseWhenFullscreen;
    set => SetDraft(_draft with { PauseWhenFullscreen = value });
  }
  public bool PauseOnBattery
  {
    get => _draft.PauseOnBattery;
    set => SetDraft(_draft with { PauseOnBattery = value });
  }
  private void SetDraft(WallpaperPresentation next, [CallerMemberName] string? property = null, bool notifyAll = false, bool remember = true)
  {
    if (_disposed) return;
    next = ForSource(SelectedWallpaper?.Item.ProjectType, next);
    if (next == _draft) return;
    try { next.Validate(); }
    catch (ArgumentException error) { Changed(property); ReportError(error); return; }
    var fitChanged = _draft.Fit != next.Fit || _draft.HasManualCrop != next.HasManualCrop;
    CurrentSettingsHistory?.Set(next);
    _draft = next;
    if (remember) RememberEditedParameters();
    if (notifyAll) NotifyPresentationProperties();
    else
    {
      Changed(property);
      if (fitChanged) { Changed(nameof(HasManualCrop)); Changed(nameof(FitPreviewHint)); }
    }
    DraftChanged(); NotifySettingsHistory();
  }
  public void ResetAdvancedSettings()
  {
    var next = WallpaperPresentation.Default with { RevealPercent = _draft.RevealPercent, Fit = _draft.Fit,
      DisplayMode = _draft.DisplayMode, MediaMode = _draft.MediaMode };
    FinishSettingsEdit();
    SetDraft(next, notifyAll: true);
  }
  public event EventHandler? WallpaperSelectionChanging;
  private WallpaperEditHistory? CurrentSettingsHistory => _presentationKey is { } key &&
    _presentationHistories.TryGetValue(key, out var history) ? history : null;
  public bool CanUndo => !_disposed && CurrentSettingsHistory?.CanUndo == true;
  public bool CanRedo => !_disposed && CurrentSettingsHistory?.CanRedo == true;
  public int UndoHistoryLimit
  {
    get => _settings.UndoHistoryLimit;
    set
    {
      if (value == UndoHistoryLimit || _disposed) return;
      if (value is < 1 or > 100) { Changed(); ReportError(new ArgumentOutOfRangeException(nameof(UndoHistoryLimit), "历史记录步数须为 1–100。")); return; }
      try
      {
        SaveSettings(settings => settings.UndoHistoryLimit = value, invalidatePlaylist: false);
        foreach (var history in _presentationHistories.Values) history.SetCapacity(value);
        Changed(); NotifySettingsHistory();
      }
      catch (Exception error) { Changed(); ReportError(error); }
    }
  }
  public void BeginSettingsEdit()
  {
    if (_disposed) return;
    CurrentSettingsHistory?.BeginEdit(); NotifySettingsHistory();
  }
  public void EndSettingsEdit()
  {
    if (_disposed) return;
    CurrentSettingsHistory?.EndEdit(); NotifySettingsHistory();
    if (CurrentSettingsHistory?.IsEditing != true && FlushPresentationProfiles() is { } error) ReportError(error);
  }
  private void FinishSettingsEdit()
  { CurrentSettingsHistory?.EndEdit(all: true); NotifySettingsHistory(); }
  public void UndoSettings() => ReplaySettings(redo: false);
  public void RedoSettings() => ReplaySettings(redo: true);
  private void ReplaySettings(bool redo)
  {
    if (_disposed || CurrentSettingsHistory is not { } history) return;
    FinishSettingsEdit();
    if (!(redo ? history.Redo() : history.Undo())) return;
    _draft = history.Current; RememberEditedParameters(); NotifyPresentationProperties(); DraftChanged();
    NotifySettingsHistory();
  }
  private void NotifySettingsHistory() { Changed(nameof(CanUndo)); Changed(nameof(CanRedo)); }
  public bool SaveParametersOnApply
  {
    get => _settings.SaveParametersOnApply;
    set
    {
      if (value != _settings.SaveParametersOnApply && !_disposed)
      {
        DismissPlaylistChoice();
        ChangeSettings(settings => settings.SaveParametersOnApply = value, nameof(SaveParametersOnApply));
        NotifyParameterState();
      }
    }
  }
  private void SaveAppliedPresentation(WallpaperItem item, WallpaperPresentation presentation)
  {
    if (!SaveParametersOnApply || _disposed) return;
    var key = WallpaperLibraryState.KeyFor(item);
    lock (_presentationGate)
    {
      if (!_presentations.TryGetValue(key, out var saved) || saved != presentation)
      {
        _presentations[key] = presentation;
        _presentationRevision++;
      }
    }
    if (FlushPresentationProfiles() is { } error)
    {
      SetMessage("壁纸已应用，但参数未保存。当前会话仍保留这些设置。\n" + error.Message, true);
      NotifyParameterState();
    }
    else CompleteParameterSave(key, presentation);
  }
  private Exception? FlushPresentationProfiles()
  {
    try { PersistPresentationProfiles(); return null; } catch (Exception error) { return error; }
  }
  private void PersistPresentationProfiles()
  {
    // Only successful Apply snapshots and explicitly confirmed batch color changes
    // belong here. Unsubmitted preview drafts persist separately.
    lock (_presentationStorageGate)
    {
      Dictionary<string, WallpaperPresentation> snapshot; long revision;
      lock (_presentationGate)
      {
        if (_disposed || _presentationRevision == _savedPresentationRevision) return;
        snapshot = new(_presentations, StringComparer.OrdinalIgnoreCase); revision = _presentationRevision;
      }
      _presentationStore.Save(snapshot);
      lock (_presentationGate) _savedPresentationRevision = revision;
    }
  }
  private void NotifyPresentationProperties()
  {
    foreach (var name in new[] { nameof(RevealPercent), nameof(FitMode), nameof(DisplayMode), nameof(DisplayExplanation), nameof(RevealWarning), nameof(MediaMode), nameof(MediaModeAvailable), nameof(MediaModeHint), nameof(ZoomPercent),
      nameof(OffsetXPercent), nameof(OffsetYPercent), nameof(HasManualCrop), nameof(FitPreviewHint), nameof(CropLeftPercent), nameof(CropRightPercent),
      nameof(CropTopPercent), nameof(CropBottomPercent), nameof(Brightness), nameof(Contrast),
      nameof(Exposure), nameof(Temperature), nameof(Tint), nameof(Highlights), nameof(Shadows),
      nameof(Whites), nameof(Blacks), nameof(Vibrance),
      nameof(Saturation), nameof(Hue), nameof(Gamma), nameof(PlaybackSpeed), nameof(IsMuted),
      nameof(PauseWhenFullscreen), nameof(PauseOnBattery) }) Changed(name);
  }
  public bool IsPaused { get => _isPaused; private set { if (Set(ref _isPaused, value)) Changed(nameof(ActivePlaybackSummary)); } }
  public bool ClientRunning { get => _clientRunning; private set { if (Set(ref _clientRunning, value)) Changed(nameof(ClientHasError)); } }
  public bool ClientHasError => !ClientRunning && ApplyState == WallpaperApplyState.Failed;
  public bool WallpaperHasError => _runtimeStatusError || ApplyState == WallpaperApplyState.Failed;
  public bool WallpaperAutomaticallyPaused { get => _wallpaperAutomaticallyPaused; private set { if (Set(ref _wallpaperAutomaticallyPaused, value)) Changed(nameof(ActivePlaybackSummary)); } }
  public bool WallpaperRunning => _hasWallpaper;
  public WallpaperApplyState ApplyState
  {
    get => _applyState;
    private set
    {
      if (value != WallpaperApplyState.Failed) _failedAfterApply = false;
      if (!Set(ref _applyState, value)) return;
      Changed(nameof(ClientHasError)); Changed(nameof(WallpaperHasError));
    }
  }
  public double ApplyProgress { get => _applyProgress; private set => Set(ref _applyProgress, value); }
  public string ApplyStatusText { get => _applyStatusText; private set => Set(ref _applyStatusText, value); }
  public bool CanApply => !IsApplying && !_playlistSwitching && !IsCacheBusy && !IsUpdateReserved &&
    !_stoppingGeneration && SelectedWallpaper is not null;
  public bool CanPause => IsApplying || _hasWallpaper || IsPaused;
  public string ClientStatus { get => _clientStatus; private set => Set(ref _clientStatus, value); }
  public string WallpaperStatus { get => _wallpaperStatus; private set => Set(ref _wallpaperStatus, value); }
  public string ActiveWallpaperName => _activeWallpaperName ?? "未设置";
  public bool CanCopyActiveWallpaperName => _activeWallpaperName is not null;
  public string LibraryCountText => $"{Wallpapers.Count} 个壁纸";
  public bool IsSettingsPage { get => _isSettingsPage; set => Set(ref _isSettingsPage, value); }
  public bool LibraryExpanded { get => _libraryExpanded; set => Set(ref _libraryExpanded, value); }
  public string Message { get => _message; private set { if (Set(ref _message, value)) Changed(nameof(HasMessage)); } }
  public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
  public bool IsErrorMessage { get => _isErrorMessage; private set => Set(ref _isErrorMessage, value); }
  public string Version => Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
  public string LibraryPath => _settings.LibraryPath;
  public double SidebarFraction => _settings.SidebarFraction;
  public double LibraryFraction => _settings.LibraryFraction;
  internal ManagerWindowPlacement? WindowPlacement => _settings.WindowPlacement is { IsValid: true } placement ? placement : null;
  internal void SaveWindowPlacement(ManagerWindowPlacement placement)
  {
    if (_disposed || !placement.IsValid || placement == _settings.WindowPlacement) return;
    try { SaveSettings(settings => settings.WindowPlacement = placement, invalidatePlaylist: false); }
    catch (Exception error) { ReportError(error); }
  }
  public int CardWidth
  {
    get => _settings.WallpaperCardWidth;
    set
    {
      if (value is not (180 or 226 or 300) || value == CardWidth) return;
      ChangeSettings(settings => settings.WallpaperCardWidth = value, nameof(CardWidth));
    }
  }
  public bool CloseToTray
  {
    get => _settings.MinimizeToTrayOnClose;
    set { if (value != CloseToTray) ChangeSettings(settings => settings.MinimizeToTrayOnClose = value, nameof(CloseToTray)); }
  }
  public bool IsLightTheme
  {
    get => _settings.IsLightTheme;
    set { if (value != IsLightTheme) ChangeSettings(settings => settings.IsLightTheme = value, nameof(IsLightTheme)); }
  }
  public bool StartWithWindows
  {
    get => _settings.StartWithWindows;
    set
    {
      if (_disposed || value == StartWithWindows) return;
      try { _preferences.SetStartup(value); Changed(); }
      catch (Exception error) { Changed(); ReportError(error); }
    }
  }

  public bool AutoGenerateEnabled
  {
    get => _settings.AutoGenerateEnabled;
    set { if (value != AutoGenerateEnabled) ChangeAutoRenderSettings(settings => settings.AutoGenerateEnabled = value, nameof(AutoGenerateEnabled)); }
  }
  public bool AutoGenerateVideo
  {
    get => _settings.AutoGenerateVideo;
    set { if (value != AutoGenerateVideo) ChangeAutoRenderSettings(settings => settings.AutoGenerateVideo = value, nameof(AutoGenerateVideo)); }
  }
  public int AutoGenerateVideoSeconds
  {
    get => _settings.AutoGenerateVideoSeconds;
    set
    {
      if (value is 5 or 10 or 15 or 30 && value != AutoGenerateVideoSeconds)
        ChangeAutoRenderSettings(settings => settings.AutoGenerateVideoSeconds = value, nameof(AutoGenerateVideoSeconds));
    }
  }
  public bool GenerationIsPaused => _generationPaused;
  public bool GenerationCanPause => AutoGenerateEnabled && !_stoppingGeneration &&
    _autoRenderSnapshot.Phase is not (WallpaperAutoRenderPhase.Stopping or WallpaperAutoRenderPhase.Stopped);
  public string GenerationPauseLabel => GenerationIsPaused ? "继续生成" : "暂停生成";
  public string GenerationCurrentItem => _autoRenderSnapshot.CurrentName ?? "";
  public string GenerationLastError => _sceneReferenceSyncError ?? _autoRenderSnapshot.LatestFailure ?? "";
  public bool GenerationHasError => GenerationLastError.Length > 0;
  public string GenerationQueueText => $"已完成 {_autoRenderSnapshot.CompletedCount} · 排队 {_autoRenderSnapshot.QueuedCount} · 等待下载稳定 {_autoRenderSnapshot.WaitingCount}" +
    (_autoRenderSnapshot.SuppressedCount > 0 ? $" · 清理后暂缓 {_autoRenderSnapshot.SuppressedCount}" : "");
  public string GenerationCacheText => $"本地缓存 {_autoRenderSnapshot.CacheBytes / (1024d * 1024 * 1024):0.00} / {CacheLimitGiB} GiB · 余量不足时先处理放得下的任务";
  public string GenerationStatusText => !AutoGenerateEnabled ? "自动监测已关闭" : _stoppingGeneration ? "正在结束后台生成…" :
    _autoRenderSnapshot.Phase == WallpaperAutoRenderPhase.CacheFull ? _autoRenderSnapshot.Stage :
    GenerationIsPaused && _autoRenderSnapshot.Phase != WallpaperAutoRenderPhase.Pausing ? "后台生成已暂停" :
    _autoRenderSnapshot.Stage;
  public string GenerationSummaryText => !AutoGenerateEnabled ? "自动生成已关闭" : GenerationIsPaused ? "自动生成已暂停" :
    _autoRenderSnapshot.Phase == WallpaperAutoRenderPhase.Generating ? "后台生成 · " + GenerationCurrentItem :
    _autoRenderSnapshot.Phase == WallpaperAutoRenderPhase.WaitingConditions ? "自动生成 · 等待运行条件" :
    _autoRenderSnapshot.Phase == WallpaperAutoRenderPhase.MaintainingCache ? "自动生成 · 整理缓存中" :
    _autoRenderSnapshot.Phase == WallpaperAutoRenderPhase.CacheFull ? "自动生成 · 缓存余量不足" :
    GenerationHasError ? "自动生成 · 查看状态" : $"自动生成 · 已完成 {_autoRenderSnapshot.CompletedCount}";

  private WallpaperAutoRenderOptions AutoRenderOptions() => new(AutoGenerateEnabled, AutoGenerateVideo, AutoGenerateVideoSeconds,
    CacheLimitGiB * 1024L * 1024 * 1024, GenerateOnlyOnAcPower, GenerateOnlyWhenIdle, PauseGenerationWhenFullscreen, GenerationIdleSeconds, AutoGroupWallpaperEngine, RecordWebWallpapers);
  private void ChangeAutoRenderSettings(Action<AppSettings> action, string property)
  {
    ChangeSettings(action, property);
    _autoRenderMonitor?.UpdateOptions(AutoRenderOptions());
    NotifyAutoRenderProperties();
  }
  internal void UpdateAutoRenderSnapshot(WallpaperAutoRenderSnapshot snapshot)
  {
    if (_disposed) return;
    _autoRenderSnapshot = snapshot; _generationPaused = snapshot.IsPaused;
    NotifyAutoRenderProperties();
  }
  private void NotifyAutoRenderProperties()
  {
    foreach (var name in new[] { nameof(GenerationStatusText), nameof(GenerationCurrentItem), nameof(GenerationQueueText),
      nameof(GenerationCacheText), nameof(GenerationLastError), nameof(GenerationSummaryText), nameof(GenerationIsPaused),
      nameof(GenerationCanPause), nameof(GenerationHasError), nameof(GenerationPauseLabel) }) Changed(name);
  }
  public Task ToggleGenerationPauseAsync()
  {
    if (!GenerationCanPause) return Task.CompletedTask;
    _generationPaused = !_generationPaused;
    _autoRenderMonitor?.SetPaused(_generationPaused); NotifyAutoRenderProperties();
    return Task.CompletedTask;
  }
  public void OpenGeneratedFolder()
  {
    try
    {
      var directory = _service.NativeDataRoot;
      SettingsStore.EnsureNoReparsePoints(directory); Directory.CreateDirectory(directory);
      var start = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true };
      start.ArgumentList.Add(directory); System.Diagnostics.Process.Start(start)?.Dispose();
    }
    catch (Exception error) { ReportError(error); }
  }
  public async Task StopAutoRenderAsync()
  {
    _stoppingGeneration = true; NotifyAutoRenderProperties();
    var stoppingImports = StopImportQueueAsync();
    _wallpaperHealth?.Cancel();
    CancelCacheInspection();
    _scheduleCancellation?.Cancel();
    StopPlaylist();
    await Task.WhenAll(_playlistWork, _scheduleWork);
    var failures = new List<Exception>();
    async Task Stop(Func<Task> action)
    {
      try { await action(); }
      catch (Exception error) { lock (failures) failures.Add(error); }
    }
    await Stop(StopUpdatesAsync);
    await Stop(() => stoppingImports);
    _lifetime.Cancel();
    await Stop(() => _qualityWork);
    await Stop(() => _cacheIdle.Task);
    await Task.WhenAll(Stop(() => _autoRenderMonitor?.StopAsync() ?? Task.CompletedTask), Stop(_service.ShutdownMediaPreparationAsync));
    if (failures.Count != 0) throw new AggregateException("后台任务停止时出现问题，已尝试结束所有任务。", failures);
  }
  private void StartAutoRender()
  {
    if (!_enableAutoRender || _disposed || _stoppingGeneration || _autoRenderMonitor is not null) return;
    _autoRenderMonitor = _service.CreateAutoRenderMonitor(AutoRenderOptions());
    _autoRenderMonitor.UpdateExcludedSources(_settings.ExcludedWallpaperKeys);
    _autoRenderMonitor.StatusChanged += (sender, snapshot) => PostToUi(() => UpdateAutoRenderSnapshot(snapshot));
    _autoRenderMonitor.DownloadsReady += items => PostToUi(() => _ = CatalogDownloadedWallpapersAsync(items));
    _autoRenderMonitor.ItemCompleted += (item, result) => PostToUi(() => _ = QueueGeneratedSceneSyncAsync(item, result));
    _service.SceneStillReady += OnSceneStillReady;
    _autoRenderMonitor.Start();
    _ = RestorePreviousMoviesAsync();
  }
  private void PostToUi(Action action)
  {
    if (_disposed) return;
    if (_uiContext is null) action();
    else _uiContext.Post(_ => { if (!_disposed) action(); }, null);
  }
  internal Task QueueGeneratedSceneSyncAsync(WallpaperEngineItem item, WallpaperAutoRenderResult? result = null)
  {
    if (_disposed || _stoppingGeneration || (item.Kind != WallpaperKind.Scene && result is null)) return Task.CompletedTask;
    if (result is not null) _pendingWorkshopArtifacts[Path.GetFullPath(item.MediaPath)] = result;
    // A still-ready event and its later movie completion can share the very
    // same discovery object. Give each receipt a distinct queue identity.
    _pendingGeneratedScenes[Path.GetFullPath(item.MediaPath)] = item with { };
    if (_sceneReferenceSync.IsCompleted && DateTime.UtcNow >= _nextSceneReferenceSyncUtc)
      _sceneReferenceSync = SynchronizeGeneratedReferencesAsync();
    return _sceneReferenceSync;
  }
  internal Task RetryGeneratedSceneSyncAsync()
  {
    if (_disposed || _stoppingGeneration || !_sceneReferenceSync.IsCompleted) return _sceneReferenceSync;
    _sceneReferenceSync = SynchronizeGeneratedReferencesAsync();
    return _sceneReferenceSync;
  }
  private async Task SynchronizeGeneratedReferencesAsync()
  {
    // Yield before invoking completion handlers so the task field is assigned
    // even when the first item was removed and can be discarded synchronously.
    await Task.Yield();
    var finished = new List<KeyValuePair<string, WallpaperEngineItem>>();
    void Retry(Exception error)
    {
      _sceneReferenceSyncError = "成品已保存，壁纸库预览等待同步：" + error.Message;
      _nextSceneReferenceSyncUtc = DateTime.UtcNow.AddSeconds(30);
    }
    foreach (var pending in _pendingGeneratedScenes.ToArray())
    {
      if (_disposed || _stoppingGeneration) return;
      try { await RememberAutomaticallyGeneratedSceneAsync(pending.Value); finished.Add(pending); }
      catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
      catch (Exception error) { Retry(error); }
    }
    // Reconcile the grid once for the entire batch. Keep both the receipts
    // and the UI-dirty flag if persistence succeeded but a scan was interrupted.
    if (_workshopGridDirty)
    {
      if (!await ReloadLibraryAsync(reportErrors: false))
      { Retry(new IOException("预览列表稍后刷新。")); NotifyAutoRenderProperties(); return; }
      _workshopGridDirty = false;
      if (SelectedWallpaper is { } selected && _updatedWorkshopMedia.Remove(selected.Item.Path))
      { Changed(nameof(SelectedWallpaper)); Changed(nameof(MediaModeHint)); }
      _updatedWorkshopMedia.Clear();
    }
    foreach (var pending in finished)
      if (_pendingGeneratedScenes.TryGetValue(pending.Key, out var current) && ReferenceEquals(current, pending.Value))
      {
        _pendingGeneratedScenes.Remove(pending.Key);
        _pendingWorkshopArtifacts.Remove(pending.Key);
      }
    if (_pendingGeneratedScenes.Count == 0) { _sceneReferenceSyncError = null; _nextSceneReferenceSyncUtc = DateTime.MinValue; }
    NotifyAutoRenderProperties();
    await TryUpgradeWorkshopAsync();
  }
  private async Task RememberAutomaticallyGeneratedSceneAsync(WallpaperEngineItem item)
  {
    if (_disposed) return;
    await WaitForCacheMaintenanceAsync(_lifetime.Token);
    // Check membership again after reading the cache below. This early
    // check also avoids reading large images for an unimported project.
    var key = Path.GetFullPath(item.MediaPath);
    var before = WorkshopReference(key);
    _pendingWorkshopArtifacts.TryGetValue(key, out var result);
    if (before is null)
    {
      if (result is not null && !_settings.ExcludedWallpaperKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
        _unmatchedWorkshopResults[key] = result;
      return;
    }
    var image = result?.Artifacts.FirstOrDefault(artifact => Path.GetExtension(artifact.Path).Equals(".png", StringComparison.OrdinalIgnoreCase));
    var movie = result?.Artifacts.FirstOrDefault(artifact => WorkshopMediaFiles.IsMovie(artifact.Path));
    var web = item.ProjectType == WorkshopProjectType.Web;
    var needsImage = (item.Kind == WallpaperKind.Scene && result is null) || ((item.Kind == WallpaperKind.Scene || web) &&
      image is not null && (before.RenderedImageSha256 != image.Sha256 || before.RenderedImagePath != image.Path));
    var scene = !needsImage ? null : web ? await _service.ReadGeneratedWebCoverAsync(image!, _lifetime.Token) :
      await _service.ReadGeneratedImageAsync(key, _lifetime.Token);
    if (_disposed) return;
    if (needsImage && scene is null) throw new IOException("暂时无法读取已生成的图片，将稍后重试。");
    if (movie is not null) WorkshopMediaFiles.CheckLocation(_service.NativeDataRoot, web ? WallpaperKind.Scene : item.Kind, movie);
    var current = WorkshopReference(key);
    if (current is null) return;
    // Update only a still-present reference. A concurrent library removal
    // or source recycle must never be undone by background completion.
    var needsMerge = false;
    if (movie is not null && HasLegacyVideoEntry(movie.Path, item.Kind))
    {
      var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { movie.Path };
      var matches = await _service.ReadPreviousMoviesAsync(key, AutoGenerateVideoSeconds, candidates, _lifetime.Token);
      current = WorkshopReference(key);
      if (current is null) return;
      needsMerge = matches.Count > 0 && HasLegacyVideoEntry(movie.Path, item.Kind);
      if (needsMerge) AdoptLegacyVideoProfile(key, movie.Path);
    }
    if ((scene is null || (current.RenderedImageSha256 == scene.Sha256 && current.RenderedImagePath == scene.Path)) &&
        (movie is null || (current.RenderedVideoSha256 == movie.Sha256 && current.RenderedVideoPath == movie.Path)) && !needsMerge) return;
    SaveSettings(settings =>
    {
      var index = settings.WallpaperEngineImports.FindIndex(reference =>
        WallpaperLibraryState.TryKeyForReference(reference, out var candidate) &&
        string.Equals(key, candidate, StringComparison.OrdinalIgnoreCase));
      if (index < 0) return;
      var reference = settings.WallpaperEngineImports[index];
      if (scene is not null) settings.WallpaperEngineImports[index] = reference = RenderedSceneFiles.Attach(reference, scene);
      if (movie is not null)
      {
        reference.RenderedVideoPath = movie.Path;
        reference.RenderedVideoSha256 = movie.Sha256;
        if (needsMerge) MergeLegacyVideoEntry(settings, key, movie.Path);
      }
    });
    _workshopGridDirty = true;
    _updatedWorkshopMedia.Add(key);
    NoteWorkshopMediaAvailable(key);
  }
  public async Task ImportGeneratedVideoAsync(WallpaperCard card)
  {
    if (_disposed || IsUpdateReserved) return;
    BeginLibraryOperation();
    try
    {
      await WaitForCacheMaintenanceAsync(_lifetime.Token);
      var path = await _service.ReadGeneratedVideoPathAsync(card.Item.Path, AutoGenerateVideoSeconds, _lifetime.Token);
      await WaitForCacheMaintenanceAsync(_lifetime.Token);
      if (path is null) { SetMessage("这个场景的视频尚未生成，请在设置中查看后台队列。"); return; }
      var movie = new WallpaperAutoRenderArtifact(path, new FileInfo(path).Length, Path.GetFileNameWithoutExtension(path));
      await QueueGeneratedSceneSyncAsync(ToEngineItem(card.Item), new WallpaperAutoRenderResult(new[] { movie }));
      if (_pendingGeneratedScenes.ContainsKey(card.Item.Path)) await RetryGeneratedSceneSyncAsync();
      if (WorkshopReference(card.Item.Path)?.RenderedVideoSha256 != movie.Sha256)
        throw new IOException("视频已保留，暂时无法关联到这张壁纸。");
      if (SameItem(SelectedWallpaper?.Item, card.Item)) MediaMode = WallpaperMediaMode.Motion;
      SetMessage("动态视频已载入这张壁纸。");
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    catch (Exception error) { ReportError(error); }
    finally { EndLibraryOperation(); }
  }

  internal string? UpgradeVideoDigest { private get; init; }

  public async Task InitializeAsync()
  {
    if (_initialized || _disposed) return;
    _initialized = true;
    try
    {
      Directory.CreateDirectory(LibraryPath);
      RecoverCompletedRecycles();
      if (_enableStartupIntegration && _preferences.RefreshStartup(AutoStartManager.IsEnabled()))
        Changed(nameof(StartWithWindows));
      RefreshStatus();
      await ReloadLibraryAsync();
      if (UpgradePlaybackToken is { } playbackToken)
        await ResumeUpdateAsync(playbackToken);
      else if (UpgradeVideoDigest is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit))
        await ResumeUpgradeVideoAsync(digest);
      await InitializeImportQueueAsync();
      StartAutoRender();
      if ((_presentationLoadError ?? _editorError) is { } error) ReportError(error);
    }
    catch (Exception error) { ReportError(error); }
  }

  // The updater supplies the digest only after observing a live wallpaper and
  // checking its source. Ordinary launches keep the user's explicit Apply workflow.
  private async Task ResumeUpgradeVideoAsync(string digest)
  {
    var references = CloneSettings().WallpaperEngineImports.Where(item =>
        Path.GetFileName(item.RenderedVideoPath)?.Equals(digest + ".mp4", StringComparison.OrdinalIgnoreCase) == true)
      .Take(2).ToList();
    if (references.Count != 1 || !_service.GetStatus().CodexRunning) return;
    var token = _lifetime.Token;
    var resolved = await Task.Run(() => WallpaperEngineReferenceCatalog.ResolveAndPrune(references, null, out _,
      _service.WorkshopContentRoots, _service.NativeDataRoot, token).SingleOrDefault(), token);
    if (resolved is null || IsApplying || _disposed || _service.GetStatus().WatcherRunning) return;
    await ApplySnapshotAsync(resolved, _service.GetPresentation(), token, ApplySource.Upgrade);
  }

  private Task<WallpaperItem[]> ReadLibraryReferencesAsync(AppSettings settings, string? search, CancellationToken token) =>
    _library.ReadReferencesAsync(settings, search, token);

  private LibraryScope CurrentScope => new(SearchText, SelectedGroup?.Id ?? WallpaperLibraryState.AllGroupId,
    KindFilter, OriginFilter, SortOrder, FavoritesOnly);

  public Task<bool> ReloadLibraryAsync(bool reportErrors = true) => LoadLibraryScopeAsync(reportErrors, null);

  private async Task<bool> LoadLibraryScopeAsync(bool reportErrors, WallpaperItem? locate, bool debounce = false,
    bool switchGroup = false)
  {
    if (_disposed) return false;
    var token = _library.BeginRead();
    try
    {
      if (debounce) await Task.Delay(250, token);
      // Let the group selector finish its change and coalesce rapid switches.
      // Old cards stay non-interactive until this request has been committed.
      if (switchGroup) await Task.Yield();
      token.ThrowIfCancellationRequested();
      var draftRevision = _draftRevision;
      var page = CurrentLibraryPage;
      var requested = CurrentScope;
      var version = _playlistSettingsVersion;
      LibraryListing listing;
      if (switchGroup && _libraryIndex is { } index && _libraryIndexVersion == version &&
          LibraryClock() - _libraryIndexCreated < LibraryIndexLifetimeMs && index.Matches(LibraryPath, requested))
        listing = index.Select(requested);
      else
      {
        // Explicit refresh, edits, location and search always observe disk.
        // A failed or superseded refresh cannot resurrect an older index.
        _libraryIndex = null;
        listing = await _library.ReadAsync(CloneSettings(), requested, locate, token, indexGroups: LibraryIndexLifetimeMs > 0);
      }
      if (_disposed || token.IsCancellationRequested) return false;
      var (scope, items) = listing;
      if (locate is not null)
      {
        if (!CanLocateCurrent || IsSettingsPage || _draftRevision != draftRevision || page != CurrentLibraryPage ||
            !SameItem(locate, _service.CurrentSelection)) return false;
        if (!items.Any(entry => SameItem(entry.Item, locate)))
        {
          SetMessage("当前壁纸已移出壁纸库或来源不可用，播放保持不变。");
          return false;
        }
        BeginLibraryScope(scope);
        Set(ref _searchText, scope.Search, nameof(SearchText));
        Set(ref _kindFilter, scope.Kind, nameof(KindFilter));
        Set(ref _originFilter, scope.Origin, nameof(OriginFilter));
        Set(ref _favoritesOnly, scope.FavoritesOnly, nameof(FavoritesOnly));
        if (SelectedGroup?.Id != scope.Group)
        {
          _selectedGroup = Groups.Single(group => group.Id == scope.Group);
          PlaylistGroupChanged();
          Changed(nameof(SelectedGroup));
        }
      }
      if (listing.Index is { } scanned && !ReferenceEquals(scanned, _libraryIndex))
      {
        _libraryIndex = scanned;
        _libraryIndexVersion = version;
        _libraryIndexCreated = LibraryClock();
      }
      var resetViewport = _libraryScopePending;
      ReconcileWallpapers(items, switchGroup);
      SyncPlaylistWithLibrary(scope.CompleteGroup);
      WarmLibraryThumbnails(token, resetViewport);
      return true;
    }
    catch (OperationCanceledException) { }
    catch (Exception error) { if (reportErrors && !token.IsCancellationRequested) ReportError(error); }
    finally { if (!token.IsCancellationRequested) FinishLibraryScope(); }
    return false;
  }

  private void ReconcileWallpapers(IReadOnlyList<LibraryEntry> items, bool switchGroup)
  {
    var previousCount = Wallpapers.Count;
    var existing = Wallpapers.ToDictionary(card => card.Key, StringComparer.OrdinalIgnoreCase);
    if (SelectedWallpaper is { } selected)
      existing.TryAdd(selected.Key, selected);
    var next = new List<WallpaperCard>(items.Count);
    var refreshPreview = false;
    foreach (var entry in items)
    {
      var source = LibraryThumbnails.Source(entry.Source, items.Count);
      if (existing.TryGetValue(entry.Key, out var card))
      {
        if (card.Refresh(entry.Item, source) && ReferenceEquals(card, SelectedWallpaper)) refreshPreview = true;
      }
      else card = new WallpaperCard(entry.Item, source, entry.Key);
      _thumbnails.Reuse(card, items.Count);
      card.IsSelected = card.Key.Equals(SelectedWallpaper?.Key, StringComparison.OrdinalIgnoreCase);
      card.IsCurrent = StringComparer.OrdinalIgnoreCase.Equals(card.Key, _currentWallpaperKey);
      next.Add(card);
    }

    SynchronizeCards(Wallpapers, next, switchGroup);
    RefreshLibraryPage(switchGroup);
    if (previousCount != Wallpapers.Count) Changed(nameof(LibraryCountText));
    ReconcileBatchSelection();
    if (refreshPreview) Changed(nameof(SelectedWallpaper));
  }

  private void SelectWallpaper(WallpaperCard card)
  {
    var changedWallpaper = !SameItem(_selectedWallpaper?.Item, card.Item);
    Exception? persistenceError = null;
    if (changedWallpaper)
    {
      // Editors commit to the previous identity before bindings see a new card.
      WallpaperSelectionChanging?.Invoke(this, EventArgs.Empty);
      FinishSettingsEdit(); persistenceError = FlushPresentationProfiles();
      var key = WallpaperLibraryState.KeyFor(card.Item);
      if (!_presentationHistories.TryGetValue(key, out var history))
      {
        var initial = InitialParametersFor(key);
        _presentationHistories[key] = history = new WallpaperEditHistory(initial, UndoHistoryLimit);
      }
      _presentationKey = key; _draft = history.Current;
    }
    if (_selectedWallpaper is { } previous)
    {
      previous.IsSelected = false;
      _thumbnails.ReleaseSelection(previous);
    }
    _selectedWallpaper = card; card.IsSelected = true;
    foreach (var candidate in LibraryPageCards) candidate.IsSelected = candidate.Key.Equals(card.Key, StringComparison.OrdinalIgnoreCase);
    Changed(nameof(SelectedWallpaper));
    if (changedWallpaper) { NotifyPresentationProperties(); DraftChanged(); NotifySettingsHistory(); }
    else ApplyAvailabilityChanged();
    if (persistenceError is not null) ReportError(persistenceError);
    _thumbnails.WarmSelection(card);
  }

  internal bool SetLibraryThumbnailVisibility(bool visible) => _thumbnails.SetVisible(visible);
  private void WarmLibraryThumbnails(CancellationToken token, bool resetViewport = false) => _thumbnails.Warm(token, resetViewport);
  internal void PrioritizeWallpaperThumbnails(IReadOnlyList<WallpaperCard> cards) => _thumbnails.Prioritize(cards);

  public async Task ApplyAsync()
  {
    if (!CanApply || _disposed) return;
    NotifyManualWallpaperAction();
    _playbackIntent++;
    DismissPlaylistChoice();
    FinishSettingsEdit();
    var previous = SuspendForManualApply();
    var result = await ApplySnapshotAsync(SelectedWallpaper!.Item, _draft with { }, _lifetime.Token, ApplySource.Manual);
    if (result == ApplyResult.Succeeded) StopPlaylist();
    else ResumeAfterManualFailure(previous);
  }

  private async Task<ApplyResult> ApplySnapshotAsync(WallpaperItem item, WallpaperPresentation presentation, CancellationToken token, ApplySource source)
  {
    if (_disposed || IsApplying || IsCacheBusy || IsUpdateReserved) return ApplyResult.Cancelled;
    var revision = _draftRevision;
    _service.AllowTemporarySceneCover = _settings.AllowTemporarySceneCover;
    presentation = ForSource(item.ProjectType, presentation);
    var remember = source == ApplySource.Manual && SaveParametersOnApply;
    var before = CurrentLook();
    IsApplying = true;
    ApplyProgress = 0;
    ApplyState = WallpaperApplyState.Applying;
    ApplyStatusText = "正在应用…";
    ClearMessage();
    try
    {
      var outcome = await _application.RunAsync(item, presentation, source, token, step =>
      {
        if (_disposed || ApplyState != WallpaperApplyState.Applying) return;
        ApplyProgress = step.Value;
        ApplyStatusText = step.Message;
      });
      if (_disposed) return ApplyResult.Cancelled;
      if (outcome.Result == ApplyResult.Succeeded)
      {
        if (remember) SaveAppliedPresentation(item, presentation);
        RememberLook(before, item, presentation);
        ApplyProgress = 100;
      }
      else if (outcome.Result == ApplyResult.WindowPending) ApplyProgress = 0;

      ApplyState = outcome.State;
      ApplyStatusText = outcome.Result == ApplyResult.Succeeded && _service.UsesTemporaryCover
        ? "已应用 · 临时封面" : outcome.Message;
      if (outcome.Error is { } failure)
        SetMessage(_draftRevision == revision
          ? $"应用失败：{failure.Message}" : $"上次应用失败：{failure.Message} 当前设置已保留。", true);
      if (outcome.Result != ApplyResult.Succeeded) return outcome.Result;
      // A download can finish while the first frame is being committed.
      if (source != ApplySource.PlaybackCover && _service.ShowingWorkshopStill &&
          (_service.UsesTemporaryCover || (item.Kind == WallpaperKind.Scene && presentation.MediaMode == WallpaperMediaMode.Auto)))
        NoteWorkshopMediaAvailable(item.Path);
      if (!_service.UsesTemporaryCover && item.Kind == WallpaperKind.Scene && item.WallpaperEngineReference is { RenderedImagePath: null or "" })
      {
        try { await RememberRenderedSceneAsync(item); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_disposed) SetMessage("壁纸已应用，本地图片记录未保存：" + error.Message, true); }
      }
      return ApplyResult.Succeeded;
    }
    finally
    {
      IsApplying = false;
      if (!_disposed) RefreshStatus();
    }
  }

  public Task TogglePauseAsync()
  {
    NotifyManualWallpaperAction();
    var resume = IsPaused;
    return RunOperationAsync(() => _service.SetPausedAsync(!resume, _lifetime.Token), resume ? "壁纸已恢复。" : "壁纸已暂停。",
      clearApplyFailure: resume && _failedAfterApply);
  }
  public Task RemoveAsync()
  {
    NotifyManualWallpaperAction();
    _playbackIntent++;
    StopPlaylist();
    return RunOperationAsync(() => _service.RemoveWallpaperAsync(_lifetime.Token), "已移除壁纸。", clearApplyFailure: true, restoreColors: true);
  }
  public Task RestoreAsync()
  {
    NotifyManualWallpaperAction();
    _playbackIntent++;
    StopPlaylist();
    var profileFailure = ClearDraft(resetPresentation: true);
    return RunOperationAsync(() => _service.RestoreOriginalAsync(_lifetime.Token), "已恢复原样。", clearApplyFailure: true,
      profileFailure: profileFailure, restoreColors: true);
  }
  private async Task RunOperationAsync(Func<Task> operation, string success, bool clearApplyFailure = false,
    PresentationSaveFailure? profileFailure = null, bool restoreColors = false)
  {
    try
    {
      await operation();
      if (!_disposed)
      {
        // A completed removal/reset resolves a previous failed apply. Leave a
        // still-cancelling request alone; its own continuation owns its state.
        if (clearApplyFailure && !IsApplying && ApplyState == WallpaperApplyState.Failed)
        { ApplyState = WallpaperApplyState.Idle; ApplyProgress = 0; ApplyStatusText = ""; }
        SetOperationMessage(success, profileFailure);
        if (restoreColors && MatchDesktopColors) SyncDesktopColors(restore: true);
      }
    }
    catch (OperationCanceledException) { }
    catch (Exception error) { ReportError(error); }
    finally
    {
      if (!_disposed)
      {
        RefreshStatus();
        ObserveManualPlaylistPause();
      }
    }
  }

  private void SetOperationMessage(string success, PresentationSaveFailure? profileFailure)
  {
    // A successful restore/removal must not imply that its outgoing draft was
    // saved. A later successful flush can make an earlier warning obsolete.
    var unsaved = false;
    if (profileFailure is { } failure)
      lock (_presentationGate) unsaved = _savedPresentationRevision < failure.Revision;
    if (unsaved)
      SetMessage(success.TrimEnd('。') + "，但壁纸参数未保存。当前会话仍保留这些设置。\n" + profileFailure!.Value.Error.Message, true);
    else SetMessage(success);
  }

  public void RefreshStatus()
  {
    if (_disposed) return;
    NotifyMaintenanceAvailability();
    if (DateTime.UtcNow >= _retryPreviousMoviesUtc) _ = RestorePreviousMoviesAsync();
    if ((_workshopGridDirty || _pendingGeneratedScenes.Count > 0) && _sceneReferenceSync.IsCompleted && DateTime.UtcNow >= _nextSceneReferenceSyncUtc)
      _ = RetryGeneratedSceneSyncAsync();
    RefreshPlaybackDecision();
    if (MatchDesktopColors) SyncDesktopColors();
    var status = _service.GetStatus();
    var previousError = WallpaperHasError;
    var previousKey = _currentWallpaperKey;
    var couldPause = CanPause;
    ClientRunning = status.CodexRunning;
    _runtimeStatusError = !string.IsNullOrWhiteSpace(status.RuntimeError);
    ReconcileFailedLook();
    IsPaused = status.Paused;
    Set(ref _hasWallpaper, status.WatcherRunning, nameof(WallpaperRunning));
    SyncPlayingWallpaper(status.RuntimeError);
    // The decoder keeps its warning until a new commit. Only acknowledge the
    // exact event for which this queue is now presenting a healthy fallback.
    if (_runtimeStatusError && _playback is { HandledRollbackError: { } handled, RecoveryGeneration: { } generation } &&
        handled == status.RuntimeError && _service.CurrentVideoFailure?.Generation == generation)
      _runtimeStatusError = false;
    WallpaperAutomaticallyPaused = !string.IsNullOrWhiteSpace(status.AutomaticPauseReason);
    if (previousError != WallpaperHasError) Changed(nameof(WallpaperHasError));
    ClientStatus = ClientHasError ? "Codex 连接异常" : status.CodexRunning ? "Codex 已打开" : "Codex 未打开";
    WallpaperStatus = WallpaperHasError ? "壁纸异常" : status.Paused ? "壁纸已暂停" :
      WallpaperAutomaticallyPaused ? "自动暂停 · " + status.AutomaticPauseReason :
      status.WatcherRunning && _service.UsesTemporaryCover ? "运行中 · 临时封面" :
      status.WatcherRunning ? "壁纸运行中" : "壁纸未应用";
    var hasName = !string.IsNullOrWhiteSpace(status.ActiveTheme) || !string.IsNullOrWhiteSpace(status.MediaPath);
    if (Set(ref _activeWallpaperName, hasName ? status.CurrentWallpaperLabel : null, nameof(ActiveWallpaperName)))
      Changed(nameof(CanCopyActiveWallpaperName));
    RefreshParameterMatch();
    if (couldPause != CanPause) Changed(nameof(CanPause));
    // Stable four-second polls should not force the playlist bindings to scan
    // every row for membership counts, order labels and the next start card.
    if (previousKey != _currentWallpaperKey) NotifyPlaylistAvailability();
    else NotifyLookActions();
    if (!IsApplying && _runtimeStatusError && !string.IsNullOrWhiteSpace(status.RuntimeError) && _shownHostError != status.RuntimeError)
    {
      _shownHostError = status.RuntimeError; SetMessage(status.RuntimeError, true);
      if (ApplyState == WallpaperApplyState.Succeeded)
      { _failedAfterApply = true; ApplyState = WallpaperApplyState.Failed; ApplyStatusText = "应用后出现问题"; }
    }
    if (status.RuntimeError is null) _shownHostError = null;
    _ = TryUpgradeWorkshopAsync();
  }

  public Task<IReadOnlyList<WallpaperEngineItem>> GetWallpaperEngineAsync() => GetWallpaperEngineAsync(CancellationToken.None);
  public async Task<IReadOnlyList<WallpaperEngineItem>> GetWallpaperEngineAsync(CancellationToken cancellationToken)
  {
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
    return await _service.ListWallpaperEngineAsync(linked.Token);
  }
  internal async Task<WallpaperImportPreviewResult?> GetWallpaperImportPreviewAsync(WallpaperEngineItem item, CancellationToken cancellationToken)
  {
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
    return await _service.ReadImportPreviewAsync(item, AutoGenerateVideoSeconds, linked.Token);
  }
  public async Task<WallpaperItem> ResolvePreviewSourceAsync(WallpaperItem item, CancellationToken cancellationToken)
  {
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
    BeginLibraryOperation();
    try { await WaitForCacheMaintenanceAsync(linked.Token); return await _service.GetPreviewWallpaperAsync(item, linked.Token, _draft.MediaMode); }
    finally { EndLibraryOperation(); }
  }
  private async Task RememberRenderedSceneAsync(WallpaperItem item)
  {
    var preview = await _service.GetPreviewWallpaperAsync(item, _lifetime.Token);
    if (_disposed || preview.WallpaperEngineReference is not { } reference || !RenderedSceneFiles.HasReference(reference)) return;
    var key = WallpaperLibraryState.KeyFor(item);
    var current = _settings.WallpaperEngineImports.FirstOrDefault(candidate =>
      WallpaperLibraryState.TryKeyForReference(candidate, out var candidateKey) &&
      string.Equals(candidateKey, key, StringComparison.OrdinalIgnoreCase));
    // A concurrent reimport may already have produced a newer finished frame.
    // This lazy upgrade only fills old A8 references, never overwrites one.
    if (current is null || !string.IsNullOrEmpty(current.RenderedImagePath)) return;
    SaveSettings(settings => WallpaperLibraryState.RestoreToLibrary(settings, item with { WallpaperEngineReference = reference }));
    // Reconciliation refreshes only the newly generated thumbnail; all other
    // card objects, decoded images and scroll containers stay in place.
    await ReloadLibraryAsync();
    if (SelectedWallpaper is { } selected && string.Equals(selected.Item.Path, item.Path, StringComparison.OrdinalIgnoreCase))
      Changed(nameof(SelectedWallpaper));
  }
  public Task<IReadOnlyCollection<string>> GetOfficialPreviewExecutablesAsync() =>
    _service.GetOfficialPreviewExecutablesAsync(_lifetime.Token);
  public Task<IReadOnlyList<SavedTheme>> GetSavedThemesAsync() => _service.ListSavedThemesAsync(_lifetime.Token);
  public Task<SavedTheme> SaveCurrentThemeAsync(string name) => _service.SaveCurrentThemeAsync(name, _lifetime.Token);
  public async Task SelectSavedThemeAsync(SavedTheme theme)
  {
    if (_disposed || IsUpdateReserved) return;
    BeginLibraryOperation();
    var request = ++_savedSelectionRevision;
    var revision = _draftRevision;
    IsSettingsPage = false;
    try
    {
      var item = await _service.GetSavedThemeWallpaperAsync(theme, _lifetime.Token);
      if (_disposed || request != _savedSelectionRevision || revision != _draftRevision) return;
      SelectWallpaper(new WallpaperCard(item));
    }
    catch (OperationCanceledException) { }
    catch (Exception error)
    { if (request == _savedSelectionRevision && revision == _draftRevision) ReportError(error); }
    finally { EndLibraryOperation(); }
  }

  public async Task CreateGroupAsync(string name, WallpaperCard? item = null)
  {
    try
    {
      await WaitForCacheMaintenanceAsync(_lifetime.Token);
      string? id = null;
      SaveSettings(settings =>
      {
        var group = WallpaperLibraryState.CreateGroup(settings, name);
        if (item is not null) WallpaperLibraryState.AddToGroup(settings, group.Id, item.Item);
        id = group.Id;
      });
      RefreshGroups(id); IsSettingsPage = false;
      await ReloadAfterEditAsync("已新建分组。");
    }
    catch (Exception error) { ReportError(error); }
  }
  public Task RenameGroupAsync(LibraryGroup group, string name) =>
    EditLibraryAsync(settings => WallpaperLibraryState.RenameGroup(settings, group.Id, name), "已重命名分组。");
  public Task ReorderGroupAsync(LibraryGroup source, LibraryGroup target, bool after)
  {
    try
    {
      SaveSettings(settings => WallpaperLibraryState.ReorderGroup(settings, source.Id, target.Id, after));
      RefreshGroups();
    }
    catch (Exception error) { ReportError(error); }
    return Task.CompletedTask;
  }
  public Task DeleteGroupAsync(LibraryGroup group) =>
    EditLibraryAsync(settings => WallpaperLibraryState.DeleteGroup(settings, group.Id), "已删除分组。");
  public Task AddToGroupAsync(WallpaperCard item, LibraryGroup group) =>
    EditLibraryAsync(settings => WallpaperLibraryState.AddToGroup(settings, group.Id, item.Item), "已加入分组。");
  public Task RemoveFromGroupAsync(WallpaperCard item, LibraryGroup group) =>
    EditLibraryAsync(settings => WallpaperLibraryState.RemoveFromGroup(settings, group.Id, item.Item), "已移出分组。");
  public async Task RemoveLibraryItemAsync(WallpaperCard item)
  {
    try
    {
      await WaitForCacheMaintenanceAsync(_lifetime.Token);
      await CancelQueuedImportAsync(item.Item);
      SaveSettings(settings => WallpaperLibraryState.RemoveFromLibrary(settings, item.Item));
      var profileFailure = SameItem(item.Item, SelectedWallpaper?.Item) ? ClearDraft(false) : null;
      await ReloadAfterEditAsync("已从壁纸库移除，原文件保留。", profileFailure);
    }
    catch (Exception error) { ReportError(error); }
  }
  public WallpaperDeletionPlan GetWallpaperDeletionInfo(WallpaperCard card) =>
    WallpaperFileRemoval.GetDeletionInfo(CloneSettings(), card.Item, _lifetime.Token);

  public async Task DeleteWallpaperFilesAsync(WallpaperDeletionPlan plan)
  {
    if (_disposed) return;
    if (!_recyclingProjects.Add(plan.ProjectDirectory))
    { ReportError(new InvalidOperationException("这个壁纸正在移入回收站。")); return; }
    WallpaperRecycleReceipt? receipt = null;
    try
    {
      await CancelQueuedImportProjectAsync(plan.ProjectDirectory);
      // Check metadata changes before touching disk, then commit against the
      // latest settings after the OS operation so concurrent edits survive.
      var candidate = CloneSettings();
      WallpaperFileRemoval.RemoveReferences(candidate, plan);
      WallpaperLibraryState.Normalize(candidate);
      receipt = await _fileRemoval.RecycleAsync(plan, CloneSettings(), _lifetime.Token);
      var profileFailure = IsInsideProject(SelectedWallpaper?.Item.Path, plan.ProjectDirectory) ? ClearDraft(false) : null;
      SaveSettings(settings => WallpaperFileRemoval.RemoveReferences(settings, plan));
      _fileRemoval.Complete(receipt);
      await ReloadAfterEditAsync("已移入回收站。", profileFailure);
    }
    catch (OperationCanceledException) { }
    catch (Exception error)
    {
      ReportError(receipt is null ? error : new IOException(
        "文件已移入回收站，但壁纸库信息未能完整保存。" + error.Message, error));
    }
    finally { _recyclingProjects.Remove(plan.ProjectDirectory); }
  }

  private void RecoverCompletedRecycles()
  {
    try
    {
      foreach (var receipt in _fileRemoval.ReadPendingCompletions())
      {
        SaveSettings(settings => WallpaperFileRemoval.RemoveReferences(settings, receipt.Plan));
        _fileRemoval.Complete(receipt);
      }
      RefreshGroups();
    }
    catch (Exception error) { ReportError(error); }
  }

  private static bool IsInsideProject(string? media, string project) => media is not null &&
    Path.GetFullPath(media).StartsWith(Path.GetFullPath(project).TrimEnd(Path.DirectorySeparatorChar) +
      Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
  private async Task EditLibraryAsync(Action<AppSettings> action, string message)
  {
    try { await WaitForCacheMaintenanceAsync(_lifetime.Token); SaveSettings(action); RefreshGroups(); await ReloadAfterEditAsync(message); }
    catch (Exception error) { ReportError(error); }
  }
  public async Task AddLocalFilesAsync(IEnumerable<string> paths)
  {
    try
    {
      await WaitForCacheMaintenanceAsync(_lifetime.Token);
      var items = paths.Take(WallpaperLibraryState.MaximumItems + 1).Select(path =>
      {
        var full = Path.GetFullPath(path);
        if (!WallpaperCatalog.IsSupported(full)) throw new InvalidOperationException("不支持的壁纸格式。");
        SettingsStore.EnsureNoReparsePoints(full);
        var file = new FileInfo(full);
        return new WallpaperItem(file.FullName, Path.GetFileNameWithoutExtension(file.Name), file.Extension.ToUpperInvariant(),
          WallpaperCatalog.GetKind(full), file.Length, file.LastWriteTime);
      }).ToArray();
      var group = SelectedGroup;
      SaveSettings(settings =>
      {
        WallpaperLibraryState.RestoreToLibrary(settings, items);
        if (group?.CanEditMembers == true) WallpaperLibraryState.AddToGroup(settings, group.Id, items);
      });
      ClearSearch(); RefreshGroups(); await ReloadAfterEditAsync($"已添加 {items.Length} 个壁纸。");
    }
    catch (Exception error) { ReportError(error); }
  }
  public async Task SetLibraryPathAsync(string path)
  {
    try
    {
      await WaitForCacheMaintenanceAsync(_lifetime.Token);
      var full = Path.GetFullPath(path);
      if (!Directory.Exists(full)) throw new DirectoryNotFoundException("壁纸库目录不存在。");
      SaveSettings(settings => settings.LibraryPath = full);
      BeginLibraryScope();
      Changed(nameof(LibraryPath)); await ReloadAfterEditAsync("已更换壁纸库目录。");
    }
    catch (Exception error) { ReportError(error); }
  }

  private async Task ReloadAfterEditAsync(string success, PresentationSaveFailure? profileFailure = null)
  {
    if (profileFailure is null) ClearMessage(); else SetOperationMessage(success, profileFailure);
    var revision = _messageRevision;
    if (await ReloadLibraryAsync() && revision == _messageRevision) SetOperationMessage(success, profileFailure);
  }

  public void SaveLayout(double sidebar, double library)
  {
    if (!double.IsFinite(sidebar) || !double.IsFinite(library) || sidebar is <= 0 or >= 1 || library is <= 0 or >= 1) return;
    if (_disposed || (sidebar == SidebarFraction && library == LibraryFraction)) return;
    try
    {
      SaveSettings(settings => { settings.SidebarFraction = sidebar; settings.LibraryFraction = library; }, invalidatePlaylist: false);
      Changed(nameof(SidebarFraction)); Changed(nameof(LibraryFraction));
    }
    catch (Exception error) { ReportError(error); }
  }
  public void ResetLayout() => SaveLayout(0.18, 54d / 82d);
  public bool ShowManagerResourceUsage
  {
    get => _settings.ShowManagerResourceUsage;
    set
    {
      if (!_disposed && value != ShowManagerResourceUsage)
        ChangeSettings(settings => settings.ShowManagerResourceUsage = value, nameof(ShowManagerResourceUsage));
    }
  }
  // A preference change must not invalidate a checked playlist or trigger a
  // catalog rescan. Library edits use SaveSettings to advance the version.
  private void ChangeSettings(Action<AppSettings> action, string property)
  {
    if (_disposed) return;
    try { _preferences.Save(action); Changed(property); }
    catch (Exception error) { Changed(property); ReportError(error); }
  }
  private AppSettings CloneSettings() => _preferences.Snapshot();
  private void SaveSettings(Action<AppSettings> action, bool invalidatePlaylist = true)
  {
    var excluded = _settings.ExcludedWallpaperKeys;
    _preferences.Save(action);
    if (!excluded.SequenceEqual(_settings.ExcludedWallpaperKeys, StringComparer.OrdinalIgnoreCase))
      _autoRenderMonitor?.UpdateExcludedSources(_settings.ExcludedWallpaperKeys);
    if (invalidatePlaylist) _playlistSettingsVersion++;
  }
  private void RefreshGroups(string? selectedId = null)
  {
    selectedId ??= _selectedGroup?.Id ?? WallpaperLibraryState.AllGroupId;
    Groups.Clear();
    foreach (var group in WallpaperLibraryState.GetOrderedGroups(_settings))
      Groups.Add(new LibraryGroup(group.Id, group.Name));
    ForgetDeletedPlaylistGroups();
    var previousGroup = _selectedGroup?.Id;
    _selectedGroup = Groups.FirstOrDefault(group => group.Id == selectedId) ?? Groups[0];
    if (previousGroup != _selectedGroup.Id) { BeginLibraryScope(); PlaylistGroupChanged(); }
    RefreshPreviewGroups();
    Changed(nameof(HasBatchMoveTargets));
    Changed(nameof(SelectedGroup));
    Changed(nameof(ScheduleRows));
  }
  private void ClearSearch()
  {
    if (_searchText.Length == 0) return;
    _library.Cancel(); _searchText = ""; BeginLibraryScope(); Changed(nameof(SearchText));
  }
  private void DraftChanged()
  {
    DismissPlaylistChoice();
    _draftRevision++; Changed(nameof(DraftPresentation)); ClearMessage(); ApplyAvailabilityChanged(); NotifyParameterState();
  }
  private readonly record struct PresentationSaveFailure(Exception Error, long Revision);
  private PresentationSaveFailure? ClearDraft(bool resetPresentation)
  {
    if (_selectedWallpaper is not null) WallpaperSelectionChanging?.Invoke(this, EventArgs.Empty);
    FinishSettingsEdit(); var persistenceError = FlushPresentationProfiles();
    if (_selectedWallpaper is not null) _selectedWallpaper.IsSelected = false;
    _selectedWallpaper = null;
    _presentationKey = null;
    foreach (var card in Wallpapers) card.IsSelected = false;
    if (resetPresentation)
    { _draft = WallpaperPresentation.Default; NotifyPresentationProperties(); }
    Changed(nameof(SelectedWallpaper)); DraftChanged(); NotifySettingsHistory();
    if (persistenceError is not null)
    {
      ReportError(persistenceError);
      lock (_presentationGate) return new PresentationSaveFailure(persistenceError, _presentationRevision);
    }
    return null;
  }
  private void ApplyAvailabilityChanged() { NotifyPlaylistAvailability(); Changed(nameof(CanPause)); }
  private static bool SameItem(WallpaperItem? first, WallpaperItem? second) => first is not null && second is not null &&
    string.Equals(WallpaperLibraryState.KeyFor(first), WallpaperLibraryState.KeyFor(second), StringComparison.OrdinalIgnoreCase);
  public void ReportError(Exception error) { if (!_disposed) SetMessage(error.Message, true); }
  public void ClearMessage() { _messageRevision++; Message = ""; IsErrorMessage = false; }
  private void SetMessage(string message, bool error = false)
  {
    if (_disposed) return;
    Message = message; IsErrorMessage = error;
    var revision = ++_messageRevision;
    if (!error) _ = ClearMessageLaterAsync(revision);
  }
  private async Task ClearMessageLaterAsync(long revision)
  {
    try
    {
      await Task.Delay(6000, _lifetime.Token);
      if (!_disposed && revision == _messageRevision) ClearMessage();
    }
    catch (OperationCanceledException) { }
  }
  public void Dispose()
  {
    if (_disposed) return;
    try { WallpaperSelectionChanging?.Invoke(this, EventArgs.Empty); } catch (Exception error) { Program.AppendErrorLog(error); }
    FinishSettingsEdit();
    if (FlushPresentationProfiles() is { } persistenceError) Program.AppendErrorLog(persistenceError);
    if (FlushEditorMemory() is { } editorFailure) Program.AppendErrorLog(editorFailure);
    _disposed = true; StopPlaylist(); _playlistScan?.Cancel(); _lifetime.Cancel(); _library.Dispose(); FinishLibraryScope();
    _service.SceneStillReady -= OnSceneStillReady;
    DisposeCodexStatusbar();
    _thumbnails.Dispose();
    _thumbnailCache.Dispose();
    DisposeImportQueue();
    DisposeUpdates();
    // Normal UI exit awaited cleanup before closing. This also covers an
    // exceptional application teardown without leaving a temporary scene.
    if (_autoRenderMonitor is not null)
      try { _autoRenderMonitor.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception error) { Program.AppendErrorLog(error); }
    _service.Dispose(); _lifetime.Dispose();
  }
}
