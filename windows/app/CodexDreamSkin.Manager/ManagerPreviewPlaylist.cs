namespace CodexDreamSkin.Manager;

internal sealed record PlaybackOrderChoice(PlaylistMode Value, string Label);

internal sealed partial class ManagerViewModel
{
  // An empty ID is the explicit single-wallpaper option. Browsing the library
  // never changes a playback target that the user chose in the preview.
  public IReadOnlyList<PlaybackOrderChoice> PlaybackOrders { get; } = [
    new(PlaylistMode.Loop, "循环"), new(PlaylistMode.Sequential, "顺序"),
    new(PlaylistMode.Shuffle, "随机"), new(PlaylistMode.RepeatOne, "单个循环")
  ];
  private string _previewGroupId = "";
  public IReadOnlyList<LibraryGroup> PreviewPlaybackGroups { get; private set; } = [new("", "仅当前壁纸")];

  public string PreviewPlaybackGroupId
  {
    get => _previewGroupId;
    set
    {
      if (value is null || _previewGroupId == value || (value.Length != 0 && !Groups.Any(g => g.Id == value))) return;
      _previewGroupId = value;
      _editorMemory.PreviewGroupId = value;
      EditorMemoryChanged();
      Changed();
      Changed(nameof(UsePreviewGroup));
      Changed(nameof(PreviewApplyLabel));
      RefreshPlaybackTarget();
    }
  }

  public bool UsePreviewGroup => _previewGroupId.Length != 0;
  private bool PlaylistEditorActive => _playlistPanelOpen || UsePreviewGroup;
  internal string? PlaylistTargetId => UsePreviewGroup ? _previewGroupId : SelectedGroup?.Id;
  public string PreviewApplyLabel => UsePreviewGroup ? "应用播放" : "应用壁纸";
  public string PreviewApplyHint => UsePreviewGroup ? $"按当前设置播放「{PlaylistGroupName}」" : "单独应用预览中的壁纸，成功后停止轮播";
  public bool CanApplyPreview => UsePreviewGroup ? CanApplyPlaylist : CanApply;
  public string PreviewGroupSummary => _playlistLoading ? "正在读取分组…"
    : _playlistEntries.Count == 0 ? "这个分组没有可播放的壁纸"
    : !_playlistEntries.Any(e => e.Included) ? "请在分组播放中勾选壁纸"
    : $"{_playlistEntries.Count(e => e.Included)} 张 · {RequestedOrderHint}" + (PendingPlaybackEdit ? " · 待应用" : "");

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
      if (_playback is not { } active) return _requestedPlayback is null ? "" : "等待开始播放";
      var group = Groups.FirstOrDefault(g => g.Id == active.Group)?.Name ?? "分组";
      var sort = active.Options.Mode is PlaylistMode.Sequential or PlaylistMode.Loop ? $" · {SortLabel(active.Sort)}" : "";
      return $"当前播放 · {group} · {ModeLabel(active.Options.Mode)}{sort}";
    }
  }
  private string RequestedOrderHint => PlaylistMode switch
  {
    PlaylistMode.Sequential => $"按{SortLabel(SortOrder)}播放一遍",
    PlaylistMode.Loop => $"按{SortLabel(SortOrder)}循环",
    PlaylistMode.Shuffle => "每轮随机且不重复",
    _ => "重复播放一张"
  };
  private bool PendingPlaybackEdit => HasPlaylistChanges || _playback is { } active &&
    (active.Group != PlaylistTargetId || active.Options.Mode != PlaylistMode ||
      (PlaylistMode is PlaylistMode.Sequential or PlaylistMode.Loop && active.Sort != SortOrder));
  private void NotifyPlaybackSummary()
  {
    Changed(nameof(PreviewGroupSummary)); Changed(nameof(ActivePlaybackSummary));
  }
}
