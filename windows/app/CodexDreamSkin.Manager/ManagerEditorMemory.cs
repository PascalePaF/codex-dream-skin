namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private readonly WallpaperParameterFile _editorFile;
  private readonly EditorMemory _editorMemory;
  private readonly object _editorWriteGate = new();
  private Exception? _editorError;
  private CancellationTokenSource? _pendingEditorWrite;
  private long _editorRevision, _savedEditorRevision;
  private WallpaperPresentation DefaultPresentation => _editorMemory.CustomDefault ?? WallpaperPresentation.Default;
  // Workshop application projects expose only their static cover. A motion
  // default/preset from a video must not leave a disabled control on Motion.
  private static WallpaperPresentation ForSource(WorkshopProjectType? type, WallpaperPresentation value) =>
    type == WorkshopProjectType.Application && value.MediaMode == WallpaperMediaMode.Motion
      ? value with { MediaMode = WallpaperMediaMode.Still } : value;
  private WallpaperPresentation ForSourceKey(string key, WallpaperPresentation value)
  {
    if (value.MediaMode != WallpaperMediaMode.Motion) return value;
    var type = SelectedWallpaper is { } card && StringComparer.OrdinalIgnoreCase.Equals(card.Key, key)
      ? card.Item.ProjectType : WorkshopReference(key)?.ProjectType;
    return ForSource(type, value);
  }
  private WallpaperPresentation SavedParametersFor(string key)
  {
    lock (_presentationGate) return ForSourceKey(key, _presentations.GetValueOrDefault(key, DefaultPresentation));
  }
  private WallpaperPresentation InitialParametersFor(string key) =>
    _editorMemory.Drafts.TryGetValue(key, out var draft) ? ForSourceKey(key, draft) : SavedParametersFor(key);

  // Selection/locate/thumbnail refresh never imply an edit. Remember the value
  // at edit time, even if a slower Apply of a different value is still running.
  private void RememberEditedParameters()
  {
    if (_presentationKey is { } key && SaveParametersOnApply && UpdateDraftRecord(key, _draft)) EditorMemoryChanged();
  }
  // Stage multiple card edits before scheduling a single editor-file write.
  private bool UpdateDraftRecord(string key, WallpaperPresentation value)
  {
    if (value == SavedParametersFor(key) && !IsApplying && !_playlistSwitching)
      return _editorMemory.Drafts.Remove(key);
    _editorMemory.Drafts[key] = value;
    return true;
  }
  private void CompleteParameterSave(string key, WallpaperPresentation submitted)
  {
    if (_editorMemory.Drafts.TryGetValue(key, out var remembered) &&
        (remembered == submitted || (_presentationHistories.TryGetValue(key, out var history) && history.Current == submitted)))
    {
      _editorMemory.Drafts.Remove(key);
      EditorMemoryChanged();
    }
    NotifyParameterState();
  }

  private void EditorMemoryChanged()
  {
    if (_disposed) return;
    var revision = ++_editorRevision;
    CancelPendingEditorWrite();
    _pendingEditorWrite = new();
    // Production captures on the dispatcher after the drag has settled.
    // Headless callers have no dispatcher, so copy on the caller's thread.
    _ = SaveEditorAfterDelayAsync(revision, _pendingEditorWrite.Token, SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext ? null : _editorMemory.Capture());
    NotifyParameterState();
  }
  private void CancelPendingEditorWrite()
  {
    _pendingEditorWrite?.Cancel();
    _pendingEditorWrite?.Dispose();
    _pendingEditorWrite = null;
  }
  private async Task SaveEditorAfterDelayAsync(long revision, CancellationToken token, EditorMemory.Snapshot? snapshot)
  {
    try
    {
      await Task.Delay(400, token);
      if (_disposed || token.IsCancellationRequested || revision != _editorRevision) return;
      snapshot ??= _editorMemory.Capture();
      var error = await Task.Run(() => WriteEditorSnapshot(revision, snapshot), token);
      if (_disposed || token.IsCancellationRequested || revision != _editorRevision) return;
      _editorError = error;
      NotifyParameterState();
      if (error is not null) ReportError(error);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
  }
  private Exception? WriteEditorSnapshot(long revision, EditorMemory.Snapshot snapshot)
  {
    lock (_editorWriteGate)
    {
      if (revision <= _savedEditorRevision || revision < Volatile.Read(ref _editorRevision)) return null;
      try
      {
        _editorFile.Save(crops => EditorMemory.Encode(snapshot, crops));
        Volatile.Write(ref _savedEditorRevision, revision);
        return null;
      }
      catch (Exception error) { return error; }
    }
  }
  private Exception? FlushEditorMemory()
  {
    CancelPendingEditorWrite();
    if (_editorRevision == 0) return null;
    _editorError = WriteEditorSnapshot(_editorRevision, _editorMemory.Capture());
    NotifyParameterState();
    return _editorError;
  }

  public bool CanEditParameters => !_disposed && !IsUpdateReserved && !IsCacheBusy && _presentationKey is not null;
  public bool CanRestoreParameters => CanEditParameters && _presentationKey is { } key && _draft != SavedParametersFor(key);
  public bool HasCustomDefault => _editorMemory.CustomDefault is not null;
  public IReadOnlyList<string> ParameterPresetNames =>
    _editorMemory.Presets.Keys.OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray();
  public bool ParameterSaveFailed => _editorError is not null || _presentationLoadError is not null ||
    _savedPresentationRevision < _presentationRevision;
  public string ParameterSaveStatus
  {
    get
    {
      if (ParameterSaveFailed) return "未能保存";
      if (_presentationKey is not { } key) return "未选壁纸";
      if (!SaveParametersOnApply) return "自动保存已关";
      if (Volatile.Read(ref _savedEditorRevision) < _editorRevision) return "正在保存…";
      if (_draft != InitialParametersFor(key)) return "仅预览";
      if (CanRestoreParameters) return "草稿已存 · 待应用";
      if (PreviewMatchesPlayback()) return "已应用 · 已保存";
      lock (_presentationGate) return _presentations.ContainsKey(key) ? "参数已保存" : "默认参数";
    }
  }
  public string ParameterSaveHint => _editorError?.Message ?? _presentationLoadError?.Message ??
    (ParameterSaveFailed ? "上次写入未完成，退出时会重试。"
    : !SaveParametersOnApply ? "本次调整仅保留到退出。可在设置中开启自动保存。"
    : CanRestoreParameters ? "再次打开时保留调整。点击应用才改变播放，点还原取回上次应用的参数。"
    : "每张壁纸独立记忆参数。没有应用记录时使用默认参数。");
  private bool _lastParameterMatch;
  private bool PreviewMatchesPlayback() => SameItem(SelectedWallpaper?.Item, _service.CurrentSelection) && _service.GetPresentation() == _draft;
  private void RefreshParameterMatch()
  {
    if (_lastParameterMatch == PreviewMatchesPlayback()) return;
    _lastParameterMatch = !_lastParameterMatch;
    Changed(nameof(ParameterSaveStatus));
  }
  private void NotifyParameterState()
  {
    _lastParameterMatch = PreviewMatchesPlayback();
    Changed(nameof(ParameterSaveStatus)); Changed(nameof(ParameterSaveHint)); Changed(nameof(ParameterSaveFailed));
    Changed(nameof(CanEditParameters)); Changed(nameof(CanRestoreParameters));
  }

  private void LoadIntoPreview(WallpaperPresentation parameters)
  {
    if (!CanEditParameters) return;
    DismissPlaylistChoice();
    FinishSettingsEdit();
    SetDraft(parameters, notifyAll: true);
  }
  public void RestoreParameters()
  {
    if (CanRestoreParameters && _presentationKey is { } key) LoadIntoPreview(SavedParametersFor(key));
  }
  public void UseDefaultParameters() => LoadIntoPreview(DefaultPresentation);
  public void UseParameterPreset(string name)
  {
    if (_editorMemory.Presets.TryGetValue(name, out var preset)) LoadIntoPreview(preset);
  }

  // Only confirm explicit library changes once they are durable. A failed
  // write leaves unsaved slider edits available for retry, never a ghost preset.
  private bool SaveEditorCommand(Action rollback)
  {
    ++_editorRevision;
    if (FlushEditorMemory() is not { } error) return true;
    rollback();
    ReportError(error);
    return false;
  }
  public bool SaveParameterPreset(string name, bool overwrite)
  {
    if (!CanEditParameters) return false;
    name = name.Trim();
    if (!EditorMemory.ValidName(name)) { SetMessage("请填写 1–32 个字符的预设名称。", true); return false; }
    var presets = _editorMemory.Presets;
    var exists = presets.TryGetValue(name, out var old);
    if (exists != overwrite) { SetMessage(exists ? "名称已存在，请确认覆盖。" : "预设已不存在。", true); return false; }
    if (!exists && presets.Count >= EditorMemory.MaxPresets)
    { SetMessage($"最多保留 {EditorMemory.MaxPresets} 个预设。", true); return false; }
    presets[name] = _draft;
    if (!SaveEditorCommand(() => { if (old is null) presets.Remove(name); else presets[name] = old; })) return false;
    Changed(nameof(ParameterPresetNames));
    SetMessage($"已保存预设「{name}」。", false);
    return true;
  }
  public void DeleteParameterPreset(string name)
  {
    if (!CanEditParameters || !_editorMemory.Presets.Remove(name, out var previous)) return;
    if (!SaveEditorCommand(() => _editorMemory.Presets[name] = previous)) return;
    Changed(nameof(ParameterPresetNames));
    SetMessage($"已删除预设「{name}」。", false);
  }
  public void SetDefaultParameters() => ChangeDefault(_draft);
  public void ResetDefaultParameters() => ChangeDefault(null);
  private void ChangeDefault(WallpaperPresentation? value)
  {
    if (!CanEditParameters || value == _editorMemory.CustomDefault) return;
    var before = _editorMemory.CustomDefault;
    var oldDefault = DefaultPresentation;
    _editorMemory.CustomDefault = value;
    if (!SaveEditorCommand(() => _editorMemory.CustomDefault = before)) return;
    // Previously visited but untouched cards should follow the new default.
    // Never discard an edit, a committed profile, or a live undo chain.
    foreach (var (key, history) in _presentationHistories.ToArray())
    {
      if (history.Current != ForSourceKey(key, oldDefault) || history.IsEditing || history.CanUndo || history.CanRedo ||
          _editorMemory.Drafts.ContainsKey(key)) continue;
      lock (_presentationGate) if (_presentations.ContainsKey(key)) continue;
      if (string.Equals(_presentationKey, key, StringComparison.OrdinalIgnoreCase))
      {
        _draft = ForSourceKey(key, DefaultPresentation);
        _presentationHistories[key] = new WallpaperEditHistory(_draft, UndoHistoryLimit);
        NotifyPresentationProperties(); DraftChanged(); NotifySettingsHistory();
      }
      else _presentationHistories.Remove(key);
    }
    Changed(nameof(HasCustomDefault)); NotifyParameterState();
    SetMessage(value is null ? "已恢复出厂默认参数。" : "未单独调整的壁纸将使用这套默认参数。", false);
  }
}
