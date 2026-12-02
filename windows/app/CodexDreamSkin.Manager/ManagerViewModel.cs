using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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

internal sealed class WallpaperCard(WallpaperItem item) : ObservableState
{
  private ImageSource? _thumbnail;
  private bool _isSelected;
  public WallpaperItem Item { get; } = item;
  public string Name => Item.Name;
  public string Detail => $"{Item.SourceLabel} · {Item.SizeLabel}";
  public ImageSource? Thumbnail { get => _thumbnail; internal set => Set(ref _thumbnail, value); }
  public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

internal sealed record LibraryGroup(string Id, string Name)
{
  public bool IsCustom => Id is not (WallpaperLibraryState.AllGroupId or WallpaperLibraryState.UngroupedGroupId);
}

internal sealed record FitChoice(WallpaperFitMode Value, string Label);

internal sealed class ManagerViewModel : ObservableState, IDisposable
{
  private readonly DreamSkinService _service;
  private readonly SettingsStore _store;
  private readonly WallpaperCatalog _catalog = new();
  private readonly bool _enableStartupIntegration;
  private readonly WallpaperFileRemoval _fileRemoval;
  private readonly HashSet<string> _recyclingProjects = new(StringComparer.OrdinalIgnoreCase);
  private readonly CancellationTokenSource _lifetime = new();
  private CancellationTokenSource? _libraryLoad;
  private CancellationTokenSource? _searchDelay;
  private AppSettings _settings;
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
  private string _clientStatus = "";
  private string _wallpaperStatus = "";
  private string _activeWallpaperName = "";

  public ManagerViewModel(DreamSkinService service, SettingsStore store, bool enableStartupIntegration = true,
    WallpaperFileRemoval? fileRemoval = null)
  {
    _service = service; _store = store; _enableStartupIntegration = enableStartupIntegration;
    _fileRemoval = fileRemoval ?? new WallpaperFileRemoval(Path.Combine(service.NativeDataRoot, "file-removal-journal"));
    _settings = store.Load();
    _draft = service.GetPresentation();
    RefreshGroups();
  }

  public static IReadOnlyList<FitChoice> FitChoices { get; } = new[]
  {
    new FitChoice(WallpaperFitMode.Fill, "填充"), new FitChoice(WallpaperFitMode.Fit, "适应"),
    new FitChoice(WallpaperFitMode.Stretch, "拉伸"), new FitChoice(WallpaperFitMode.Center, "居中"),
    new FitChoice(WallpaperFitMode.Tile, "平铺"),
  };
  public ObservableCollection<WallpaperCard> Wallpapers { get; } = new();
  public ObservableCollection<LibraryGroup> Groups { get; } = new();
  public Task ThumbnailsReady { get; private set; } = Task.CompletedTask;
  public WallpaperCard? SelectedWallpaper
  {
    get => _selectedWallpaper;
    set
    {
      // A list clearing its selection during filtering must not clear a draft.
      if (value is null || ReferenceEquals(value, _selectedWallpaper)) return;
      SelectWallpaper(value);
    }
  }
  public LibraryGroup? SelectedGroup
  {
    get => _selectedGroup;
    set
    {
      if (value is null || _selectedGroup?.Id == value.Id) return;
      _selectedGroup = value; Changed(); IsSettingsPage = false;
      _ = ReloadLibraryAsync();
    }
  }
  public string SearchText
  {
    get => _searchText;
    set { if (Set(ref _searchText, value ?? "")) _ = SearchAfterDelayAsync(); }
  }
  public int RevealPercent
  {
    get => _draft.RevealPercent;
    set
    {
      value = Math.Clamp(value, 0, 60);
      if (value == _draft.RevealPercent) return;
      _draft = _draft with { RevealPercent = value }; Changed(); DraftChanged();
    }
  }
  public WallpaperFitMode FitMode
  {
    get => _draft.Fit;
    set
    {
      if (!Enum.IsDefined(value) || value == _draft.Fit) return;
      _draft = _draft with { Fit = value }; Changed(); DraftChanged();
    }
  }
  public bool IsApplying { get => _isApplying; private set { if (Set(ref _isApplying, value)) ApplyAvailabilityChanged(); } }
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
  public int Brightness
  {
    get => _draft.Brightness;
    set => SetDraft(_draft with { Brightness = value });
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
  private void SetDraft(WallpaperPresentation next, [CallerMemberName] string? property = null)
  {
    if (next == _draft) return;
    try { next.Validate(); }
    catch (ArgumentException error) { Changed(property); ReportError(error); return; }
    _draft = next; Changed(property); DraftChanged();
  }
  public void ResetAdvancedSettings()
  {
    var next = WallpaperPresentation.Default with { RevealPercent = _draft.RevealPercent, Fit = _draft.Fit };
    if (next == _draft) return;
    _draft = next; NotifyPresentationProperties(); DraftChanged();
  }
  private void NotifyPresentationProperties()
  {
    foreach (var name in new[] { nameof(RevealPercent), nameof(FitMode), nameof(ZoomPercent),
      nameof(OffsetXPercent), nameof(OffsetYPercent), nameof(Brightness), nameof(Contrast),
      nameof(Saturation), nameof(Hue), nameof(Gamma), nameof(PlaybackSpeed), nameof(IsMuted),
      nameof(PauseWhenFullscreen), nameof(PauseOnBattery) }) Changed(name);
  }
  public bool IsPaused { get => _isPaused; private set => Set(ref _isPaused, value); }
  public bool ClientRunning { get => _clientRunning; private set { if (Set(ref _clientRunning, value)) Changed(nameof(ClientHasError)); } }
  public bool ClientHasError => !ClientRunning && ApplyState == WallpaperApplyState.Failed;
  public bool WallpaperHasError => _runtimeStatusError || ApplyState == WallpaperApplyState.Failed;
  public bool WallpaperAutomaticallyPaused { get => _wallpaperAutomaticallyPaused; private set => Set(ref _wallpaperAutomaticallyPaused, value); }
  public bool WallpaperRunning => _hasWallpaper;
  public WallpaperApplyState ApplyState
  {
    get => _applyState;
    private set
    {
      if (!Set(ref _applyState, value)) return;
      Changed(nameof(ClientHasError)); Changed(nameof(WallpaperHasError));
    }
  }
  public double ApplyProgress { get => _applyProgress; private set => Set(ref _applyProgress, value); }
  public string ApplyStatusText { get => _applyStatusText; private set => Set(ref _applyStatusText, value); }
  public bool CanApply => !IsApplying && SelectedWallpaper is not null;
  public bool CanPause => IsApplying || _hasWallpaper || IsPaused;
  public string ClientStatus { get => _clientStatus; private set => Set(ref _clientStatus, value); }
  public string WallpaperStatus { get => _wallpaperStatus; private set => Set(ref _wallpaperStatus, value); }
  public string ActiveWallpaperName { get => _activeWallpaperName; private set => Set(ref _activeWallpaperName, value); }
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
      if (value == StartWithWindows) return;
      var previous = StartWithWindows;
      try
      {
        if (_enableStartupIntegration) AutoStartManager.SetEnabled(value);
        SaveSettings(settings => settings.StartWithWindows = value);
        Changed();
      }
      catch (Exception error)
      {
        try { if (_enableStartupIntegration) AutoStartManager.SetEnabled(previous); } catch { }
        Changed(); ReportError(error);
      }
    }
  }

  public async Task InitializeAsync()
  {
    if (_initialized || _disposed) return;
    _initialized = true;
    try
    {
      Directory.CreateDirectory(LibraryPath);
      RecoverCompletedRecycles();
      if (_enableStartupIntegration)
      {
        _settings.StartWithWindows = AutoStartManager.IsEnabled();
        Changed(nameof(StartWithWindows));
      }
      RefreshStatus();
      await ReloadLibraryAsync();
    }
    catch (Exception error) { ReportError(error); }
  }

  public async Task<bool> ReloadLibraryAsync()
  {
    if (_disposed) return false;
    _libraryLoad?.Cancel(); _libraryLoad?.Dispose();
    _libraryLoad = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    var token = _libraryLoad.Token;
    var settings = CloneSettings();
    var query = SearchText;
    var groupId = SelectedGroup?.Id ?? WallpaperLibraryState.AllGroupId;
    try
    {
      var scanned = _catalog.LoadAsync(settings.LibraryPath, query, token);
      var references = Task.Run(() => WallpaperEngineReferenceCatalog
        .ResolveAndPrune(settings.WallpaperEngineImports, query, out _)
        .Concat(WallpaperLibraryState.ResolveLocalReferences(settings, query)).ToArray(), token);
      await Task.WhenAll(scanned, references);
      token.ThrowIfCancellationRequested();
      var items = WallpaperLibraryState.Filter(settings, scanned.Result.Concat(references.Result), groupId)
        .OrderByDescending(item => item.LastWriteTime).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        .Take(500).ToArray();
      Wallpapers.Clear();
      foreach (var item in items)
        Wallpapers.Add(new WallpaperCard(item) { IsSelected = SameItem(item, SelectedWallpaper?.Item) });
      Changed(nameof(LibraryCountText));
      ThumbnailsReady = LoadThumbnailsAsync(Wallpapers.ToArray(), token);
      return true;
    }
    catch (OperationCanceledException) { }
    catch (Exception error) { if (!token.IsCancellationRequested) ReportError(error); }
    return false;
  }

  private async Task SearchAfterDelayAsync()
  {
    _searchDelay?.Cancel(); _searchDelay?.Dispose();
    _searchDelay = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    var token = _searchDelay.Token;
    try { await Task.Delay(250, token); await ReloadLibraryAsync(); }
    catch (OperationCanceledException) { }
  }

  private void SelectWallpaper(WallpaperCard card)
  {
    var changedWallpaper = !SameItem(_selectedWallpaper?.Item, card.Item);
    if (_selectedWallpaper is not null) _selectedWallpaper.IsSelected = false;
    _selectedWallpaper = card; card.IsSelected = true;
    foreach (var candidate in Wallpapers) candidate.IsSelected = SameItem(candidate.Item, card.Item);
    Changed(nameof(SelectedWallpaper));
    if (changedWallpaper) DraftChanged();
    else ApplyAvailabilityChanged();
    if (card.Thumbnail is null) _ = LoadThumbnailsAsync(new[] { card }, _lifetime.Token);
  }

  private async Task LoadThumbnailsAsync(IReadOnlyList<WallpaperCard> cards, CancellationToken token)
  {
    try
    {
      foreach (var card in cards)
      {
        token.ThrowIfCancellationRequested();
        if (card.Thumbnail is not null) continue;
        var thumbnail = await Task.Run(() => LoadThumbnail(card.Item), token);
        token.ThrowIfCancellationRequested();
        card.Thumbnail = thumbnail;
        if (SelectedWallpaper is { Thumbnail: null } selected && SameItem(selected.Item, card.Item))
          selected.Thumbnail = thumbnail;
      }
    }
    catch (OperationCanceledException) { }
    catch (Exception error) when (error is IOException or ArgumentException or System.Runtime.InteropServices.ExternalException)
    { if (!token.IsCancellationRequested) SetMessage("部分缩略图暂时无法读取。", true); }
  }

  private static ImageSource? LoadThumbnail(WallpaperItem item)
  {
    using var image = ShellThumbnail.Get(WallpaperEngineReferenceCatalog.GetPreviewPath(item), 720, 720);
    if (image is null) return null;
    using var stream = new MemoryStream();
    image.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
    stream.Position = 0;
    var bitmap = new BitmapImage();
    bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream;
    bitmap.EndInit(); bitmap.Freeze();
    return bitmap;
  }

  public async Task ApplyAsync()
  {
    if (!CanApply || _disposed) return;
    var item = SelectedWallpaper!.Item;
    var presentation = _draft with { };
    var revision = _draftRevision;
    IsApplying = true;
    ApplyProgress = 0;
    ApplyState = WallpaperApplyState.Applying;
    ApplyStatusText = "正在应用…";
    ClearMessage();
    try
    {
      await _service.ApplySelectionAsync(item, presentation, _lifetime.Token,
        new InlineProgress<WallpaperApplyProgress>(progress =>
        {
          if (_disposed || ApplyState != WallpaperApplyState.Applying) return;
          ApplyProgress = Math.Max(ApplyProgress, Math.Clamp(progress.Value, 0, 99));
          ApplyStatusText = progress.Message;
        }));
      ApplyProgress = 100;
      ApplyState = WallpaperApplyState.Succeeded;
      ApplyStatusText = "应用成功";
    }
    catch (OperationCanceledException)
    {
      ApplyState = WallpaperApplyState.Cancelled;
      ApplyStatusText = "已取消应用";
    }
    catch (Exception error)
    {
      ApplyState = WallpaperApplyState.Failed;
      ApplyStatusText = "应用失败";
      if (!_disposed) SetMessage(_draftRevision == revision
        ? $"应用失败：{error.Message}" : $"上次应用失败：{error.Message} 当前设置已保留。", true);
    }
    finally
    {
      IsApplying = false;
      if (!_disposed) RefreshStatus();
    }
  }

  public Task TogglePauseAsync() => RunOperationAsync(
    () => _service.SetPausedAsync(!IsPaused, _lifetime.Token), IsPaused ? "壁纸已恢复。" : "壁纸已暂停。");
  public Task RemoveAsync() => RunOperationAsync(() => _service.RemoveWallpaperAsync(_lifetime.Token), "已移除壁纸。", clearApplyFailure: true);
  public Task RestoreAsync()
  {
    ClearDraft(resetPresentation: true);
    return RunOperationAsync(() => _service.RestoreOriginalAsync(_lifetime.Token), "已恢复原样。", clearApplyFailure: true);
  }
  private async Task RunOperationAsync(Func<Task> operation, string success, bool clearApplyFailure = false)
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
        SetMessage(success);
      }
    }
    catch (OperationCanceledException) { }
    catch (Exception error) { ReportError(error); }
    finally { if (!_disposed) RefreshStatus(); }
  }

  public void RefreshStatus()
  {
    if (_disposed) return;
    var status = _service.GetStatus();
    ClientRunning = status.CodexRunning;
    _runtimeStatusError = !string.IsNullOrWhiteSpace(status.RuntimeError);
    WallpaperAutomaticallyPaused = !string.IsNullOrWhiteSpace(status.AutomaticPauseReason);
    Changed(nameof(WallpaperHasError));
    ClientStatus = ClientHasError ? "Codex 连接异常" : status.CodexRunning ? "Codex 已打开" : "Codex 未打开";
    WallpaperStatus = WallpaperHasError ? "壁纸异常" : status.Paused ? "壁纸已暂停" :
      WallpaperAutomaticallyPaused ? "自动暂停 · " + status.AutomaticPauseReason :
      status.WatcherRunning ? "壁纸运行中" : "壁纸未应用";
    ActiveWallpaperName = status.CurrentWallpaperLabel;
    IsPaused = status.Paused; _hasWallpaper = status.WatcherRunning;
    Changed(nameof(WallpaperRunning));
    ApplyAvailabilityChanged();
    if (!IsApplying && !string.IsNullOrWhiteSpace(status.RuntimeError) && _shownHostError != status.RuntimeError)
    {
      _shownHostError = status.RuntimeError; SetMessage(status.RuntimeError, true);
      if (ApplyState == WallpaperApplyState.Succeeded)
      { ApplyState = WallpaperApplyState.Failed; ApplyStatusText = "应用后出现问题"; }
    }
    if (status.RuntimeError is null) _shownHostError = null;
  }

  public Task<IReadOnlyList<WallpaperEngineItem>> GetWallpaperEngineAsync() => _service.ListWallpaperEngineAsync(_lifetime.Token);
  public Task<IReadOnlyCollection<string>> GetOfficialPreviewExecutablesAsync() =>
    _service.GetOfficialPreviewExecutablesAsync(_lifetime.Token);
  public Task<IReadOnlyList<SavedTheme>> GetSavedThemesAsync() => _service.ListSavedThemesAsync(_lifetime.Token);
  public Task<SavedTheme> SaveCurrentThemeAsync(string name) => _service.SaveCurrentThemeAsync(name, _lifetime.Token);
  public async Task SelectSavedThemeAsync(SavedTheme theme)
  {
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
  }

  public async Task CreateGroupAsync(string name, WallpaperCard? item = null)
  {
    try
    {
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
      SaveSettings(settings => WallpaperLibraryState.RemoveFromLibrary(settings, item.Item));
      if (SameItem(item.Item, SelectedWallpaper?.Item)) ClearDraft(false);
      RefreshGroups(); await ReloadAfterEditAsync("已从壁纸库移除，原文件保留。");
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
      // Check metadata changes before touching disk, then commit against the
      // latest settings after the OS operation so concurrent edits survive.
      var candidate = CloneSettings();
      WallpaperFileRemoval.RemoveReferences(candidate, plan);
      WallpaperLibraryState.Normalize(candidate);
      receipt = await _fileRemoval.RecycleAsync(plan, CloneSettings(), _lifetime.Token);
      if (IsInsideProject(SelectedWallpaper?.Item.Path, plan.ProjectDirectory)) ClearDraft(false);
      SaveSettings(settings => WallpaperFileRemoval.RemoveReferences(settings, plan));
      _fileRemoval.Complete(receipt);
      RefreshGroups();
      await ReloadAfterEditAsync("已移入回收站。");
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
    try { SaveSettings(action); RefreshGroups(); await ReloadAfterEditAsync(message); }
    catch (Exception error) { ReportError(error); }
  }
  public async Task AddLocalFilesAsync(IEnumerable<string> paths)
  {
    try
    {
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
        if (group?.IsCustom == true) WallpaperLibraryState.AddToGroup(settings, group.Id, items);
      });
      ClearSearch(); RefreshGroups(); await ReloadAfterEditAsync($"已添加 {items.Length} 个壁纸。");
    }
    catch (Exception error) { ReportError(error); }
  }
  public async Task ImportWallpaperEngineAsync(IReadOnlyList<WallpaperEngineItem> imported)
  {
    try
    {
      var currentGroup = SelectedGroup;
      var items = imported.Select(item => new WallpaperItem(item.MediaPath, item.Name,
        Path.GetExtension(item.MediaPath).ToUpperInvariant(), item.Kind, item.Length, File.GetLastWriteTime(item.MediaPath),
        WallpaperSource.WallpaperEngine, new WallpaperEngineReference
        { WorkshopId = item.WorkshopId, WorkshopRoot = item.WorkshopRoot, RelativePath = item.RelativePath, Name = item.Name })).ToArray();
      SaveSettings(settings =>
      {
        var group = settings.LibraryGroups.FirstOrDefault(group => group.Id == WallpaperLibraryState.WallpaperEngineGroupId)
          ?? settings.LibraryGroups.FirstOrDefault(group => group.Name.Equals("Wallpaper Engine", StringComparison.OrdinalIgnoreCase))
          ?? WallpaperLibraryState.CreateGroup(settings, "Wallpaper Engine");
        WallpaperLibraryState.AddToGroup(settings, group.Id, items);
        if (currentGroup?.IsCustom == true && currentGroup.Id != group.Id)
          WallpaperLibraryState.AddToGroup(settings, currentGroup.Id, items);
      });
      ClearSearch(); RefreshGroups(); await ReloadAfterEditAsync($"已导入 {items.Length} 个壁纸。");
    }
    catch (Exception error) { ReportError(error); }
  }
  public async Task SetLibraryPathAsync(string path)
  {
    try
    {
      var full = Path.GetFullPath(path);
      if (!Directory.Exists(full)) throw new DirectoryNotFoundException("壁纸库目录不存在。");
      SaveSettings(settings => settings.LibraryPath = full);
      Changed(nameof(LibraryPath)); await ReloadAfterEditAsync("已更换壁纸库目录。");
    }
    catch (Exception error) { ReportError(error); }
  }

  private async Task ReloadAfterEditAsync(string success)
  {
    ClearMessage();
    var revision = _messageRevision;
    if (await ReloadLibraryAsync() && revision == _messageRevision) SetMessage(success);
  }

  public void SaveLayout(double sidebar, double library)
  {
    if (!double.IsFinite(sidebar) || !double.IsFinite(library) || sidebar is <= 0 or >= 1 || library is <= 0 or >= 1) return;
    try
    {
      SaveSettings(settings => { settings.SidebarFraction = sidebar; settings.LibraryFraction = library; });
      Changed(nameof(SidebarFraction)); Changed(nameof(LibraryFraction));
    }
    catch (Exception error) { ReportError(error); }
  }
  public void ResetLayout() => SaveLayout(0.18, 54d / 82d);
  private void ChangeSettings(Action<AppSettings> action, string property)
  {
    try { SaveSettings(action); Changed(property); }
    catch (Exception error) { Changed(property); ReportError(error); }
  }
  private AppSettings CloneSettings() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(_settings))
    ?? throw new InvalidDataException("无法读取壁纸库设置。");
  private void SaveSettings(Action<AppSettings> action)
  {
    var next = CloneSettings(); action(next); _store.Save(next); _settings = next;
  }
  private void RefreshGroups(string? selectedId = null)
  {
    selectedId ??= _selectedGroup?.Id ?? WallpaperLibraryState.AllGroupId;
    Groups.Clear();
    foreach (var group in WallpaperLibraryState.GetOrderedGroups(_settings))
      Groups.Add(new LibraryGroup(group.Id, group.Name));
    _selectedGroup = Groups.FirstOrDefault(group => group.Id == selectedId) ?? Groups[0];
    Changed(nameof(SelectedGroup));
  }
  private void ClearSearch()
  {
    _searchDelay?.Cancel(); _searchText = ""; Changed(nameof(SearchText));
  }
  private void DraftChanged()
  {
    _draftRevision++; Changed(nameof(DraftPresentation)); ClearMessage(); ApplyAvailabilityChanged();
  }
  private void ClearDraft(bool resetPresentation)
  {
    if (_selectedWallpaper is not null) _selectedWallpaper.IsSelected = false;
    _selectedWallpaper = null;
    foreach (var card in Wallpapers) card.IsSelected = false;
    if (resetPresentation)
    { _draft = WallpaperPresentation.Default; NotifyPresentationProperties(); }
    Changed(nameof(SelectedWallpaper)); DraftChanged();
  }
  private void ApplyAvailabilityChanged() { Changed(nameof(CanApply)); Changed(nameof(CanPause)); }
  private static bool SameItem(WallpaperItem? first, WallpaperItem? second) => first is not null && second is not null &&
    string.Equals(first.Path, second.Path, StringComparison.OrdinalIgnoreCase);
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
    _disposed = true; _lifetime.Cancel(); _libraryLoad?.Cancel(); _searchDelay?.Cancel();
    _service.Dispose(); _libraryLoad?.Dispose(); _searchDelay?.Dispose(); _lifetime.Dispose();
  }
}
