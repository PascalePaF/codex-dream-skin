namespace CodexDreamSkin.Manager;

internal sealed class PlaylistEntry(WallpaperItem item, bool included, Action<PlaylistEntry, bool> change) : ObservableState
{
  public string Name => item.Name;
  public string Key { get; } = WallpaperLibraryState.KeyFor(item);
  private bool _included = included;
  public bool Included { get => _included; set { if (value != _included) change(this, value); } }
  internal void Mark(bool value) => Set(ref _included, value, nameof(Included));
  internal void RestoreCheckbox() => Changed(nameof(Included));
}

internal sealed partial class ManagerViewModel
{
  private readonly Func<string, string?, CancellationToken, Task<IReadOnlyList<WallpaperItem>>> _loadPlaylistLibrary;
  private readonly Dictionary<string, WallpaperGroupPlaylist> _playlistDrafts = new(StringComparer.Ordinal);
  private long _playlistSettingsVersion;
  private long _playlistListingVersion = -1;
  private bool _playlistPanelOpen, _playlistLoading, _playlistSwitching;
  private CancellationTokenSource? _playlistScan;
  private PlaybackSession? _requestedPlayback;
  private PlaybackSession? _playback;
  private Task _playlistWork = Task.CompletedTask;
  private string _playlistStatus = "";
  private string? _playlistFeedback;
  private IReadOnlyList<PlaylistEntry> _playlistEntries = Array.Empty<PlaylistEntry>();
  private PlaylistEntry? _playlistDetail;
  internal TimeProvider PlaylistClock { get; set; } = TimeProvider.System;
  internal Task PlaylistListingReady { get; private set; } = Task.CompletedTask;
  public IReadOnlyList<PlaylistEntry> PlaylistEntries => _playlistEntries;
  public string PlaylistGroupName => SelectedGroup?.Name ?? "";
  public bool PlaylistRunning => _requestedPlayback is not null || _playback is not null;
  public bool CanEditPlaylist => _playlistPanelOpen && !_playlistLoading && !IsUpdateReserved;
  public bool CanApplyPlaylist => CanEditPlaylist && !IsApplying && !_playlistSwitching && !IsCacheBusy && _playlistEntries.Any(entry => entry.Included);
  public string PlaylistStatus { get => _playlistFeedback ?? _playlistStatus; private set => Set(ref _playlistStatus, value); }
  private WallpaperGroupPlaylist SavedPlaylist(string groupId) => _settings.GroupPlaylists.GetValueOrDefault(groupId) ?? new();
  private WallpaperGroupPlaylist SelectedPlaylist => SelectedGroup is { } group
    ? _playlistDrafts.GetValueOrDefault(group.Id) ?? SavedPlaylist(group.Id) : new();
  public bool HasPlaylistChanges => SelectedGroup is { } group && _playlistDrafts.TryGetValue(group.Id, out var draft) &&
    !draft.HasSameOptions(SavedPlaylist(group.Id));
  public string PlaylistIntervalText => WallpaperGroupPlaylist.FormatInterval(SelectedPlaylist.IntervalSeconds);
  public PlaylistEntry? PlaylistDetail
  {
    get => _playlistDetail;
    set { if (Set(ref _playlistDetail, value)) NotifyPlaylistDetail(); }
  }
  public bool HasPlaylistDetail => PlaylistDetail is not null;
  public string PlaylistDetailInterval => PlaylistDetail is { } entry &&
    SelectedPlaylist.Durations?.TryGetValue(entry.Key, out var seconds) == true ? WallpaperGroupPlaylist.FormatInterval(seconds) : "";
  private void NotifyPlaylistDetail()
  {
    Changed(nameof(HasPlaylistDetail)); Changed(nameof(PlaylistDetailInterval));
  }
  public PlaylistMode PlaylistMode
  {
    get => SelectedPlaylist.Mode;
    set
    {
      if (CanEditPlaylist && Enum.IsDefined(value) && value != SelectedPlaylist.Mode)
        EditPlaylist(list => list.Mode = value);
    }
  }

  internal void SetPlaylistPanelOpen(bool open)
  {
    _playlistPanelOpen = open;
    _playlistListingVersion = -1;
    if (open) RefreshPlaylistPanelIfNeeded();
    else _playlistScan?.Cancel();
    NotifyPlaylistAvailability();
  }
  private void PlaylistGroupChanged()
  {
    _playlistListingVersion = -1;
    SetPlaylistFeedback(null);
    _playlistEntries = Array.Empty<PlaylistEntry>(); PlaylistDetail = null;
    Changed(nameof(PlaylistGroupName)); Changed(nameof(PlaylistEntries));
    NotifyPlaylistInputs();
    RefreshPlaylistPanelIfNeeded();
  }
  private void RefreshPlaylistPanelIfNeeded()
  {
    if (_disposed || !_playlistPanelOpen || SelectedGroup is not { } group || _playlistListingVersion == _playlistSettingsVersion) return;
    _playlistScan?.Cancel();
    var scan = _playlistScan = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    _playlistListingVersion = _playlistSettingsVersion;
    PlaylistListingReady = LoadPlaylistPanelAsync(group.Id, scan);
  }
  private async Task LoadPlaylistPanelAsync(string groupId, CancellationTokenSource scan)
  {
    _playlistLoading = true; NotifyPlaylistAvailability();
    try
    {
      var items = await LoadGroupForPlaybackAsync(groupId, scan.Token);
      scan.Token.ThrowIfCancellationRequested();
      var keys = SelectedPlaylist.Members?.ToHashSet(StringComparer.OrdinalIgnoreCase);
      var previousDetailKey = PlaylistDetail?.Key;
      _playlistEntries = items.Select(item => new PlaylistEntry(item, keys?.Contains(WallpaperLibraryState.KeyFor(item)) ?? true,
        SetPlaylistMember)).ToArray();
      Changed(nameof(PlaylistEntries));
      PlaylistDetail = _playlistEntries.FirstOrDefault(row => string.Equals(row.Key, previousDetailKey, StringComparison.OrdinalIgnoreCase));
    }
    catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
    catch (Exception error)
    {
      if (!scan.IsCancellationRequested) { _playlistEntries = Array.Empty<PlaylistEntry>(); Changed(nameof(PlaylistEntries)); ReportError(error); }
    }
    finally
    {
      if (ReferenceEquals(_playlistScan, scan)) { _playlistScan = null; _playlistLoading = false; NotifyPlaylistAvailability(); }
      scan.Dispose();
    }
  }
  private async Task<IReadOnlyList<WallpaperItem>> LoadGroupForPlaybackAsync(string groupId, CancellationToken token)
  {
    var settings = CloneSettings();
    var library = _loadPlaylistLibrary(settings.LibraryPath, null, token);
    var references = ReadLibraryReferencesAsync(settings, null, token);
    await Task.WhenAll(library, references);
    return await Task.Run(() => {
      token.ThrowIfCancellationRequested();
      return (IReadOnlyList<WallpaperItem>)WallpaperLibraryState.Filter(settings, library.Result.Concat(references.Result), groupId)
        .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }, token);
  }
  private void NotifyPlaylistAvailability()
  {
    Changed(nameof(CanEditPlaylist)); Changed(nameof(CanApplyPlaylist)); Changed(nameof(CanApply));
  }
  private void NotifyPlaylistInputs()
  {
    NotifyPlaylistAvailability();
    Changed(nameof(PlaylistMode)); Changed(nameof(PlaylistIntervalText)); Changed(nameof(HasPlaylistChanges));
  }
  private void SetPlaylistFeedback(string? text)
  {
    if (_playlistFeedback == text) return;
    _playlistFeedback = text; Changed(nameof(PlaylistStatus));
  }
  public bool CommitPlaylistInterval(string? text, bool formatEditor = true)
  {
    if (!CanEditPlaylist) return false;
    if (!WallpaperGroupPlaylist.TryParseInterval(text, out var seconds))
    {
      SetPlaylistFeedback("请输入 30 秒至 7 天的间隔，例如 90 秒或 1.5 小时。");
      return false;
    }
    if (seconds != SelectedPlaylist.IntervalSeconds) EditPlaylist(list => list.IntervalSeconds = seconds);
    SetPlaylistFeedback(null);
    if (formatEditor) Changed(nameof(PlaylistIntervalText));
    return true;
  }
  public bool CommitMemberInterval(PlaylistEntry? entry, string? text, bool formatEditor = true)
  {
    if (entry is null) return true;
    if (!CanEditPlaylist || !_playlistEntries.Contains(entry)) return false;
    var previous = SelectedPlaylist.Durations?.GetValueOrDefault(entry.Key) ?? 0;
    var seconds = 0;
    if (!string.IsNullOrWhiteSpace(text) && !WallpaperGroupPlaylist.TryParseInterval(text, out seconds))
    { SetPlaylistFeedback("单张时长须为 30 秒至 7 天，留空使用分组时长。"); return false; }
    SetPlaylistFeedback(null);
    if (previous == seconds)
    {
      if (formatEditor) Changed(nameof(PlaylistDetailInterval));
      return true;
    }
    var saved = EditPlaylist(list => {
      if (seconds == 0) list.Durations?.Remove(entry.Key);
      else (list.Durations ??= new(StringComparer.OrdinalIgnoreCase))[entry.Key] = seconds;
    });
    if (formatEditor) Changed(nameof(PlaylistDetailInterval));
    return saved;
  }
  private bool EditPlaylist(Action<WallpaperGroupPlaylist> edit)
  {
    if (!CanEditPlaylist || SelectedGroup is not { } group) return false;
    if (!_playlistDrafts.TryGetValue(group.Id, out var draft))
      _playlistDrafts[group.Id] = draft = SavedPlaylist(group.Id).Copy();
    edit(draft);
    Changed(nameof(HasPlaylistChanges));
    return true;
  }
  private void SetPlaylistMember(PlaylistEntry entry, bool include)
  {
    if (!_playlistEntries.Contains(entry)) return;
    PlaylistDetail = entry;
    var members = SelectedPlaylist.Members is { } existing
      ? new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase)
      : _playlistEntries.Select(row => row.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (include) members.Add(entry.Key); else members.Remove(entry.Key);
    if (EditPlaylist(list => list.Members = members.ToList())) entry.Mark(include);
    else entry.RestoreCheckbox();
    NotifyPlaylistAvailability();
  }
  public void SelectPlaylistMembers(bool all)
  {
    if (!EditPlaylist(list => list.Members = all ? null : new())) return;
    foreach (var row in _playlistEntries) row.Mark(all);
    NotifyPlaylistAvailability();
  }

  private sealed class PlaybackSession(string groupId, WallpaperGroupPlaylist options, HashSet<string> members, string? preferred,
    CancellationToken lifetime, TimeProvider clock)
  {
    internal readonly string Group = groupId;
    internal readonly WallpaperGroupPlaylist Options = options;
    internal TimeSpan DurationFor(string key) => TimeSpan.FromSeconds(Options.Durations?.GetValueOrDefault(key, Options.IntervalSeconds) ?? Options.IntervalSeconds);
    internal readonly HashSet<string> Members = members;
    internal readonly PlaylistOrder Order = new(options.Mode, preferred, Random.Shared);
    internal readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    internal TimeSpan Remaining;
    internal long Stamp = clock.GetTimestamp();
    internal bool WasSuspended;
    internal string? Name;
    internal string? Retry;
  }
  private Task ApplyPlaylistAsync()
  {
    if (_disposed || _stoppingGeneration || !CanApplyPlaylist || SelectedGroup is not { } group) return Task.CompletedTask;
    var selected = SelectedWallpaper is { } card ? WallpaperLibraryState.KeyFor(card.Item) : null;
    CancelSession(_requestedPlayback);
    var members = _playlistEntries.Where(row => row.Included).Select(row => row.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    _requestedPlayback = new PlaybackSession(group.Id, SelectedPlaylist.Copy(), members, selected, _lifetime.Token, PlaylistClock);
    SetPlaylistFeedback(null);
    PlaylistStatus = "正在准备播放…";
    NotifyPlaylistRunning();
    return TickPlaylistAsync();
  }
  private static void CancelSession(PlaybackSession? session)
  {
    if (session is null) return;
    session.Lifetime.Cancel();
    session.Lifetime.Dispose();
  }
  internal void StopPlaylist(string? message = null)
  {
    if (!PlaylistRunning) return;
    CancelSession(_requestedPlayback); _requestedPlayback = null;
    CancelSession(_playback); _playback = null;
    SetPlaylistFeedback(null);
    PlaylistStatus = message ?? "已停止播放";
    NotifyPlaylistRunning();
  }
  private void NotifyPlaylistRunning()
  {
    Changed(nameof(PlaylistRunning)); NotifyPlaylistAvailability();
  }
  internal Task TickPlaylistAsync()
  {
    var session = _requestedPlayback ?? _playback;
    if (!_playlistWork.IsCompleted || session is null || _disposed || _stoppingGeneration) return _playlistWork;
    _playlistWork = AdvancePlaylistAsync(session, session.Lifetime.Token);
    return _playlistWork;
  }
  private string? PlaylistHoldReason()
  {
    if (IsApplying || IsBatchEditing || IsCacheBusy || IsUpdateReserved || _recyclingProjects.Count != 0) return "等待当前操作完成";
    if (!ClientRunning) return "等待 Codex 打开";
    return _service.PlaybackHoldReason;
  }
  private async Task AdvancePlaylistAsync(PlaybackSession session, CancellationToken token)
  {
    var switching = false;
    try
    {
      var now = PlaylistClock.GetTimestamp();
      var elapsed = PlaylistClock.GetElapsedTime(session.Stamp, now);
      session.Stamp = now;
      if (PlaylistHoldReason() is { } hold)
      {
        session.WasSuspended = true; PlaylistStatus = hold; return;
      }
      if (!session.WasSuspended) session.Remaining -= elapsed;
      session.WasSuspended = false;
      if (session.Remaining > TimeSpan.Zero) { PlaylistStatus = "正在播放 · " + session.Name; return; }

      switching = _playlistSwitching = true; NotifyPlaylistAvailability();
      var version = _playlistSettingsVersion;
      var items = await LoadGroupForPlaybackAsync(session.Group, token);
      token.ThrowIfCancellationRequested();
      // A deletion, reimport or group edit may have occurred during enumeration.
      // Read the current snapshot on the next tick instead of applying a stale member.
      if (version != _playlistSettingsVersion || PlaylistHoldReason() is not null) return;
      var eligible = items.Where(item => session.Members.Contains(WallpaperLibraryState.KeyFor(item))).ToArray();
      var keys = eligible.Select(WallpaperLibraryState.KeyFor).ToArray();
      var next = session.Retry is { } retry && keys.Contains(retry, StringComparer.OrdinalIgnoreCase) ? retry : session.Order.Next(keys);
      session.Retry = null;
      if (next is null)
      {
        EndPlaylistSession(session, eligible.Length == 0 ? "分组没有可播放的壁纸" : "播放已结束"); return;
      }
      var item = eligible.First(entry => string.Equals(WallpaperLibraryState.KeyFor(entry), next, StringComparison.OrdinalIgnoreCase));
      WallpaperPresentation presentation;
      lock (_presentationGate) presentation = _presentations.GetValueOrDefault(next, WallpaperPresentation.Default);
      var result = await ApplySnapshotAsync(item, presentation, token, ApplySource.Playlist);
      token.ThrowIfCancellationRequested();
      if (result != ApplyResult.Succeeded)
      {
        var reason = PlaylistHoldReason();
        if (result == ApplyResult.WindowPending || (result == ApplyResult.Cancelled && reason is not null))
        {
          session.WasSuspended = true;
          session.Retry = next;
          PlaylistStatus = reason ?? "等待 Codex 窗口恢复";
          return;
        }
        EndPlaylistSession(session, string.IsNullOrWhiteSpace(Message) ? item.Name : Message);
        return;
      }
      session.Name = item.Name; session.Remaining = session.DurationFor(next); session.Stamp = PlaylistClock.GetTimestamp();
      PlaylistStatus = "正在播放 · " + item.Name;
      if (ReferenceEquals(_requestedPlayback, session)) CommitPlayingGroup(session);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    catch (Exception error)
    { if (!token.IsCancellationRequested) { EndPlaylistSession(session, error.Message); ReportError(error); } }
    finally { if (switching) { _playlistSwitching = false; NotifyPlaylistAvailability(); } }
  }

  // Keep the previous schedule and persisted choices until the first wallpaper in
  // the requested schedule has actually been accepted by the native wallpaper host.
  private void CommitPlayingGroup(PlaybackSession session)
  {
    CancelSession(_playback);
    _playback = session;
    _requestedPlayback = null;
    try
    {
      if (!_settings.GroupPlaylists.TryGetValue(session.Group, out var saved) || !session.Options.HasSameOptions(saved))
        SaveSettings(settings => settings.GroupPlaylists[session.Group] = session.Options.Copy());
      if (_playlistDrafts.TryGetValue(session.Group, out var draft) && draft.HasSameOptions(session.Options))
        _playlistDrafts.Remove(session.Group);
    }
    catch (Exception error) { SetPlaylistFeedback("播放已应用，分组设置未保存：" + error.Message); }
    Changed(nameof(HasPlaylistChanges));
  }

  private void EndPlaylistSession(PlaybackSession session, string message)
  {
    if (ReferenceEquals(_requestedPlayback, session))
    {
      CancelSession(_requestedPlayback); _requestedPlayback = null;
      SetPlaylistFeedback("播放未应用 · " + message);
      if (_playback is not null) _playback.Stamp = PlaylistClock.GetTimestamp();
      else PlaylistStatus = "";
    }
    else if (ReferenceEquals(_playback, session))
    {
      CancelSession(_playback); _playback = null;
      PlaylistStatus = message;
    }
    NotifyPlaylistRunning();
  }

  private void ForgetDeletedPlaylistGroups()
  {
    foreach (var id in _playlistDrafts.Keys.Where(id => !_settings.LibraryGroupOrder.Contains(id, StringComparer.Ordinal)).ToArray())
      _playlistDrafts.Remove(id);
    if (_requestedPlayback is { } requested && !_settings.LibraryGroupOrder.Contains(requested.Group, StringComparer.Ordinal))
      EndPlaylistSession(requested, "分组已删除");
    if (_playback is { } active && !_settings.LibraryGroupOrder.Contains(active.Group, StringComparer.Ordinal))
      EndPlaylistSession(active, "播放分组已删除");
  }
}
