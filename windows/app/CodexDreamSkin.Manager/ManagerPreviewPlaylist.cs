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
    : $"{_playlistEntries.Count(e => e.Included)} 张参与播放";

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
    Changed(nameof(PlaylistGroupName));
    Changed(nameof(PreviewApplyHint));
  }

  // The two panels share the same text as well as the parsed options. An
  // incomplete value is visible, but never applied to a running session.
  private string? _loopInput, _shuffleInput;
  public string LoopIntervalInput
  {
    get => _loopInput ?? IntervalOverride(SelectedPlaylist.LoopIntervalSeconds);
    set => SetModeInterval(value, shuffle: false);
  }
  public string ShuffleIntervalInput
  {
    get => _shuffleInput ?? IntervalOverride(SelectedPlaylist.ShuffleIntervalSeconds);
    set => SetModeInterval(value, shuffle: true);
  }
  private static string IntervalOverride(int? seconds) =>
    seconds is int n ? WallpaperGroupPlaylist.FormatInterval(n) : "";
  private static bool ValidInterval(string? text) =>
    string.IsNullOrWhiteSpace(text) || WallpaperGroupPlaylist.TryParseInterval(text, out _);
  public bool HasIntervalError => !ValidInterval(_loopInput) || !ValidInterval(_shuffleInput);
  public string IntervalHint => HasIntervalError ? "请输入 30 秒至 7 天，或留空" : "留空跟随分组 · 30 秒至 7 天";

  private void SetModeInterval(string? text, bool shuffle)
  {
    if (!CanEditPlaylist || text is null || text == (shuffle ? ShuffleIntervalInput : LoopIntervalInput)) return;
    if (shuffle) _shuffleInput = text; else _loopInput = text;
    if (ValidInterval(text))
    {
      int? seconds = WallpaperGroupPlaylist.TryParseInterval(text, out var n) ? n : null;
      if (seconds != (shuffle ? SelectedPlaylist.ShuffleIntervalSeconds : SelectedPlaylist.LoopIntervalSeconds))
        EditPlaylist(options => {
          if (shuffle) options.ShuffleIntervalSeconds = seconds; else options.LoopIntervalSeconds = seconds;
        });
    }
    NotifyIntervalFields();
    NotifyPlaylistChanges();
    NotifyPlaylistAvailability();
  }
  internal void FormatModeIntervals()
  {
    if (!HasIntervalError)
    {
      _loopInput = _shuffleInput = null;
      NotifyIntervalFields();
    }
  }
  private void NotifyIntervalFields()
  {
    Changed(nameof(LoopIntervalInput)); Changed(nameof(ShuffleIntervalInput));
    Changed(nameof(HasIntervalError)); Changed(nameof(IntervalHint));
  }
}
