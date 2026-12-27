namespace CodexDreamSkin.Manager;

internal sealed partial class DreamSkinService
{
  internal Task ApplyReadyWorkshopAsync(WallpaperItem item, WallpaperKind kind, CancellationToken token) =>
    ApplySelectionCoreAsync(item, GetPresentation(), token, null, false, kind);

  // A completion receipt must never open Workshop, rerender, or select a
  // different wallpaper. Revalidate the exact file even after a long pause.
  private Task<WallpaperItem> ReadReadyWorkshopMediaAsync(WallpaperItem item, WallpaperKind kind, CancellationToken token) =>
    TrackPreparation(cancellation => Task.Run(() =>
    {
      var reference = item.WallpaperEngineReference ?? throw new InvalidDataException("缺少工坊记录。");
      if (kind == WallpaperKind.Video)
        return AsLocalMovie(WorkshopMediaFiles.ReadVideo(_nativeDataRoot, WallpaperKind.Scene, reference, cancellation), item.Name);
      var scene = RenderedSceneFiles.Read(reference, cancellation);
      if (WallpaperStill.Blank(scene, cancellation)) throw new InvalidDataException("场景图片为空白。");
      return RenderedSceneFiles.AsWallpaper(scene, item.Name, reference);
    }, cancellation), token);
}

internal sealed partial class ManagerViewModel
{
  private string? _pendingWorkshopUpgrade;
  private Task _qualityWork = Task.CompletedTask;

  public bool AllowTemporarySceneCover
  {
    get => _settings.AllowTemporarySceneCover;
    set
    {
      if (value == AllowTemporarySceneCover) return;
      ChangeSettings(settings => settings.AllowTemporarySceneCover = value, nameof(AllowTemporarySceneCover));
      _service.AllowTemporarySceneCover = _settings.AllowTemporarySceneCover;
      Changed(nameof(MediaModeHint));
    }
  }

  private void NoteWorkshopMediaAvailable(string key)
  {
    if (_service.CurrentSelection is { } showing && StringComparer.OrdinalIgnoreCase.Equals(key, showing.Path))
      _pendingWorkshopUpgrade = key;
  }

  // No catalog search on ordinary status ticks. Keep the receipt while
  // suspended, then recheck membership and the committed mode, never the draft.
  internal Task TryUpgradeWorkshopAsync()
  {
    if (_pendingWorkshopUpgrade is not { } key || !_qualityWork.IsCompleted || _disposed || _stoppingGeneration ||
        _resumingUpdate || _playlistSwitching || _requestedPlayback is not null || !_playlistWork.IsCompleted ||
        PlaylistHoldReason() is not null) return _qualityWork;
    _pendingWorkshopUpgrade = null;
    if (_service.ActiveSelection is not { } active || !_service.ShowingWorkshopStill ||
        !StringComparer.OrdinalIgnoreCase.Equals(key, active.Path) || _service.CurrentVideoFailure is not null ||
        _service.PlaybackRollbackError is not null || WorkshopReference(key) is not { } fresh) return Task.CompletedTask;
    var mode = _service.GetPresentation().MediaMode;
    var movie = mode == WallpaperMediaMode.Auto &&
      (active.Kind == WallpaperKind.Scene || active.ProjectType == WorkshopProjectType.Web) &&
      WorkshopMediaFiles.HasVideo(fresh) &&
      !StringComparer.OrdinalIgnoreCase.Equals(active.WallpaperEngineReference?.RenderedVideoSha256, fresh.RenderedVideoSha256);
    var image = mode != WallpaperMediaMode.Motion && active.Kind == WallpaperKind.Scene &&
      _service.UsesTemporaryCover && RenderedSceneFiles.HasReference(fresh);
    if (!movie && !image) return Task.CompletedTask;
    return _qualityWork = UpgradeWorkshopAsync(active with { WallpaperEngineReference = fresh }, movie, image);
  }

  private async Task UpgradeWorkshopAsync(WallpaperItem target, bool movie, bool image)
  {
    // Deliberately bypass manual Apply/playlist navigation. Keep the current
    // item, deadline, shuffle bag, undo history and any unsaved editor values.
    IsApplying = true;
    var generation = _service.PaletteGeneration;
    var token = _lifetime.Token;
    try
    {
      try { await _service.ApplyReadyWorkshopAsync(target, movie ? WallpaperKind.Video : WallpaperKind.Image, token); }
      catch (Exception error) when (movie && image && error is not OperationCanceledException &&
        !token.IsCancellationRequested && _service.PaletteGeneration == generation && _service.ActiveSelection is not null)
      {
        await _service.ApplyReadyWorkshopAsync(target, WallpaperKind.Image, token);
        if (!_disposed) SetMessage("视频暂不可用，已切换到同一壁纸的完整静态图。" + error.Message, true);
      }
      if (!_disposed)
      {
        if (ApplyState == WallpaperApplyState.Succeeded)
          ApplyStatusText = _service.ShowingWorkshopStill ? "已更新 · 完整静态图" : "已更新 · 动态视频";
        Changed(nameof(MediaModeHint));
      }
    }
    catch (OperationCanceledException) { }
    catch (Exception error) { if (!_disposed) SetMessage("高清素材切换失败，已保留当前画面。" + error.Message, true); }
    finally
    {
      IsApplying = false;
      if (!_disposed) RefreshStatus();
    }
  }
}
