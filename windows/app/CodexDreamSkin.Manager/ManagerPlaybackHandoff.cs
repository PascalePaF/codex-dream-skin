using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexDreamSkin.Manager;

// The launch argument contains a nonce and a digest only. Files and group membership
// always come from the re-opened library. Never open a media path from a handoff.
internal sealed record PlaybackQueueSnapshot(string Group, string Options, string[] Members, string[] Remaining, long Ticks,
  string? PreviewKey, WallpaperPresentation? Preview, bool SavePreview, LibrarySortOrder? Sort = null);
internal sealed record PlaybackDraft(string Identity, string Saved, WallpaperPresentation Draft);
internal sealed record ManagerPlaybackHandoff(int Schema, string Id, string InstallationId, long CreatedUtcTicks,
  string? Item, string? Presentation, PlaybackQueueSnapshot? Queue, PlaybackDraft[] Drafts,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WallpaperPresentation? RecoveredPresentation = null)
{
  private const int Limit = 16 * 1024 * 1024;
  internal static string Digest(string value) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
  internal static string Key(string key) => Digest(key.ToUpperInvariant());
  internal static string Identity(WallpaperItem item) => Digest(FormattableString.Invariant(
    $"{Key(WallpaperLibraryState.KeyFor(item))}|{item.Length}|{item.LastWriteTime.ToUniversalTime().Ticks}"));
  internal static string Parameters(WallpaperPresentation options) => Digest(WallpaperPresentationStorage.Serialize(options));
  internal static string Options(WallpaperGroupPlaylist playlist)
  {
    var options = new {
      playlist.Mode, playlist.IntervalSeconds,
      Members = playlist.Members?.Select(Key).Order(StringComparer.Ordinal).ToArray(),
      Durations = playlist.Durations?.Select(pair => new { Id = Key(pair.Key), pair.Value }).OrderBy(row => row.Id, StringComparer.Ordinal).ToArray()
    };
    // Preserve the exact A13 digest for an in-flight upgrade with no overrides.
    return playlist.LoopIntervalSeconds is null && playlist.ShuffleIntervalSeconds is null
      ? Digest(JsonSerializer.Serialize(options))
      : Digest(JsonSerializer.Serialize(new { Options = options, playlist.LoopIntervalSeconds, playlist.ShuffleIntervalSeconds }));
  }

  private static string FileAt(string cache, string id) => ManagerUpdateProtocol.Child(cache, "playback-" + id + ".json");
  internal ManagerUpdateTicket Save(ManagerUpdateTicket ticket)
  {
    Validate(ticket);
    var path = FileAt(ManagerUpdateProtocol.Child(ticket.Root, "Updates"), Id);
    ManagerUpdateProtocol.WriteNew(path, this, Limit);
    return ticket with { PlaybackSha256 = ManagerUpdateProtocol.Hash(path) };
  }

  private static bool ValidKeys(string[]? keys) => keys is { Length: <= WallpaperLibraryState.MaximumItems } &&
    keys.All(ManagerUpdateProtocol.IsHash) && keys.Distinct(StringComparer.Ordinal).Count() == keys.Length;
  private void Validate(ManagerUpdateTicket ticket)
  {
    if (Schema != 1 || !Guid.TryParseExact(Id, "N", out _) || Id != ticket.Id || CreatedUtcTicks != ticket.CreatedUtcTicks ||
        InstallationId != ticket.InstallationId || !Guid.TryParseExact(InstallationId, "N", out _) ||
        (Item is not null && !ManagerUpdateProtocol.IsHash(Item)) ||
        (Presentation is not null && !ManagerUpdateProtocol.IsHash(Presentation)) || (Item is null) != (Presentation is null) ||
        (RecoveredPresentation is not null && (Item is null || Queue is not null)) ||
        Drafts is null || Drafts.Length > WallpaperLibraryState.MaximumItems ||
        Drafts.Any(d => d is null || d.Draft is null || !ManagerUpdateProtocol.IsHash(d.Identity) || !ManagerUpdateProtocol.IsHash(d.Saved)) ||
        Drafts.Select(d => d.Identity).Distinct().Count() != Drafts.Length)
      throw new InvalidDataException("壁纸更新交接记录不完整。");
    RecoveredPresentation?.Validate();
    foreach (var draft in Drafts) draft.Draft.Validate();
    if (Queue is { } list && (Item is null || !ManagerUpdateProtocol.IsHash(list.Group) || !ManagerUpdateProtocol.IsHash(list.Options) ||
        list.Ticks < 0 || list.Ticks > TimeSpan.FromSeconds(WallpaperGroupPlaylist.MaximumSeconds).Ticks ||
        (list.Sort is { } sort && !Enum.IsDefined(sort)) || !ValidKeys(list.Members) || list.Members.Length == 0 || !ValidKeys(list.Remaining) || list.Remaining.Except(list.Members).Any() ||
        (list.PreviewKey is null) != (list.Preview is null) || (list.PreviewKey is not null && !list.Members.Contains(list.PreviewKey))))
      throw new InvalidDataException("分组播放的更新记录不完整。");
    Queue?.Preview?.Validate();
  }

  private sealed record UpdateClaim(string Id, string Version);
  internal static ManagerPlaybackHandoff Claim(string token, ManagerUpdateInstallation installation) =>
    Claim(token, installation, TimeProvider.System, out _);

  internal static ManagerPlaybackHandoff Claim(string token, ManagerUpdateInstallation installation, TimeProvider clock,
    out long receiptAt)
  {
    if (token.Length != 97 || token[32] != '.' || !Guid.TryParseExact(token[..32], "N", out _) ||
        !ManagerUpdateProtocol.IsHash(token[33..])) throw new InvalidDataException("更新交接标识无效。");
    var id = token[..32];
    var ticket = ManagerUpdateProtocol.Read<ManagerUpdateTicket>(ManagerUpdateProtocol.Child(installation.Cache, "handoff-" + id + ".json"));
    var marker = ManagerUpdateProtocol.Read<UpdateClaim>(ManagerUpdateProtocol.Child(installation.Cache, "claimed-" + id + ".json"));
    if (ticket.Schema != 1 || ticket.Id != id || marker.Id != id || marker.Version != ticket.Version ||
        ticket.InstallationId != installation.Manifest.InstallationId ||
        (ticket.Version != installation.Manifest.Version && ticket.PreviousVersion != installation.Manifest.Version) ||
        !string.Equals(ticket.Root, installation.Root, StringComparison.OrdinalIgnoreCase) || ticket.PlaybackSha256 != token[33..] ||
        ticket.CreatedUtcTicks < DateTime.UtcNow.AddMinutes(-30).Ticks || ticket.CreatedUtcTicks > DateTime.UtcNow.AddMinutes(1).Ticks)
      throw new InvalidDataException("更新交接已过期或安装身份不一致。");
    var path = FileAt(installation.Cache, id);
    ManagerUpdateProtocol.Safe(path);
    ManagerPlaybackHandoff snapshot;
    using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
      if (held.Length is < 1 or > Limit || ManagerUpdateProtocol.Hash(path) != ticket.PlaybackSha256)
        throw new InvalidDataException("更新前后的播放记录不一致。");
      snapshot = ManagerUpdateProtocol.Read<ManagerPlaybackHandoff>(path, Limit);
      snapshot.Validate(ticket);
      ManagerUpdateProtocol.WriteNew(ManagerUpdateProtocol.Child(installation.Cache, "resumed-" + id + ".json"), marker);
      receiptAt = clock.GetTimestamp();
    }
    // Only this manager's verified, single-use record is disposable.
    try { if (ManagerUpdateProtocol.Hash(path) == ticket.PlaybackSha256) File.Delete(path); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    return snapshot;
  }
}

internal sealed partial class ManagerViewModel
{
  private bool _resumingUpdate;
  private long _playbackIntent;
  internal string? UpgradePlaybackToken { private get; init; }
  private string PendingPlaylistNames => string.Join("、", Groups.Where(group =>
    ((IsPlaylistChoicePending || HasIntervalError) && group.Id == PlaylistTargetId) ||
    (_playlistDrafts.TryGetValue(group.Id, out var draft) && !draft.HasSameOptions(SavedPlaylist(group.Id)))).Select(group => group.Name));

  internal ManagerUpdateTicket SaveUpdatePlayback(ManagerUpdateTicket ticket)
  {
    if (!IsUpdateReserved || HasAnyPlaylistChanges || IsApplying || _playlistSwitching || _requestedPlayback is not null)
      throw new InvalidOperationException("仍有壁纸操作尚未完成，更新已延后。");
    var drafts = new List<PlaybackDraft>();
    lock (_presentationGate)
    {
      foreach (var (key, history) in _presentationHistories)
      {
        var saved = _presentations.GetValueOrDefault(key, DefaultPresentation);
        if (saved != history.Current) drafts.Add(new(ManagerPlaybackHandoff.Key(key), ManagerPlaybackHandoff.Parameters(saved), history.Current));
      }
    }
    var item = _service.ActiveSelection;
    if (item is null && drafts.Count == 0) return ticket;
    // The decoder may have rolled back before the next status refresh. Keep
    // checking preferences.json against the last submission, but restore the
    // actual visible parameters without reviving the failed item's timer.
    var rollback = item is not null && _service.PlaybackRollbackError is not null;
    var visible = item is null ? null : _service.GetPresentation();
    var submitted = rollback ? _service.LastSubmittedPresentation : visible;
    PlaybackQueueSnapshot? queue = null;
    if (!rollback && item is not null && _playback is { } active && active.Members.Contains(WallpaperLibraryState.KeyFor(item), StringComparer.OrdinalIgnoreCase) &&
        active.Options.HasSameOptions(SavedPlaylist(active.Group)))
    {
      var elapsed = active.WasSuspended || _service.PlaybackHoldReason is not null ? TimeSpan.Zero : PlaylistClock.GetElapsedTime(active.Stamp);
      var ticks = Math.Max(0, (active.Remaining - elapsed).Ticks);
      queue = new(ManagerPlaybackHandoff.Key(active.Group), ManagerPlaybackHandoff.Options(active.Options),
        active.Members.Select(ManagerPlaybackHandoff.Key).ToArray(), active.Order.RemainingKeys.Select(ManagerPlaybackHandoff.Key).ToArray(), ticks,
        active.Preview is null ? null : ManagerPlaybackHandoff.Key(active.Preview.Key), active.Preview?.Parameters, active.Preview?.Save == true, active.Sort);
    }
    return new ManagerPlaybackHandoff(1, ticket.Id, ticket.InstallationId, ticket.CreatedUtcTicks,
      item is null ? null : ManagerPlaybackHandoff.Identity(item), submitted is null ? null : ManagerPlaybackHandoff.Parameters(submitted),
      queue, drafts.ToArray(), visible != submitted ? visible : null).Save(ticket);
  }

  private async Task ResumeUpdateAsync(string token)
  {
    _resumingUpdate = true;
    try
    {
      var stop = _lifetime.Token;
      var version = Version;
      var clock = PlaylistClock;
      var (snapshot, receiptAt) = await Task.Run(() =>
      {
        var result = ManagerPlaybackHandoff.Claim(token,
          ManagerUpdateProtocol.Inspect(Environment.ProcessPath ?? "", version, stop), clock, out var stamp);
        return (result, stamp);
      }, stop);
      if (_playbackIntent == 0) await RestoreUpdatePlaybackAsync(snapshot, stop, receiptAt);
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    catch (Exception error)
    {
      if (!_disposed) { Program.AppendErrorLog(error); SetMessage("已完成更新。播放记录校验未通过，请手动应用壁纸。", true); }
    }
    finally { _resumingUpdate = false; }
  }

  internal async Task RestoreUpdatePlaybackAsync(ManagerPlaybackHandoff snapshot, CancellationToken token, long? receiptAt = null)
  {
    // Claim writes the single-use receipt before this scan and host Apply.
    // Only a successful restoration starts the saved countdown.
    var restoringAt = receiptAt ?? PlaylistClock.GetTimestamp();
    var version = _playlistSettingsVersion;
    var intent = _playbackIntent;
    var library = await LoadGroupForPlaybackAsync(WallpaperLibraryState.AllGroupId, token, SortOrder);
    token.ThrowIfCancellationRequested();
    if (_disposed || IsApplying || PlaylistRunning || intent != _playbackIntent || version != _playlistSettingsVersion ||
        _service.GetStatus().WatcherRunning) return;
    var drafts = snapshot.Drafts.ToDictionary(d => d.Identity, StringComparer.Ordinal);
    foreach (var entry in library)
    {
      if (drafts.Count == 0) break;
      var key = WallpaperLibraryState.KeyFor(entry);
      if (!drafts.Remove(ManagerPlaybackHandoff.Key(key), out var draft) || _presentationHistories.ContainsKey(key)) continue;
      WallpaperPresentation saved;
      lock (_presentationGate) saved = _presentations.GetValueOrDefault(key, DefaultPresentation);
      if (draft.Saved != ManagerPlaybackHandoff.Parameters(saved)) continue;
      var history = new WallpaperEditHistory(saved, UndoHistoryLimit);
      history.Set(draft.Draft);
      _presentationHistories[key] = history;
      if (SaveParametersOnApply && _editorMemory.Drafts.TryAdd(key, draft.Draft)) EditorMemoryChanged();
    }
    if (snapshot.Item is null) return;
    var item = library.SingleOrDefault(entry => ManagerPlaybackHandoff.Identity(entry) == snapshot.Item);
    var stored = _service.GetPresentation();
    if (item is null || ManagerPlaybackHandoff.Parameters(stored) != snapshot.Presentation || !_service.GetStatus().CodexRunning)
    {
      SetMessage("上次壁纸、参数或目标窗口已变化，请手动应用。", false);
      return;
    }
    var keyNow = WallpaperLibraryState.KeyFor(item);
    PlaybackSession? pending = null;
    try
    {
      if (snapshot.Queue is { } queue && Groups.SingleOrDefault(g => ManagerPlaybackHandoff.Key(g.Id) == queue.Group) is { } group &&
          SavedPlaylist(group.Id) is { } options && (ManagerPlaybackHandoff.Options(options) == queue.Options ||
            (_settings.GroupPlaylists.TryGetValue(group.Id, out var original) && ManagerPlaybackHandoff.Options(original) == queue.Options)))
      {
        var members = queue.Members.ToHashSet(StringComparer.Ordinal);
        var libraryOrder = WallpaperLibraryState.Filter(CloneSettings(), library, group.Id)
          .Select(WallpaperLibraryState.KeyFor).ToArray();
        var byDigest = libraryOrder.ToDictionary(ManagerPlaybackHandoff.Key);
        if (members.Contains(ManagerPlaybackHandoff.Key(keyNow)) && byDigest.ContainsKey(ManagerPlaybackHandoff.Key(keyNow)) &&
            !queue.Remaining.Contains(ManagerPlaybackHandoff.Key(keyNow)))
        {
          // A15 had no sort marker and used alphabetical order. Migrate
          // only unplayed members of its ordered queues, preserving the
          // current wallpaper, its remaining time, and shuffled queues.
          var legacyOrder = queue.Sort is null && options.Mode is PlaylistMode.Sequential or PlaylistMode.Loop;
          var orderedKeys = legacyOrder
            ? libraryOrder.Where(key => members.Contains(ManagerPlaybackHandoff.Key(key))).ToArray()
            : queue.Members.Where(byDigest.ContainsKey).Select(k => byDigest[k]).ToArray();
          var remaining = queue.Remaining.Where(byDigest.ContainsKey).Select(k => byDigest[k]);
          if (legacyOrder)
          {
            var unplayed = remaining.ToHashSet(StringComparer.OrdinalIgnoreCase);
            remaining = orderedKeys.Where(unplayed.Contains);
          }
          pending = new PlaybackSession(group.Id, options.Copy(), orderedKeys, keyNow, _lifetime.Token, PlaylistClock)
            { Sort = queue.Sort ?? SortOrder, DefaultParameters = DefaultPresentation, CurrentKey = keyNow,
              // A selection made during startup is a new request, even if it
              // predates reconstruction of a shuffled session.
              SubmittedRevision = SelectedWallpaper is null ? _draftRevision : -1 };
          pending.Order.Resume(keyNow, remaining);
          if (queue.PreviewKey is not null && queue.Preview is not null && byDigest.TryGetValue(queue.PreviewKey, out var previewKey))
            pending.Preview = new PlaylistPreview(previewKey, queue.Preview, queue.SavePreview);
          pending.Remaining = TimeSpan.FromTicks(Math.Min(queue.Ticks, pending.DurationFor(keyNow).Ticks));
          pending.Name = item.Name;
          pending.CurrentParameters = snapshot.RecoveredPresentation ?? stored;
        }
      }
      if (await ApplySnapshotAsync(item, snapshot.RecoveredPresentation ?? stored, token,
          pending is null ? ApplySource.Upgrade : ApplySource.Playlist) != ApplyResult.Succeeded) return;
      if (pending is not null && !_disposed && !PlaylistRunning && version == _playlistSettingsVersion && intent == _playbackIntent)
      {
        var now = PlaylistClock.GetTimestamp();
        pending.BeginInterval(keyNow, now, pending.Remaining, PlaylistClock.GetElapsedTime(restoringAt, now));
        _playback = pending;
        PlanPlaylistWarmup(pending, pending.Members, key => library.FirstOrDefault(entry =>
          StringComparer.OrdinalIgnoreCase.Equals(key, WallpaperLibraryState.KeyFor(entry))));
        pending = null;
        PlaylistStatus = "正在播放 · " + item.Name;
        NotifyPlaylistRunning();
      }
      else if (snapshot.Queue is not null && !_disposed)
        SetMessage("已恢复壁纸。轮播分组有变化，请重新确认轮播。", false);
    }
    finally { CancelSession(pending); }
  }
}
