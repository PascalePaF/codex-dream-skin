namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  // Only restore the editor. The initial library load will populate the selected
  // group's rows, and only an explicit Apply may create a playback session.
  private void RestorePlaylistMemory()
  {
    var changed = false;
    if (Groups.FirstOrDefault(group => group.Id == _editorMemory.PreviewGroupId) is { } restored)
    {
      _selectedGroup = restored;
      _previewGroupId = restored.Id;
    }
    else if (_editorMemory.PreviewGroupId != "")
    {
      _editorMemory.PreviewGroupId = "";
      changed = true;
    }
    foreach (var (id, timing) in _editorMemory.PlaylistTimings.ToArray())
    {
      var saved = SavedPlaylist(id);
      if (!Groups.Any(group => group.Id == id) || !Enum.IsDefined(timing.Mode) ||
          !WallpaperGroupPlaylist.ValidIntervals(timing.IntervalSeconds, timing.LoopIntervalSeconds, timing.ShuffleIntervalSeconds) ||
          SameTiming(timing, saved))
      {
        _editorMemory.PlaylistTimings.Remove(id);
        changed = true;
        continue;
      }
      // Membership and individual durations always come from the last Apply.
      var draft = saved.Copy();
      CopyTiming(timing, draft);
      _playlistDrafts[id] = draft;
    }
    if (changed) EditorMemoryChanged();
  }

  private void RememberPlaylistTiming(string id)
  {
    var timings = _editorMemory.PlaylistTimings;
    if (!_playlistDrafts.TryGetValue(id, out var draft) || SameTiming(draft, SavedPlaylist(id)))
    {
      if (timings.Remove(id)) EditorMemoryChanged();
      return;
    }
    if (timings.TryGetValue(id, out var existing) && SameTiming(draft, existing)) return;
    var timing = new WallpaperGroupPlaylist();
    CopyTiming(draft, timing);
    timings[id] = timing;
    EditorMemoryChanged();
  }

  private static bool SameTiming(WallpaperGroupPlaylist a, WallpaperGroupPlaylist b) =>
    a.Mode == b.Mode && a.IntervalSeconds == b.IntervalSeconds;

  private static void CopyTiming(WallpaperGroupPlaylist from, WallpaperGroupPlaylist to)
  {
    to.Mode = from.Mode;
    to.IntervalSeconds = from.IntervalSeconds;
  }
}
