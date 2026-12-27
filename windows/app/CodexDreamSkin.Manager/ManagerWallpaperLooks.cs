namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  // Internal copy buffer. Do not read the system clipboard or propagate a
  // source wallpaper's audio, playback policy or choice of media.
  private WallpaperPresentation? _copiedLook;
  private sealed record AppliedLook(WallpaperItem Item, WallpaperPresentation Presentation);
  private AppliedLook? _lastLook, _previousLook;
  private bool _recoveringLook;
  private (bool Copy, bool Paste, bool Return, AppliedLook? Target) _lookButtons;
  private (bool HasWallpaper, bool Enabled) _locateState;
  public bool HasCurrentWallpaper => _service.CurrentSelection is not null;
  public bool CanLocateCurrent => !_disposed && CanEditLibrary && !IsBatchEditing && HasCurrentWallpaper;
  public bool CanCopyLook => SelectedWallpaper is not null && CanEditLibrary && !_disposed;
  public bool CanPasteLook => CanCopyLook && _copiedLook is not null;
  internal bool HasCopiedLook => _copiedLook is not null;

  internal static WallpaperPresentation WithLook(WallpaperPresentation target, WallpaperPresentation source) =>
    source with { MediaMode = target.MediaMode, PlaybackSpeed = target.PlaybackSpeed, IsMuted = target.IsMuted,
      PauseWhenFullscreen = target.PauseWhenFullscreen, PauseOnBattery = target.PauseOnBattery };

  // Keep alignment, transparency and the playback clock fixed while comparing.
  internal static WallpaperPresentation OriginalColors(WallpaperPresentation value) =>
    WithLook(value, WallpaperPresentation.Default with {
      RevealPercent = value.RevealPercent, Fit = value.Fit, ZoomPercent = value.ZoomPercent,
      OffsetXPercent = value.OffsetXPercent, OffsetYPercent = value.OffsetYPercent,
      CropLeftPercent = value.CropLeftPercent, CropRightPercent = value.CropRightPercent,
      CropTopPercent = value.CropTopPercent, CropBottomPercent = value.CropBottomPercent
    });

  internal bool CopyLook(WallpaperCard card)
  {
    if (_disposed || !CanEditLibrary) return false;
    FinishSettingsEdit();
    if (_presentationHistories.TryGetValue(card.Key, out var history)) _copiedLook = history.Current;
    else _copiedLook = InitialParametersFor(card.Key);
    NotifyLookActions();
    return true;
  }

  internal bool PasteLook(WallpaperCard card)
  {
    if (_disposed || !CanEditLibrary || _copiedLook is not { } copied ||
        (!ReferenceEquals(card, SelectedWallpaper) && !Wallpapers.Contains(card))) return false;
    FinishSettingsEdit();
    SelectedWallpaper = card;
    if (CurrentSettingsHistory is null || !ReferenceEquals(card, SelectedWallpaper)) return false;
    DismissPlaylistChoice();
    SetDraft(WithLook(_draft, copied), notifyAll: true);
    return true;
  }

  private AppliedLook? CurrentLook() => _service.CurrentSelection is { } item ? new(item, _service.GetPresentation()) : null;

  private static bool SameLook(AppliedLook? a, AppliedLook? b) => a is not null && b is not null &&
    a.Presentation == b.Presentation && a.Item.Length == b.Item.Length && a.Item.LastWriteTime == b.Item.LastWriteTime &&
    string.Equals(a.Item.Path, b.Item.Path, StringComparison.OrdinalIgnoreCase);

  private void RememberLook(AppliedLook? before, WallpaperItem item, WallpaperPresentation presentation)
  {
    var applied = new AppliedLook(item, presentation);
    var prior = before ?? _lastLook;
    if (prior is not null && !SameLook(applied, prior)) _previousLook = prior;
    _lastLook = applied;
    NotifyLookActions();
  }

  // Store only two immutable descriptions in this manager session. If the
  // native host fell back after an async failure, never offer that failed item.
  private AppliedLook? ReturnTarget
  {
    get
    {
      if (_lastLook is null) return null;
      var current = CurrentLook();
      if (current is null) return _runtimeStatusError ? _previousLook : _lastLook;
      return SameLook(current, _previousLook) ? null : _previousLook;
    }
  }
  private void ReconcileFailedLook()
  {
    if (!_runtimeStatusError || IsApplying || _lastLook is null || _previousLook is null) return;
    if (SameLook(CurrentLook(), _previousLook))
    {
      _lastLook = _previousLook;
      _previousLook = null;
    }
  }
  public bool HasPreviousLook => ReturnTarget is not null;
  public string PreviousLookHint => ReturnTarget is { } target
    ? $"恢复「{target.Item.Name}」及当时的参数。切换成功后停止轮播，保留当前预览草稿。" : "当前没有可恢复的应用记录";
  public bool CanReturnToLook => !_disposed && !_stoppingGeneration && !_recoveringLook && !_playlistSwitching &&
    !IsApplying && CanEditLibrary && !IsBatchEditing && ReturnTarget is not null;
  private void NotifyLookActions()
  {
    // Sliders and the refresh timer also enter this method. Only update
    // the affected bindings when their availability or the destination changes.
    var old = _lookButtons;
    var state = _locateState;
    _locateState = (HasCurrentWallpaper, CanLocateCurrent);
    if (state.HasWallpaper != _locateState.HasWallpaper) Changed(nameof(HasCurrentWallpaper));
    if (state.Enabled != _locateState.Enabled) Changed(nameof(CanLocateCurrent));
    _lookButtons = (CanCopyLook, CanPasteLook, CanReturnToLook, ReturnTarget);
    if (old.Copy != _lookButtons.Copy) Changed(nameof(CanCopyLook));
    if (old.Paste != _lookButtons.Paste) Changed(nameof(CanPasteLook));
    if (old.Return != _lookButtons.Return) Changed(nameof(CanReturnToLook));
    if (!ReferenceEquals(old.Target, _lookButtons.Target))
    { Changed(nameof(HasPreviousLook)); Changed(nameof(PreviousLookHint)); }
  }

  internal async Task ReturnToPreviousLookAsync()
  {
    if (!CanReturnToLook || ReturnTarget is not { } target) return;
    NotifyManualWallpaperAction();
    _recoveringLook = true;
    BeginLibraryOperation();
    var operation = ++_playbackIntent;
    var version = _playlistSettingsVersion;
    NotifyLookActions();
    try
    {
      var items = await LoadGroupForPlaybackAsync(WallpaperLibraryState.AllGroupId, _lifetime.Token);
      if (_disposed || IsApplying || _playlistSwitching || _stoppingGeneration || _playbackIntent != operation ||
          !ReferenceEquals(target, ReturnTarget)) return;
      var identity = ManagerPlaybackHandoff.Identity(target.Item);
      var current = items.SingleOrDefault(item =>
        string.Equals(item.Path, target.Item.Path, StringComparison.OrdinalIgnoreCase) &&
        ManagerPlaybackHandoff.Identity(item) == identity);
      if (current is null || _playlistSettingsVersion != version)
      {
        SetMessage("上次的壁纸已变化或已移出壁纸库，请重新选择。当前播放保持不变。", true);
        return;
      }
      var prior = SuspendForManualApply();
      var result = await ApplySnapshotAsync(current, target.Presentation, _lifetime.Token, ApplySource.Return);
      if (result == ApplyResult.Succeeded)
      {
        StopPlaylist();
        if (!_disposed) SetMessage($"已恢复「{current.Name}」及当时的参数。预览草稿已保留。", false);
      }
      else ResumeAfterManualFailure(prior);
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    catch (Exception error) { if (!_disposed) ReportError(error); }
    finally { _recoveringLook = false; EndLibraryOperation(); if (!_disposed) NotifyLookActions(); }
  }
}
