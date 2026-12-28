namespace CodexDreamSkin.Manager;

internal enum PlaylistParameterChoice { Ask, Preview, Saved, Direct }

internal sealed class PlaylistEntry(string key, WallpaperItem item, bool included, Action<PlaylistEntry, bool> change) : ObservableState
{
  internal WallpaperItem Item { get; } = item;
  public string Name => Item.Name;
  public string Key { get; } = key;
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
  public string PlaylistGroupName => Groups.FirstOrDefault(g => g.Id == PlaylistTargetId)?.Name ?? "";
  internal TimeSpan? ActivePlaylistRemaining => _playback?.Remaining;
  public bool PlaylistRunning => _requestedPlayback is not null || _playback is not null;
  public bool CanEditPlaylist => PlaylistEditorActive && !_playlistLoading && !IsUpdateReserved;
  public bool CanApplyPlaylist => CanEditPlaylist && CanSelectLibraryItems && !HasIntervalError && !_stoppingGeneration && !IsApplying && !_playlistSwitching && !IsCacheBusy && _playlistEntries.Any(entry => entry.Included);
  public string PlaylistStatus
  {
    get => _playlistFeedback ?? _playlistStatus;
    private set { if (Set(ref _playlistStatus, value)) Changed(nameof(ActivePlaybackSummary)); }
  }
  private WallpaperGroupPlaylist SavedPlaylist(string groupId)
  {
    if (!_settings.GroupPlaylists.TryGetValue(groupId, out var saved)) return new();
    return saved.LoopIntervalSeconds is null && saved.ShuffleIntervalSeconds is null ? saved : saved.UnifiedCopy();
  }
  private WallpaperGroupPlaylist SelectedPlaylist => PlaylistTargetId is { } group
    ? _playlistDrafts.GetValueOrDefault(group) ?? SavedPlaylist(group) : new();
  public bool HasPlaylistChanges => HasIntervalError || PlaylistTargetId is { } group && _playlistDrafts.TryGetValue(group, out var draft) &&
    !draft.HasSameOptions(SavedPlaylist(group));
  internal bool HasAnyPlaylistChanges => HasIntervalError || IsPlaylistChoicePending ||
    _playlistDrafts.Any(pair => !pair.Value.HasSameOptions(SavedPlaylist(pair.Key)));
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
      {
        EditPlaylist(list => list.Mode = value);
        Changed(nameof(PlaylistMode));
      }
    }
  }

  internal void SetPlaylistPanelOpen(bool open)
  {
    DismissPlaylistChoice();
    _playlistPanelOpen = open;
    if (PlaylistEditorActive) RefreshPlaylistPanelIfNeeded();
    else
    {
      _playlistListingVersion = -1;
      _playlistScan?.Cancel();
      if (HasIntervalError)
      {
        _intervalInput = null;
        SetPlaylistFeedback(null);
        NotifyIntervalFields();
        NotifyPlaylistChanges();
      }
    }
    NotifyPlaylistAvailability();
  }
  private void PlaylistGroupChanged()
  {
    if (UsePreviewGroup)
      RememberPreviewGroup(Groups.Any(g => g.Id == _previewGroupId) ? SelectedGroup?.Id ?? "" : "");
    RefreshPlaybackTarget();
  }
  private void RefreshPlaybackTarget()
  {
    DismissPlaylistChoice();
    _playlistScan?.Cancel();
    Changed(nameof(PreviewApplyHint));
    _playlistListingVersion = -1;
    SetPlaylistFeedback(null);
    _playlistEntries = Array.Empty<PlaylistEntry>(); PlaylistDetail = null;
    // Clearing a selection that belongs to the previous group must preserve
    // its editor history. A search within this group never clears a draft.
    if (UsePreviewGroup && SelectedWallpaper is { } selected && PlaylistTargetId is { } group &&
        (_settings.ExcludedWallpaperKeys.Contains(selected.Key, StringComparer.OrdinalIgnoreCase) ||
          !WallpaperLibraryState.GroupMembership(_settings, group)(selected.Key)))
      ClearDraft(resetPresentation: true);
    Changed(nameof(PlaylistGroupName)); Changed(nameof(PlaylistEntries));
    NotifyPlaylistInputs();
    RefreshPlaylistPanelIfNeeded();
  }
  private void RefreshPlaylistPanelIfNeeded()
  {
    if (_disposed || !PlaylistEditorActive || PlaylistTargetId is not { } group || _playlistListingVersion == _playlistSettingsVersion) return;
    _playlistScan?.Cancel();
    var scan = _playlistScan = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    _playlistListingVersion = _playlistSettingsVersion;
    PlaylistListingReady = LoadPlaylistPanelAsync(group, scan);
  }
  private async Task LoadPlaylistPanelAsync(string groupId, CancellationTokenSource scan)
  {
    _playlistLoading = true; NotifyPlaylistAvailability();
    try
    {
      await WaitForLibraryGroupAsync(groupId, scan.Token);
      scan.Token.ThrowIfCancellationRequested();
      var items = await ReadPlaylistEditorAsync(groupId, scan.Token);
      scan.Token.ThrowIfCancellationRequested();
      if (groupId != PlaylistTargetId || !ReferenceEquals(_playlistScan, scan)) return;
      SetPlaylistEntries(items);
    }
    catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
    catch (Exception error)
    {
      if (!scan.IsCancellationRequested) { _playlistEntries = Array.Empty<PlaylistEntry>(); Changed(nameof(PlaylistEntries)); ReportError(error); }
    }
    finally
    {
      if (ReferenceEquals(_playlistScan, scan))
      {
        _playlistScan = null; _playlistLoading = false;
        if (_pendingPlaylistPreview is { } preview && !_playlistEntries.Any(row =>
          row.Included && StringComparer.OrdinalIgnoreCase.Equals(row.Key, preview.Key))) DismissPlaylistChoice();
        NotifyPlaylistAvailability();
      }
      scan.Dispose();
    }
  }
  // Preview only. A filtered grid must never shrink the playlist. Attach at
  // most one complete listing to that exact, short-lived browsing index.
  // Explicit refresh, a settings change or expiry discards the association.
  // Apply and every actual switch still verify the files independently.
  private async Task<IEnumerable<(string Key, WallpaperItem Item)>> ReadPlaylistEditorAsync(string groupId, CancellationToken token)
  {
    var scope = CurrentScope;
    if (_libraryIndex is not { } index || scope.Group != groupId || _libraryIndexVersion != _playlistSettingsVersion ||
        LibraryClock() - _libraryIndexCreated >= LibraryIndexLifetimeMs || !index.Matches(LibraryPath, scope))
    {
      var items = await LoadGroupForPlaybackAsync(groupId, token, scope.Sort);
      return items.Select(item => (WallpaperLibraryState.KeyFor(item), item));
    }
    var full = new LibraryScope("", groupId, LibraryKindFilter.All, LibraryOriginFilter.All, scope.Sort, false);
    LibraryListing listing;
    if (scope.CompleteGroup) listing = index.Select(scope);
    else if (index.CompletePlaylist is { } playlist) listing = playlist.Select(full);
    else
    {
      listing = await _library.ReadAsync(CloneSettings(), full, null, token, indexGroups: true);
      token.ThrowIfCancellationRequested();
      if (ReferenceEquals(_libraryIndex, index)) index.CompletePlaylist = listing.Index;
    }
    return listing.Entries.Select(entry => (entry.Key, entry.Item));
  }

  private async Task<IReadOnlyList<WallpaperItem>> LoadGroupForPlaybackAsync(string groupId, CancellationToken token,
    LibrarySortOrder sort = LibrarySortOrder.Name)
  {
    var settings = CloneSettings();
    var library = _loadPlaylistLibrary(settings.LibraryPath, null, token);
    var references = ReadLibraryReferencesAsync(settings, null, token);
    await Task.WhenAll(library, references);
    return await Task.Run(() => {
      token.ThrowIfCancellationRequested();
      var members = WallpaperLibraryState.Filter(settings, library.Result.Concat(references.Result), groupId);
      return (IReadOnlyList<WallpaperItem>)LibraryQuery.Apply(members, LibraryKindFilter.All,
        LibraryOriginFilter.All, sort, false, Array.Empty<string>()).ToArray();
    }, token);
  }

  // Availability checks use the order captured on Apply. An ordinary switch
  // with two known queued slots only needs those references for Next and
  // warm-up. Never rehash every unrelated saved Web cover on this path.
  private Task<(Dictionary<string, WallpaperItem>, string[])> ReadPlaylistAvailabilityAsync(
    PlaybackSession session, bool reconnect, CancellationToken token)
  {
    var settings = CloneSettings();
    var group = session.Group;
    var members = session.Members;
    var pair = settings.WallpaperEngineImports.Count + settings.LocalWallpaperPaths.Count > 2 &&
      ReferenceEquals(session, _playback) && !reconnect && session.CoverKey is null && session.Retry is null &&
      session.RecoveryGeneration is null && session.FailedKeys.Count == 0 ? session.Order.PeekQueuedPair() : null;
    var library = _loadPlaylistLibrary(settings.LibraryPath, null, token);
    // Only immutable submitted keys and the private settings copy go to the
    // worker. Keep the physical catalog's precedence over imported references.
    return Task.Run(async () =>
    {
      async Task<Dictionary<string, WallpaperItem>> ReadAsync()
      {
        var references = ReadLibraryReferencesAsync(settings, null, token);
        await Task.WhenAll(library, references).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return WallpaperLibraryState.Filter(settings, library.Result.Concat(references.Result), group)
          .ToDictionary(WallpaperLibraryState.KeyFor, StringComparer.OrdinalIgnoreCase);
      }

      if (pair is { } queued)
      {
        var imports = settings.WallpaperEngineImports;
        var local = settings.LocalWallpaperPaths;
        bool Wanted(string key) => queued.Contains(key, StringComparer.OrdinalIgnoreCase);
        settings.WallpaperEngineImports = imports.Where(reference =>
          WallpaperLibraryState.TryKeyForReference(reference, out var key) && Wanted(key)).ToList();
        settings.LocalWallpaperPaths = local.Where(Wanted).ToList();
        var found = await ReadAsync().ConfigureAwait(false);
        if (queued.All(found.ContainsKey)) return (found, queued);
        // An unavailable member may change the next choice or the bounds of
        // failure recovery. Reopen all references before consuming any slot.
        settings.WallpaperEngineImports = imports;
        settings.LocalWallpaperPaths = local;
      }
      var eligible = await ReadAsync().ConfigureAwait(false);
      return (eligible, members.Where(eligible.ContainsKey).ToArray());
    }, token);
  }
  // The complete, sorted library is the authoritative order for the next Apply.
  // Reuse it when available, even when only on-disk contents/timestamps changed.
  // Filtered results never trim an active queue or its editable membership.
  private void SyncPlaylistWithLibrary(bool complete)
  {
    if (!PlaylistEditorActive || PlaylistTargetId is null) return;
    if (!complete)
    {
      RefreshPlaylistPanelIfNeeded();
      return;
    }
    _playlistScan?.Cancel();
    _playlistScan = null;
    _playlistLoading = false;
    _playlistListingVersion = _playlistSettingsVersion;
    SetPlaylistEntries(Wallpapers.Select(card => (card.Key, card.Item)));
    if (_pendingPlaylistPreview is { } pending && !_playlistEntries.Any(row =>
        row.Included && StringComparer.OrdinalIgnoreCase.Equals(row.Key, pending.Key))) DismissPlaylistChoice();
    NotifyPlaylistAvailability();
  }
  private void SetPlaylistEntries(IEnumerable<(string Key, WallpaperItem Item)> items)
  {
    var keys = SelectedPlaylist.Members?.ToHashSet(StringComparer.OrdinalIgnoreCase);
    var entries = items.Select(row => new PlaylistEntry(row.Key, row.Item, keys?.Contains(row.Key) ?? true, SetPlaylistMember)).ToArray();
    if (entries.Length == _playlistEntries.Count && entries.Zip(_playlistEntries).All(pair =>
      pair.First.Key == pair.Second.Key && pair.First.Name == pair.Second.Name && pair.First.Included == pair.Second.Included)) return;
    var previousDetailKey = PlaylistDetail?.Key;
    _playlistEntries = entries;
    Changed(nameof(PlaylistEntries));
    PlaylistDetail = _playlistEntries.FirstOrDefault(row => string.Equals(row.Key, previousDetailKey, StringComparison.OrdinalIgnoreCase));
  }
  private void NotifyPlaylistAvailability()
  {
    Changed(nameof(CanApplyPreview)); Changed(nameof(PlaybackStartLabel)); Changed(nameof(PreviewGroupSummary));
    Changed(nameof(PreviewExcluded)); Changed(nameof(PreviewApplyHint)); Changed(nameof(GroupCommandLabel));
    Changed(nameof(CanEditPlaylist)); Changed(nameof(CanApplyPlaylist)); Changed(nameof(CanApply));
    NotifyLookActions();
  }
  private void NotifyPlaylistInputs()
  {
    _intervalInput = null;
    NotifyIntervalFields();
    NotifyPlaylistAvailability();
    Changed(nameof(PlaylistMode)); Changed(nameof(PlaylistIntervalText)); NotifyPlaylistChanges();
  }
  private void NotifyPlaylistChanges()
  {
    Changed(nameof(HasPlaylistChanges)); Changed(nameof(HasAnyPlaylistChanges)); Changed(nameof(UpdateStatusText));
    NotifyPlaybackSummary();
  }
  internal void DiscardPlaylistDraft()
  {
    if (!CanEditPlaylist || PlaylistTargetId is not { } group) return;
    DismissPlaylistChoice();
    var saved = SavedPlaylist(group);
    // If Apply is still preparing a different plan, keep the explicit reversal
    // as the editor's choice when that request eventually succeeds.
    if (_requestedPlayback?.Group == group) _playlistDrafts[group] = saved.Copy();
    else _playlistDrafts.Remove(group);
    RememberPlaylistTiming(group);
    var keys = saved.Members?.ToHashSet(StringComparer.OrdinalIgnoreCase);
    foreach (var entry in _playlistEntries) entry.Mark(keys?.Contains(entry.Key) ?? true);
    SetPlaylistFeedback(null);
    NotifyPlaylistInputs();
    NotifyPlaylistDetail();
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
    Changed(nameof(PlaylistIntervalText));
    if (formatEditor)
    {
      _intervalInput = null;
      NotifyIntervalFields();
      NotifyPlaylistAvailability();
    }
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
    if (!CanEditPlaylist || PlaylistTargetId is not { } group) return false;
    DismissPlaylistChoice();
    if (!_playlistDrafts.TryGetValue(group, out var draft))
      _playlistDrafts[group] = draft = SavedPlaylist(group).Copy();
    edit(draft);
    RememberPlaylistTiming(group);
    NotifyPlaylistChanges();
    return true;
  }
  // Editing a duration or toggling a checkbox alone never changes the start.
  // This explicit command can also target a member hidden by search or paging.
  internal void ChoosePlaylistStart()
  {
    if (!CanEditPlaylist || !CanSelectLibraryItems || IsCacheBusy ||
        PlaylistDetail is not { } entry || !_playlistEntries.Contains(entry)) return;
    if (!entry.Included) entry.Included = true;
    if (!entry.Included) return;
    var card = Wallpapers.FirstOrDefault(c => StringComparer.OrdinalIgnoreCase.Equals(c.Key, entry.Key));
    if (card is not null) MoveLibraryPage(Wallpapers.IndexOf(card) / LibraryPageSize + 1);
    else card = new WallpaperCard(entry.Item, WallpaperThumbnailSource.FromCatalog(entry.Item));
    ReaffirmPlaylistStart(card);
    SelectedWallpaper = card;
    DismissPlaylistChoice();
    NotifyPlaybackSummary();
  }

  private void SetPlaylistMember(PlaylistEntry entry, bool include)
  {
    if (!_playlistEntries.Contains(entry)) return;
    PlaylistDetail = entry;
    var members = SelectedPlaylist.Members is { } existing
      ? new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase)
      : _playlistEntries.Select(row => row.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (include) members.Add(entry.Key); else members.Remove(entry.Key);
    // The panel lists the complete group even while the library is filtered.
    // Ignore old checked keys from members removed since the draft was made.
    var all = include && _playlistEntries.All(row => members.Contains(row.Key)) &&
      PlaylistTargetId is { } group && WallpaperLibraryState.CoversDeclaredGroup(_settings, group, members);
    if (EditPlaylist(list => list.Members = all ? null : members.ToList())) entry.Mark(include);
    else entry.RestoreCheckbox();
    NotifyPlaylistAvailability();
  }
  public void SelectPlaylistMembers(bool all)
  {
    if (!EditPlaylist(list => list.Members = all ? null : new())) return;
    foreach (var row in _playlistEntries) row.Mark(all);
    NotifyPlaylistAvailability();
  }

  private sealed partial class PlaybackSession(string groupId, WallpaperGroupPlaylist options, string[] members, string? preferred,
    CancellationToken lifetime, TimeProvider clock, string? previous = null)
  {
    internal readonly string Group = groupId;
    internal readonly WallpaperGroupPlaylist Options = options;
    internal TimeSpan DurationFor(string key) => TimeSpan.FromSeconds(Options.Durations?.GetValueOrDefault(key, Options.EffectiveIntervalSeconds) ?? Options.EffectiveIntervalSeconds);
    internal readonly string[] Members = members;
    internal readonly string? StartKey = preferred;
    internal bool RepeatsSingleItem => Options.Mode == PlaylistMode.RepeatOne ||
      (Members.Length == 1 && Options.Mode.CyclesGroup());
    internal PlaylistRepeatSnapshot? RepeatSnapshot { get; private set; }
    internal long RepeatVersion { get; private set; }
    internal long RepeatCheckedAt { get; private set; }
    internal void RecordRepeatCheck(PlaylistRepeatSnapshot? snapshot, long version)
    {
      // A transient metadata error cannot replace the last readable stamp.
      // Force a full recheck until the file becomes observable again.
      RepeatSnapshot = snapshot ?? RepeatSnapshot;
      RepeatVersion = snapshot is null ? -1 : version;
      RepeatCheckedAt = Stamp;
    }
    internal long SubmittedRevision { get; init; }
    internal WallpaperPresentation? SubmittedParameters { get; init; }
    internal string? CurrentKey;
    internal WallpaperPresentation? CurrentParameters;
    internal bool ReplacePaused { get; set; }
    internal LibrarySortOrder Sort { get; init; }
    internal readonly PlaylistOrder Order = new(options.Mode, preferred, Random.Shared, previous);
    internal readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    internal TimeSpan Remaining;
    internal long Stamp = clock.GetTimestamp();
    internal bool WasSuspended;
    internal string? Name;
    internal string? Retry;
    // A failed candidate consumes its own slot, not the rest of the bag.
    // The exclusion set lives only until the next real successful switch.
    internal readonly HashSet<string> FailedKeys = new(StringComparer.OrdinalIgnoreCase);
    internal long? RecoveryGeneration;
    internal string? HandledRollbackError;
    internal string? CoverKey;
    internal PlaylistPreview? Preview;
    internal PlaylistWarmup? Warmup;
    internal WallpaperPresentation? DefaultParameters { get; init; }

    // A failed start keeps the current frame. A decoder that fails later can
    // restore a completely different generation, including its presentation.
    // Re-anchor to that frame without overwriting the user's editor draft.
    internal bool HoldSurvivor(WallpaperItem item, WallpaperPresentation presentation, IReadOnlyList<string> available, long now)
    {
      var key = WallpaperLibraryState.KeyFor(item);
      if (!Options.Mode.CyclesGroup() ||
          FailedKeys.Contains(key) || !available.Contains(key, StringComparer.OrdinalIgnoreCase) ||
          (RecoveryGeneration is null && !StringComparer.OrdinalIgnoreCase.Equals(key, CurrentKey))) return false;
      CurrentKey = key;
      CurrentParameters = presentation;
      Name = item.Name;
      // Re-anchor the next lap at the surviving image. A failed candidate
      // is not the visible member and must never become the shuffle anchor.
      Retry = null;
      Order.ResumeAtSurvivor(key, Members);
      FailedKeys.Clear();
      BeginInterval(key, now);
      // Keep RecoveryGeneration latched until a new frame commits. The
      // same fault can be reported repeatedly while this timer is running.
      return true;
    }
  }
  private sealed record PlaylistPreview(string Key, WallpaperPresentation Parameters, bool Save);
  private PlaylistPreview? _pendingPlaylistPreview;
  public bool IsPlaylistChoicePending => _pendingPlaylistPreview is not null;
  public string PlaylistPreviewHint => _pendingPlaylistPreview?.Save == true
    ? "轮播启动成功后，立即保存这张壁纸的预览参数。"
    : "自动保存已关闭。预览参数仅用于本次轮播。";
  public string PlaylistStoredLabel
  {
    get
    {
      lock (_presentationGate)
        return _pendingPlaylistPreview is { } pending && _presentations.ContainsKey(pending.Key) ? "用已存参数" : "用默认参数";
    }
  }
  internal void DismissPlaylistChoice()
  {
    if (_pendingPlaylistPreview is null) return;
    _pendingPlaylistPreview = null;
    Changed(nameof(IsPlaylistChoicePending)); Changed(nameof(HasAnyPlaylistChanges)); Changed(nameof(UpdateStatusText));
  }
  // Clicking the already highlighted card raises no selection change in WPF.
  // It is an explicit start request, unlike pressing Apply again by itself.
  internal void ReaffirmPlaylistStart(WallpaperCard card)
  {
    if (!ReferenceEquals(card, SelectedWallpaper) ||
        (_playback?.Options.Mode != PlaylistMode.Shuffle && _requestedPlayback?.Options.Mode != PlaylistMode.Shuffle)) return;
    _draftRevision++;
    NotifyPlaybackSummary();
  }

  private bool CanContinueShuffle => CanResumeShuffle(SelectedWallpaper is null ? null : _draft);
  private bool CanResumeShuffle(WallpaperPresentation? parameters) => PlaylistMode == PlaylistMode.Shuffle &&
    _service.PlaybackRollbackError is null && _service.CurrentVideoFailure is null &&
    _playback is { Options.Mode: PlaylistMode.Shuffle, FailedKeys.Count: 0 } active &&
    active.Group == PlaylistTargetId && active.SubmittedRevision == _draftRevision && active.SubmittedParameters == parameters &&
    !HasPlaylistChanges && active.Options.HasSameOptions(SelectedPlaylist) &&
    active.CurrentKey is not null && StringComparer.OrdinalIgnoreCase.Equals(active.CurrentKey, _currentWallpaperKey) &&
    active.Members.SequenceEqual(_playlistEntries.Where(row => row.Included).Select(row => row.Key), StringComparer.OrdinalIgnoreCase);

  internal Task ApplyPlaylistAsync(PlaylistParameterChoice choice = PlaylistParameterChoice.Ask)
  {
    if (_disposed || _stoppingGeneration || !CanApplyPlaylist || PlaylistTargetId is not { } group) return Task.CompletedTask;
    var members = _playlistEntries.Where(row => row.Included).Select(row => row.Key).ToArray();
    var selected = SelectedWallpaper?.Key;
    if (selected is not null && !members.Contains(selected, StringComparer.OrdinalIgnoreCase))
    {
      if (choice == PlaylistParameterChoice.Direct)
      {
        SetMessage("所选壁纸未参与当前分组播放。请先在「高级 → 播放」勾选它，或选择「仅当前壁纸」。", true);
        return Task.CompletedTask;
      }
      // The dedicated group command explicitly plays checked members only.
      selected = null;
    }
    // Only the selected member may opt in to a draft. Editing a different wallpaper
    // or group while the host prepares playback must never change the submitted plan.
    var pending = choice == PlaylistParameterChoice.Direct ? null : _pendingPlaylistPreview;
    if ((choice is PlaylistParameterChoice.Preview or PlaylistParameterChoice.Saved) && (pending is null || !members.Contains(pending.Key, StringComparer.OrdinalIgnoreCase) ||
      !StringComparer.OrdinalIgnoreCase.Equals(selected, pending.Key)))
    {
      DismissPlaylistChoice(); return Task.CompletedTask;
    }
    if ((choice is PlaylistParameterChoice.Ask or PlaylistParameterChoice.Direct) && selected is not null && members.Contains(selected, StringComparer.OrdinalIgnoreCase))
    {
      var saved = SavedParametersFor(selected);
      if (choice == PlaylistParameterChoice.Direct || _draft != saved)
      {
        var snapshot = new PlaylistPreview(selected, _draft, SaveParametersOnApply);
        if (choice == PlaylistParameterChoice.Direct) pending = snapshot;
        else
        {
          _pendingPlaylistPreview = snapshot;
          Changed(nameof(PlaylistPreviewHint)); Changed(nameof(PlaylistStoredLabel)); Changed(nameof(IsPlaylistChoicePending));
          Changed(nameof(HasAnyPlaylistChanges)); Changed(nameof(UpdateStatusText));
          return Task.CompletedTask;
        }
      }
    }
    NotifyManualWallpaperAction();
    _playbackIntent++;
    DismissPlaylistChoice();
    // A failed replacement keeps the old queue. Preserve the part of its
    // interval already played since the last tick, just like manual Apply.
    if (_requestedPlayback is null) SuspendForManualApply();
    CancelSession(_requestedPlayback);
    var options = SelectedPlaylist.Copy();
    var current = _service.CurrentSelection is { } item ? WallpaperLibraryState.KeyFor(item) : null;
    var start = selected;
    if (options.Mode == PlaylistMode.RepeatOne && start is null && current is not null &&
        members.Contains(current, StringComparer.OrdinalIgnoreCase)) start = current;
    var preview = choice is PlaylistParameterChoice.Preview or PlaylistParameterChoice.Direct ? pending : null;
    var submitted = selected is null ? null : preview?.Parameters ?? SavedParametersFor(selected);
    var sameShuffle = CanResumeShuffle(submitted) && current is not null;
    if (sameShuffle) start = null;
    var request = new PlaybackSession(group, options, members, start, _lifetime.Token, PlaylistClock, current)
      { Preview = preview, SubmittedParameters = submitted,
        DefaultParameters = DefaultPresentation, Sort = SortOrder, SubmittedRevision = _draftRevision,
        ReplacePaused = IsPaused || _service.CurrentVideoFailure is { PausedByFailure: true } };
    // A repeated click in Shuffle advances the same bag. Copy it so a failed
    // replacement cannot consume a member of the running session.
    if (sameShuffle)
    {
      request.Order.Resume(current!, _playback!.Order.RemainingKeys);
      request.Retry = _playback.Retry;
      if (selected is null) request.Preview = _playback.Preview;
    }
    _requestedPlayback = request;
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
  internal void StopPlaylistManually()
  {
    NotifyManualWallpaperAction();
    _playbackIntent++;
    StopPlaylist();
  }
  internal void StopPlaylist(string? message = null)
  {
    DismissPlaylistChoice();
    if (!PlaylistRunning) return;
    CancelSession(_requestedPlayback); _requestedPlayback = null;
    CancelSession(_playback); _playback = null;
    SetPlaylistFeedback(null);
    PlaylistStatus = message ?? "已停止播放";
    NotifyPlaylistRunning();
  }
  private void NotifyPlaylistRunning()
  {
    Changed(nameof(PlaylistRunning)); NotifyPlaylistAvailability(); NotifyPlaybackSummary();
  }
  // Capture elapsed time up to the click. A slow or cancelled manual Apply must
  // neither consume the rest of this item's interval nor restart it from zero.
  private PlaybackSession? SuspendForManualApply()
  {
    CancelPlaylistWarmup(_playback);
    var session = _requestedPlayback ?? _playback;
    if (session is not null && !session.WasSuspended && PlaylistHoldReason() is null)
    {
      var now = PlaylistClock.GetTimestamp();
      session.Remaining -= PlaylistClock.GetElapsedTime(session.Stamp, now);
      session.Stamp = now;
    }
    return session;
  }
  private void ResumeAfterManualFailure(PlaybackSession? session)
  {
    // Stop, Remove and Restore explicitly revoke the plan, even during Apply.
    if (session is null || !ReferenceEquals(session, _requestedPlayback ?? _playback)) return;
    session.Stamp = PlaylistClock.GetTimestamp();
    session.WasSuspended = PlaylistHoldReason() is not null;
  }
  internal Task TickPlaylistAsync()
  {
    var session = _requestedPlayback ?? _playback;
    if (!_playlistWork.IsCompleted || IsApplying || session is null || _disposed || _stoppingGeneration) return _playlistWork;
    _playlistWork = AdvancePlaylistAsync(session, session.Lifetime.Token);
    return _playlistWork;
  }
  private string? PlaylistHoldReason(PlaybackSession? request = null)
  {
    if (IsApplying || IsBatchEditing || IsCacheBusy || IsUpdateReserved || _recyclingProjects.Count != 0) return "等待当前操作完成";
    if (!ClientRunning) return "等待 Codex 打开";
    if (_service.DisplaySession.PauseReason is { } reason) return reason;
    return (request is { ReplacePaused: true } && ReferenceEquals(request, _requestedPlayback)) ||
      (request?.RecoveryGeneration is { } generation && _service.CurrentVideoFailure is { PausedByFailure: true } fault &&
        fault.Generation == generation)
      ? _service.PlaybackHoldForReplacement : _service.PlaybackHoldReason;
  }
  private bool HandlePlaybackFailure(PlaybackSession session)
  {
    if (!ReferenceEquals(session, _playback)) return false;
    if (_service.CurrentVideoFailure is { } fault && session.CurrentKey is { } key)
    {
      // Status refresh, the timer and the post-scan check can observe the
      // same decoder event. Schedule one recovery, never advance three times.
      if (session.RecoveryGeneration == fault.Generation) return false;
      CancelPlaylistWarmup(session);
      session.RecoveryGeneration = fault.Generation;
      if (session.CurrentParameters?.MediaMode == WallpaperMediaMode.Auto && _service.HasSubmittedCover &&
          session.Remaining > TimeSpan.Zero)
      {
        session.CoverKey = key;
        PlaylistStatus = "视频中断 · 正在恢复同一壁纸";
        NotifyPlaybackSummary();
      }
      else SkipFailedItem(session, key, session.Name, session.Members);
      return true;
    }
    if (_service.PlaybackRollbackError is not { } rollback) return false;
    EndPlaylistSession(session, "轮播已停止 · " + rollback);
    SyncPlayingWallpaper(rollback);
    return true;
  }

  private void SkipFailedItem(PlaybackSession session, string key, string? name, IReadOnlyList<string> available)
  {
    var current = _service.CurrentSelection;
    var visible = current is null ? null : WallpaperLibraryState.KeyFor(current);
    session.CoverKey = null;
    session.Remaining = TimeSpan.Zero;
    session.FailedKeys.Add(key);
    if (session.Options.Mode == PlaylistMode.RepeatOne ||
        !available.Any(k => !session.FailedKeys.Contains(k) && !StringComparer.OrdinalIgnoreCase.Equals(visible, k)))
    {
      FinishFailedPass(session, available);
      return;
    }
    PlaylistStatus = $"已跳过不可用的壁纸 · {name}";
    NotifyPlaybackSummary();
  }

  private void FinishFailedPass(PlaybackSession session, IReadOnlyList<string> available)
  {
    if (_service.CurrentSelection is { } current &&
        session.HoldSurvivor(current, _service.GetPresentation(), available, PlaylistClock.GetTimestamp()))
    {
      if (session.RecoveryGeneration is not null) session.HandledRollbackError = _service.PlaybackRollbackError;
      ApplyState = WallpaperApplyState.Succeeded;
      ApplyProgress = 100;
      ApplyStatusText = "已保留当前壁纸 · 下个间隔重试";
      SetMessage($"暂时没有其他可用壁纸，继续显示「{session.Name}」。", false);
      PlaylistStatus = "正在播放 · " + session.Name;
      NotifyPlaybackSummary();
      return;
    }
    const string stopped = "轮播已停止 · 没有其他可播放的壁纸";
    EndPlaylistSession(session, stopped);
    SetMessage(stopped, true);
  }
  private async Task<bool> TryExtendRepeatAsync(PlaybackSession session, long now, CancellationToken token)
  {
    if (session.RepeatSnapshot is not { } previous || session.RepeatVersion != _playlistSettingsVersion ||
        !ReferenceEquals(session, _playback) || session.RecoveryGeneration is not null ||
        session.FailedKeys.Count > 0 || session.Retry is not null || session.CurrentKey is not { } key ||
        PlaylistClock.GetElapsedTime(session.RepeatCheckedAt, now) >= PlaylistRepeatSnapshot.RecheckPeriod ||
        _service.ActiveSelection is not { } playing ||
        !StringComparer.OrdinalIgnoreCase.Equals(WallpaperLibraryState.KeyFor(playing), key)) return false;

    // Do not toggle the Apply button for a lightweight file check. A user
    // action, window loss or decoder failure may win the race while we wait.
    var current = await Task.Run(() => PlaylistRepeatSnapshot.Read(playing), token);
    token.ThrowIfCancellationRequested();
    if (_requestedPlayback is not null || IsApplying || HandlePlaybackFailure(session) ||
        PlaylistHoldReason(session) is not null) return true;
    if (current != previous || session.RepeatVersion != _playlistSettingsVersion ||
        !ReferenceEquals(playing, _service.ActiveSelection)) return false;
    session.BeginInterval(key, PlaylistClock.GetTimestamp());
    return true;
  }

  private async Task AdvancePlaylistAsync(PlaybackSession session, CancellationToken token)
  {
    var switching = false;
    try
    {
      if (HandlePlaybackFailure(session)) return;
      var now = PlaylistClock.GetTimestamp();
      var elapsed = PlaylistClock.GetElapsedTime(session.Stamp, now);
      session.Stamp = now;
      if (PlaylistHoldReason(session) is { } hold)
      {
        CancelPlaylistWarmup(session);
        session.WasSuspended = true; PlaylistStatus = hold; return;
      }
      // Losing the native target window destroys its underlay. Recover the
      // submitted frame before advancing, without charging disconnected time.
      var reconnect = session.CoverKey is null && ReferenceEquals(session, _playback) && session.CurrentKey is not null &&
        session.Remaining > TimeSpan.Zero && _service.CurrentSelection is null;
      if (!session.WasSuspended && !reconnect && session.CoverKey is null) session.Remaining -= elapsed;
      session.WasSuspended = false;
      if (!reconnect && session.CoverKey is null && session.Remaining > TimeSpan.Zero)
      {
        PlaylistStatus = "正在播放 · " + session.Name;
        TickPlaylistWarmup(session, now);
        return;
      }
      CancelPlaylistWarmup(session);
      session.ObserveDeadline(now);
      if (!reconnect && session.RepeatSnapshot is not null && await TryExtendRepeatAsync(session, now, token)) return;

      switching = _playlistSwitching = true; NotifyPlaylistAvailability();
      var version = _playlistSettingsVersion;
      var (eligible, keys) = await ReadPlaylistAvailabilityAsync(session, reconnect, token);
      token.ThrowIfCancellationRequested();
      if (HandlePlaybackFailure(session)) return;
      // A deletion, reimport or group edit may have occurred during enumeration.
      // Read the current snapshot on the next tick instead of applying a stale member.
      if (version != _playlistSettingsVersion || PlaylistHoldReason(session) is not null) return;
      // Scan only for availability. Keep the exact checked row order submitted
      // on Apply, even after resorting, editing metadata or starting a new lap.
      if (ReferenceEquals(session, _requestedPlayback) && session.StartKey is { } start && !eligible.ContainsKey(start))
      {
        const string missing = "所选壁纸已不可用，请重新选择。";
        EndPlaylistSession(session, missing);
        SetMessage(missing, true);
        return;
      }
      var visible = session.FailedKeys.Count != 0 && _service.ActiveSelection is { } active
        ? WallpaperLibraryState.KeyFor(active) : null;
      var cover = session.CoverKey is { } failed && eligible.ContainsKey(failed);
      reconnect = reconnect && eligible.ContainsKey(session.CurrentKey!);
      var next = cover ? session.CoverKey : reconnect ? session.CurrentKey :
        session.Retry is { } retry && eligible.ContainsKey(retry) ? retry :
        session.FailedKeys.Count > 0 ? session.Order.NextAfterFailure(keys, session.FailedKeys, visible) : session.Order.Next(keys);
      if (!reconnect && !cover) session.Retry = null;
      if (next is null)
      {
        // A member may have disappeared between a failed attempt and this scan.
        if (session.FailedKeys.Count > 0) FinishFailedPass(session, keys);
        else EndPlaylistSession(session, keys.Length == 0 ? "分组没有可播放的壁纸" : "播放已结束");
        return;
      }
      var item = eligible[next];
      PlaylistRepeatSnapshot? snapshot = null;
      if (session.RepeatsSingleItem)
      {
        snapshot = await Task.Run(() => PlaylistRepeatSnapshot.Read(item), token);
        token.ThrowIfCancellationRequested();
        if (HandlePlaybackFailure(session) || version != _playlistSettingsVersion || PlaylistHoldReason(session) is not null) return;
      }
      var replaced = session.RepeatSnapshot is not null && snapshot is not null && snapshot != session.RepeatSnapshot;
      // Let the video host loop its existing stream. Reapplying the same
      // member at every deadline restarts decoding and can flash the window.
      if (!cover && !replaced && session.RecoveryGeneration is null && ReferenceEquals(session, _playback) &&
          StringComparer.OrdinalIgnoreCase.Equals(session.CurrentKey, next) &&
          _service.ActiveSelection is { } playing && StringComparer.OrdinalIgnoreCase.Equals(WallpaperLibraryState.KeyFor(playing), next))
      {
        session.BeginInterval(next, PlaylistClock.GetTimestamp());
        if (session.RepeatsSingleItem) session.RecordRepeatCheck(snapshot, version);
        return;
      }
      var presentation = PlaylistPresentation(session, item, next, reconnect || cover || replaced, out var preview);
      var applyingAt = PlaylistClock.GetTimestamp();
      var result = await ApplySnapshotAsync(item, presentation, token, cover ? ApplySource.PlaybackCover : ApplySource.Playlist);
      var completedAt = PlaylistClock.GetTimestamp();
      token.ThrowIfCancellationRequested();
      if (result != ApplyResult.Succeeded)
      {
        var reason = PlaylistHoldReason(session);
        var badItem = result is ApplyResult.VideoFailed or ApplyResult.ItemFailed;
        if (result == ApplyResult.WindowPending || ((result == ApplyResult.Cancelled || badItem) && reason is not null))
        {
          session.WasSuspended = true;
          // Both recovery paths already have a key. Only ordinary Next()
          // consumed the cursor and needs a pending candidate.
          if (!reconnect && !cover) session.Retry = next;
          PlaylistStatus = reason ?? "等待 Codex 窗口恢复";
          return;
        }
        // Never replace an explicitly selected start or an existing queue
        // on a failed manual submission. Only an active rotation can skip.
        if (badItem && ReferenceEquals(session, _playback))
          SkipFailedItem(session, next, item.Name, keys);
        else EndPlaylistSession(session, string.IsNullOrWhiteSpace(Message) ? item.Name : Message);
        return;
      }
      // Save the submitted snapshot once. Never read a newer editor draft.
      if (preview is { Save: true } submitted)
      {
        session.Preview = submitted with { Save = false };
        if (eligible.TryGetValue(submitted.Key, out var target)) SaveAppliedPresentation(target, submitted.Parameters);
      }
      session.CurrentKey = next;
      session.CurrentParameters = presentation;
      session.Name = item.Name;
      session.CoverKey = null;
      session.RecoveryGeneration = null;
      session.HandledRollbackError = null;
      session.FailedKeys.Clear();
      if (!reconnect && !cover)
      {
        var timing = session.CompletedSwitch(PlaylistClock, now, applyingAt, completedAt);
        session.BeginInterval(next, completedAt);
        if (timing is not null)
        {
          LastPlaylistTiming = timing;
          Changed(nameof(PlaylistTimingSummary));
        }
      }
      else session.Stamp = completedAt;
      PlaylistStatus = "正在播放 · " + item.Name;
      var unchanged = version == _playlistSettingsVersion;
      if (ReferenceEquals(_requestedPlayback, session)) CommitPlayingGroup(session);
      else NotifyPlaybackSummary();
      // The initial commit can persist the submitted options and advance
      // the settings revision. Older external edits still force a new scan.
      if (session.RepeatsSingleItem) session.RecordRepeatCheck(snapshot, unchanged ? _playlistSettingsVersion : -1);
      else if (unchanged) PlanPlaylistWarmup(session, keys, key => eligible.GetValueOrDefault(key));
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    catch (Exception error)
    { if (!token.IsCancellationRequested) { EndPlaylistSession(session, error.Message); ReportError(error); } }
    finally { if (switching) { _playlistSwitching = false; NotifyPlaylistAvailability(); } }
  }

  private WallpaperPresentation PlaylistPresentation(PlaybackSession session, WallpaperItem item, string key,
    bool reuseCurrent, out PlaylistPreview? preview)
  {
    preview = session.Preview is { } candidate && StringComparer.OrdinalIgnoreCase.Equals(candidate.Key, key) ? candidate : null;
    lock (_presentationGate)
      return ForSource(item.ProjectType, (reuseCurrent ? session.CurrentParameters : null) ?? preview?.Parameters ??
        _presentations.GetValueOrDefault(key, session.DefaultParameters ?? DefaultPresentation));
  }

  // Keep the previous schedule and persisted choices until the first wallpaper in
  // the requested schedule has actually been accepted by the native wallpaper host.
  private void CommitPlayingGroup(PlaybackSession session)
  {
    CancelSession(_playback);
    _playback = session;
    _requestedPlayback = null;
    NotifyPlaybackSummary();
    try
    {
      if (!_settings.GroupPlaylists.TryGetValue(session.Group, out var saved) || !session.Options.HasSameOptions(saved))
        SaveSettings(settings => settings.GroupPlaylists[session.Group] = session.Options.Copy());
      if (_playlistDrafts.TryGetValue(session.Group, out var draft) && draft.HasSameOptions(session.Options))
        _playlistDrafts.Remove(session.Group);
      // The editor may have changed again while the host prepared this Apply.
      RememberPlaylistTiming(session.Group);
    }
    catch (Exception error) { SetPlaylistFeedback("播放已应用，分组设置未保存：" + error.Message); }
    NotifyPlaylistChanges();
  }

  private void EndPlaylistSession(PlaybackSession session, string message)
  {
    if (ReferenceEquals(_requestedPlayback, session))
    {
      CancelSession(_requestedPlayback); _requestedPlayback = null;
      SetPlaylistFeedback("播放未应用 · " + message);
      if (_playback is not null) ResumeAfterManualFailure(_playback);
      else PlaylistStatus = "";
    }
    else if (ReferenceEquals(_playback, session))
    {
      CancelSession(_playback); _playback = null;
      SetPlaylistFeedback(null);
      PlaylistStatus = message;
    }
    NotifyPlaylistRunning();
  }

  private void ForgetDeletedPlaylistGroups()
  {
    foreach (var id in _playlistDrafts.Keys.Where(id => !_settings.LibraryGroupOrder.Contains(id, StringComparer.Ordinal)).ToArray())
    {
      _playlistDrafts.Remove(id);
      RememberPlaylistTiming(id);
    }
    Changed(nameof(HasAnyPlaylistChanges)); Changed(nameof(UpdateStatusText));
    if (_requestedPlayback is { } requested && !_settings.LibraryGroupOrder.Contains(requested.Group, StringComparer.Ordinal))
      EndPlaylistSession(requested, "分组已删除");
    if (_playback is { } active && !_settings.LibraryGroupOrder.Contains(active.Group, StringComparer.Ordinal))
      EndPlaylistSession(active, "播放分组已删除");
  }
}
