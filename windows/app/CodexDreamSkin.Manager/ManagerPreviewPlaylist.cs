namespace CodexDreamSkin.Manager;

internal sealed record PlaybackOrderChoice(PlaylistMode Value, string Label);

internal sealed partial class ManagerViewModel
{
  // In group mode the two selectors edit one target. An already submitted
  // playback session owns its own group, order and timing until the next Apply.
  public IReadOnlyList<PlaybackOrderChoice> PlaybackOrders { get; } = [
    new(PlaylistMode.Shuffle, "随机播放"), new(PlaylistMode.Loop, "顺序播放"),
    new(PlaylistMode.ReverseLoop, "倒序播放"), new(PlaylistMode.RepeatOne, "单个循环"),
    new(PlaylistMode.Sequential, "顺序播放一次"), new(PlaylistMode.ReverseOnce, "倒序播放一次")
  ];
  private string _previewGroupId = "";
  public IReadOnlyList<LibraryGroup> PreviewPlaybackGroups { get; private set; } = [new("", "仅当前壁纸")];

  public string PreviewPlaybackGroupId
  {
    get => _previewGroupId;
    set
    {
      if (value is null || _previewGroupId == value || (value.Length != 0 && !Groups.Any(g => g.Id == value))) return;
      RememberPreviewGroup(value);
      if (value.Length != 0 && SelectedGroup?.Id != value)
        SelectedGroup = Groups.Single(g => g.Id == value);
      else RefreshPlaybackTarget();
    }
  }
  private void RememberPreviewGroup(string id)
  {
    if (_previewGroupId == id) return;
    _editorMemory.PreviewGroupId = _previewGroupId = id;
    EditorMemoryChanged();
    Changed(nameof(PreviewPlaybackGroupId));
    Changed(nameof(UsePreviewGroup));
    Changed(nameof(PreviewApplyLabel));
  }

  public bool UsePreviewGroup => _previewGroupId.Length != 0;
  private bool PlaylistEditorActive => _playlistPanelOpen || UsePreviewGroup;
  internal string? PlaylistTargetId => SelectedGroup?.Id;
  public string PreviewApplyLabel => UsePreviewGroup ? "应用播放" : "应用壁纸";
  private PlaylistEntry? PreviewEntry => SelectedWallpaper is { } selected
    ? _playlistEntries.FirstOrDefault(row => StringComparer.OrdinalIgnoreCase.Equals(selected.Key, row.Key)) : null;
  public bool PreviewExcluded => UsePreviewGroup && !_playlistLoading && PreviewEntry is { Included: false };
  public string GroupCommandLabel => SelectedWallpaper is not null && PreviewEntry is not { Included: true }
    ? "播放勾选项" : "应用轮播";
  internal void IncludePreviewInPlayback()
  {
    if (CanEditPlaylist && PreviewExcluded && PreviewEntry is { } row) row.Included = true;
  }
  public string PlaybackStartLabel
  {
    get
    {
      if (!CanSelectLibraryItems || _playlistLoading) return "正在更新播放列表…";
      if (PreviewEntry is { Included: true } selected && !CanContinueShuffle) return $"从这张开始 · {selected.Name}";
      if (SelectedWallpaper is not null && PreviewEntry is not { Included: true } && UsePreviewGroup)
        return PreviewExcluded ? "所选壁纸未勾选" : "所选壁纸不在本组";
      if (PlaylistMode == PlaylistMode.Shuffle) return CanContinueShuffle ? "继续本轮随机播放" : "随机选择首张";
      var start = PlaylistMode == PlaylistMode.RepeatOne
        ? _playlistEntries.FirstOrDefault(row => row.Included && StringComparer.OrdinalIgnoreCase.Equals(row.Key, _currentWallpaperKey)) : null;
      start ??= PlaylistMode.IsReverse() ? _playlistEntries.LastOrDefault(row => row.Included)
        : _playlistEntries.FirstOrDefault(row => row.Included);
      return start is null ? "尚未勾选壁纸" : $"首张 · {start.Name}";
    }
  }
  public string PreviewApplyHint => UsePreviewGroup ? $"「{PlaylistGroupName}」 · {PreviewGroupSummary}\n{PlaybackStartLabel}" : "单独应用预览中的壁纸，成功后停止轮播";
  public bool CanApplyPreview => UsePreviewGroup ? CanApplyPlaylist && (SelectedWallpaper is null || PreviewEntry is { Included: true }) : CanApply;
  public string PreviewGroupSummary
  {
    get
    {
      if (!CanSelectLibraryItems || _playlistLoading) return "正在读取分组…";
      if (_playlistEntries.Count == 0) return "这个分组没有可播放的壁纸";
      var entry = PreviewEntry;
      if (UsePreviewGroup && SelectedWallpaper is not null && entry is null) return "所选壁纸不在本组，请重新选择";
      if (entry is { Included: false }) return "所选壁纸未勾选，暂不参与轮播";
      var count = _playlistEntries.Count(row => row.Included);
      if (count == 0) return "请在分组播放中勾选壁纸";
      var hint = count == 1 && PlaylistMode.CyclesGroup()
        ? "仅 1 张，无法切换" : RequestedOrderHint;
      return $"{count} 张 · {hint}" + (PendingPlaybackEdit ? " · 待应用" : "");
    }
  }

  internal Task ApplyPreviewAsync() => UsePreviewGroup
    ? ApplyPlaylistAsync(PlaylistParameterChoice.Direct)
    : ApplyAsync();

  private void RefreshPreviewGroups()
  {
    if (UsePreviewGroup && !Groups.Any(group => group.Id == _previewGroupId))
      PreviewPlaybackGroupId = "";
    PreviewPlaybackGroups = [new("", "仅当前壁纸"), .. Groups];
    Changed(nameof(PreviewPlaybackGroups));
    Changed(nameof(PreviewPlaybackGroupId));
    NotifyPlaybackSummary();
    Changed(nameof(PlaylistGroupName));
    Changed(nameof(PreviewApplyHint));
  }

  // One draft field shared by Preview and Advanced. Partial text may be
  // visible while typing, but only a valid duration enters editor memory.
  private string? _intervalInput;
  public string PlaylistIntervalInput
  {
    get => _intervalInput ?? PlaylistIntervalText;
    set
    {
      if (!CanEditPlaylist || value is null || value == PlaylistIntervalInput) return;
      _intervalInput = value;
      CommitPlaylistInterval(value, formatEditor: false);
      NotifyIntervalFields();
      NotifyPlaylistChanges();
      NotifyPlaylistAvailability();
    }
  }
  public bool HasIntervalError => _intervalInput is { } text && !WallpaperGroupPlaylist.TryParseInterval(text, out _);
  public string IntervalHint => HasIntervalError ? "请输入 30 秒至 7 天的间隔" : "30 秒至 7 天 · 纯数字按秒计算";
  internal void FormatIntervalInput()
  {
    if (HasIntervalError) return;
    _intervalInput = null;
    NotifyIntervalFields();
  }
  private void NotifyIntervalFields()
  {
    Changed(nameof(PlaylistIntervalInput)); Changed(nameof(HasIntervalError)); Changed(nameof(IntervalHint));
  }

  // Library filters and pagination select what is visible, not what is
  // checked for playback. A new sort changes the next submission only.
  private void PlaylistSortChanged()
  {
    _playlistListingVersion = -1;
    RefreshPlaylistPanelIfNeeded();
    NotifyPlaybackSummary();
  }
  private static string SortLabel(LibrarySortOrder sort) => sort switch
  {
    LibrarySortOrder.Name => "名称",
    LibrarySortOrder.Largest => "文件大小",
    _ => "最近修改"
  };
  private string ModeLabel(PlaylistMode mode) => PlaybackOrders.First(option => option.Value == mode).Label;
  public string ActivePlaybackSummary
  {
    get
    {
      if ((_requestedPlayback ?? _playback) is not { } active) return "";
      var group = Groups.FirstOrDefault(g => g.Id == active.Group)?.Name ?? "分组";
      var sort = active.Options.Mode.IsOrdered() ? $" · {SortLabel(active.Sort)}" : "";
      var recovering = (active.RecoveryGeneration is not null && active.HandledRollbackError is null) || active.FailedKeys.Count > 0;
      var state = _requestedPlayback is not null ? "等待开始" : recovering ? "等待恢复" :
        IsPaused || WallpaperAutomaticallyPaused ? "已暂停" : "当前播放";
      var detail = _requestedPlayback is not null || recovering ? _playlistStatus : active.Name;
      return $"{state} · {group} · {ModeLabel(active.Options.Mode)}{sort}" +
        (string.IsNullOrWhiteSpace(detail) ? "" : $"\n{detail}");
    }
  }
  private string RequestedOrderHint => PlaylistMode switch
  {
    PlaylistMode.Sequential => SelectedWallpaper is null ? $"按{SortLabel(SortOrder)}播放一遍" : $"从所选按{SortLabel(SortOrder)}播到末尾",
    PlaylistMode.Loop => SelectedWallpaper is null ? $"按{SortLabel(SortOrder)}循环" : $"从所选按{SortLabel(SortOrder)}循环",
    PlaylistMode.ReverseLoop => SelectedWallpaper is null ? $"按{SortLabel(SortOrder)}倒序循环" : $"从所选按{SortLabel(SortOrder)}倒序循环",
    PlaylistMode.ReverseOnce => SelectedWallpaper is null ? $"按{SortLabel(SortOrder)}倒序播放一遍" : $"从所选按{SortLabel(SortOrder)}倒序播到首张",
    PlaylistMode.Shuffle => CanContinueShuffle ? "继续随机，不重复" :
      SelectedWallpaper is null ? "每轮随机且不重复" : "先播所选，再随机",
    _ => SelectedWallpaper is null ? "单张循环" : "只循环所选壁纸"
  };

  private string? _currentWallpaperKey;
  private void SyncPlayingWallpaper(string? runtimeError)
  {
    var key = _service.CurrentSelection is { } item ? WallpaperLibraryState.KeyFor(item) : null;
    if (!StringComparer.OrdinalIgnoreCase.Equals(key, _currentWallpaperKey))
    {
      _currentWallpaperKey = key;
      foreach (var card in Wallpapers) card.IsCurrent = StringComparer.OrdinalIgnoreCase.Equals(card.Key, key);
    }
    // A late decoder failure can restore the previous frame after Apply
    // succeeded. Never continue counting down against the failed wallpaper.
    if (_playlistSwitching || IsApplying || _playback is not { CurrentKey: not null } active) return;
    if (HandlePlaybackFailure(active) || active.RecoveryGeneration is not null) return;
    if (!string.IsNullOrWhiteSpace(runtimeError) && !StringComparer.OrdinalIgnoreCase.Equals(active.CurrentKey, key))
      EndPlaylistSession(active, "轮播已停止 · " + runtimeError);
  }
  private bool PendingPlaybackEdit => HasPlaylistChanges || _playback is { } active &&
    (active.Group != PlaylistTargetId || active.Options.Mode != PlaylistMode ||
      (PlaylistMode.IsOrdered() && active.Sort != SortOrder));
  private void NotifyPlaybackSummary()
  {
    Changed(nameof(PlaybackStartLabel)); Changed(nameof(PreviewGroupSummary)); Changed(nameof(ActivePlaybackSummary)); Changed(nameof(PreviewApplyHint));
  }
}
