using System.Windows;

namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private sealed record ColorEdit(string Key, WallpaperThumbnailSource Source, WallpaperPresentation Before, WallpaperPresentation After);
  private sealed record ColorSave(ColorEdit Edit, WallpaperPresentation? Previous, WallpaperPresentation Next);
  private CancellationTokenSource? _colorJob;
  private readonly List<ColorEdit> _lastColors = [];
  private ColorSave[]? _colorSave;
  private CancellationTokenSource? _colorSaveCheck;
  public bool IsBatchColoring => _colorJob is not null;
  public bool HasBatchColors => _lastColors.Count > 0;
  public bool HasBatchColorUndo => _lastColors.Any(edit => edit.Before != edit.After);
  public bool IsColorSavePending => _colorSave is not null || _libraryReview is not null;
  public string ColorSavePrompt { get; private set; } = "";
  public int BatchColorTotal { get; private set; }
  public int BatchColorProgress { get; private set; }
  private string _batchAction = "自动调色";
  public string BatchColorProgressLabel => BatchColorTotal == 0 ? "正在读取全部壁纸…" :
    $"{_batchAction}  {BatchColorProgress} / {BatchColorTotal}";

  private WallpaperPresentation PreviewFor(string key) =>
    _presentationHistories.TryGetValue(key, out var history) ? history.Current : InitialParametersFor(key);

  internal void CancelBatchColor() => _colorJob?.Cancel();

  private async Task<WallpaperPresentation> AnalyzeColorsAsync(WallpaperThumbnailSource source,
    WallpaperPresentation before, CancellationToken token)
  {
    var image = await _thumbnailCache.GetAsync(source, token);
    return await Task.Run(() =>
    {
      if (!source.MatchesFile()) throw new IOException("壁纸预览已变化。");
      return WallpaperColorPresets.Build(before, WallpaperColorPreset.Auto, image);
    }, token);
  }

  internal async Task BatchAutoColorAsync()
  {
    if (_disposed || !CanEditLibrary || !HasBatchSelection || IsBatchColoring || IsColorSavePending) return;
    var targets = BatchSelection().Select(card => (card.Key, card.ThumbnailSource, Before: PreviewFor(card.Key))).ToArray();
    if (targets.Length == 0) return;
    using var job = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    var remember = SaveParametersOnApply;
    BeginLibraryOperation();
    _colorJob = job;
    _batchAction = "自动调色";
    BatchColorTotal = targets.Length;
    BatchColorProgress = 0;
    Changed(nameof(BatchColorTotal)); Changed(nameof(BatchColorProgress)); Changed(nameof(BatchColorProgressLabel));
    Changed(nameof(IsBatchColoring));
    try
    {
      // A viewport can release thumbnails as the user scrolls. Use the bounded
      // cache directly, keeping just one decoded frame in flight across pages.
      var results = new List<ColorEdit>(targets.Length);
      var unreadable = 0;
      foreach (var target in targets)
      {
        job.Token.ThrowIfCancellationRequested();
        try
        {
          var after = await AnalyzeColorsAsync(target.ThumbnailSource, target.Before, job.Token);
          results.Add(new(target.Key, target.ThumbnailSource, target.Before, after));
        }
        catch (Exception error) when (WallpaperStill.Unavailable(error) || error is ArgumentException or InvalidOperationException ||
          (error is OperationCanceledException && !job.IsCancellationRequested)) { unreadable++; }
        job.Token.ThrowIfCancellationRequested();
        BatchColorProgress++;
        Changed(nameof(BatchColorProgress)); Changed(nameof(BatchColorProgressLabel));
      }

      // Stage until completion. Cancel, filter/group changes and exit therefore
      // cannot leave a half-edited library or overwrite a later manual change.
      job.Token.ThrowIfCancellationRequested();
      if (_disposed || !CanEditLibrary || !HasBatchSelection) return;
      var available = BatchSelection().ToDictionary(card => card.Key, StringComparer.OrdinalIgnoreCase);
      var valid = results.Where(edit => available.TryGetValue(edit.Key, out var card) &&
        card.ThumbnailSource.SameAs(edit.Source) && PreviewFor(edit.Key) == edit.Before &&
        _presentationHistories.GetValueOrDefault(edit.Key)?.IsEditing != true).ToArray();
      var skipped = results.Count - valid.Length;
      if (valid.Length > 0)
      {
        _lastColors.Clear();
        _lastColors.AddRange(valid);
        EditBatchPreviews(valid, undo: false, remember && SaveParametersOnApply);
      }
      var summary = $"已为 {valid.Length} 张壁纸生成调色预览";
      if (unreadable > 0) summary += $"，无法读取 {unreadable} 张";
      if (skipped > 0) summary += $"，跳过已变更的 {skipped} 张";
      SetMessage(summary + (valid.Length > 0 ? "。保存调色结果后可用于轮播。" : "。"), unreadable > 0 || skipped > 0);
    }
    catch (OperationCanceledException) when (job.IsCancellationRequested)
    { if (!_disposed) SetMessage("已取消自动调色，原参数保持不变。"); }
    catch (Exception error) { ReportError(error); }
    finally
    {
      _colorJob = null;
      EndLibraryOperation();
      Changed(nameof(IsBatchColoring));
    }
  }

  private void EditBatchPreviews(IEnumerable<ColorEdit> edits, bool undo, bool remember)
  {
    var changedCurrent = false;
    var changedFile = false;
    foreach (var edit in edits)
    {
      if (!_presentationHistories.TryGetValue(edit.Key, out var history))
        _presentationHistories[edit.Key] = history = new WallpaperEditHistory(edit.Before, UndoHistoryLimit);
      var value = undo ? edit.Before : edit.After;
      if (!history.Set(value)) continue;
      if (remember) changedFile |= UpdateDraftRecord(edit.Key, value);
      if (ReferenceEquals(history, CurrentSettingsHistory)) { _draft = value; changedCurrent = true; }
    }
    if (changedFile) EditorMemoryChanged();
    if (changedCurrent) { NotifyPresentationProperties(); DraftChanged(); NotifySettingsHistory(); }
    Changed(nameof(HasBatchColors)); Changed(nameof(HasBatchColorUndo));
  }

  private bool StillMatches(ColorEdit edit) =>
    _presentationHistories.TryGetValue(edit.Key, out var history) && !history.IsEditing && history.Current == edit.After;

  internal void UndoBatchColors()
  {
    if (_disposed || !CanEditLibrary || IsBatchEditing || IsBatchColoring || IsColorSavePending || !HasBatchColorUndo) return;
    var changes = _lastColors.Where(edit => edit.Before != edit.After).ToArray();
    var eligible = changes.Where(StillMatches).ToArray();
    _lastColors.Clear();
    EditBatchPreviews(eligible, undo: true, SaveParametersOnApply);
    var skipped = changes.Length - eligible.Length;
    SetMessage($"已撤销 {eligible.Length} 张壁纸的调色" + (skipped > 0 ? $"，保留 {skipped} 张后续调整。" : "。"));
  }

  private ColorSave[] PendingColorChanges()
  {
    var available = BatchSelection().ToDictionary(card => card.Key, StringComparer.OrdinalIgnoreCase);
    var changes = new List<ColorSave>();
    lock (_presentationGate)
    {
      foreach (var edit in _lastColors)
      {
        if (!available.TryGetValue(edit.Key, out var card) || !card.ThumbnailSource.SameAs(edit.Source) || !StillMatches(edit)) continue;
        var saved = _presentations.GetValueOrDefault(edit.Key);
        var next = ForSource(card.Item.ProjectType, WallpaperColorPresets.WithColors(saved ?? DefaultPresentation, edit.After));
        if (saved != next) changes.Add(new(edit, saved, next));
      }
    }
    return changes.ToArray();
  }

  internal void RequestColorSave()
  {
    if (_disposed || !CanEditLibrary || !HasBatchSelection || IsBatchColoring || IsColorSavePending) return;
    var changes = PendingColorChanges();
    if (changes.Length == 0) { SetMessage("没有可保存的调色更改。请勾选这批调色后未再修改的壁纸。"); return; }
    var existing = changes.Count(item => item.Previous is not null);
    var skip = _lastColors.Count - changes.Length;
    _colorSave = changes;
    ColorSavePrompt = $"保存 {changes.Length} 张壁纸的调色？其中 {existing} 张会更新已存参数。" +
      (skip > 0 ? $"本批另有 {skip} 张保持不变。" : "") + "仅更新颜色，不切换当前画面。重新应用轮播可使用新颜色。";
    Changed(nameof(ColorSavePrompt)); Changed(nameof(IsColorSavePending));
  }

  internal void CancelColorSave()
  {
    if (!IsColorSavePending) return;
    _colorSaveCheck?.Cancel();
    _colorSaveCheck = null;
    _colorSave = null;
    _libraryReview = null;
    Changed(nameof(IsColorSavePending));
  }

  private bool CanCommitBatch => CanEditLibrary && !IsBatchEditing && !IsApplying &&
    _requestedPlayback is null && !_playlistSwitching && !IsBatchColoring;

  private bool CanCommitColors => CanCommitBatch && HasBatchSelection;

  // Publish exactly the reviewed changes in one guarded file replace. A
  // conflict or an occupied file leaves the drafts and undo records intact.
  private void CommitBatchProfiles(Action<Dictionary<string, WallpaperPresentation>> update)
  {
    lock (_presentationStorageGate)
    lock (_presentationGate)
    {
      if (_presentationLoadError is not null || _savedPresentationRevision != _presentationRevision)
        throw new IOException("已有壁纸参数读写异常，未覆盖原文件。");
      var profiles = new Dictionary<string, WallpaperPresentation>(_presentations, StringComparer.OrdinalIgnoreCase);
      update(profiles);
      _presentationStore.Save(profiles);
      _presentations = profiles;
      _savedPresentationRevision = ++_presentationRevision;
    }
  }

  internal async Task ConfirmColorSaveAsync()
  {
    if (_libraryReview is { } review) { await ConfirmLibraryEditAsync(review); return; }
    if (_disposed || _colorSave is not { } changes || _colorSaveCheck is not null) return;
    if (!CanCommitColors)
    { CancelColorSave(); SetMessage("请等当前操作结束后再保存调色结果。", true); return; }
    using var check = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    _colorSaveCheck = check;
    BeginLibraryOperation();
    try
    {
      // A file can change after analysis without a library refresh. Check the
      // reviewed files off the UI thread, then recheck the edit on the dispatcher.
      ColorSavePrompt = $"正在核对 {changes.Length} 张壁纸的文件，核对通过后保存。";
      Changed(nameof(ColorSavePrompt));
      var sourcesMatch = await Task.Run(() =>
      {
        foreach (var change in changes)
        {
          check.Token.ThrowIfCancellationRequested();
          if (!change.Edit.Source.MatchesFile()) return false;
        }
        return true;
      }, check.Token);
      if (_disposed || check.IsCancellationRequested || !ReferenceEquals(_colorSave, changes)) return;
      if (!CanCommitColors) throw new InvalidOperationException("请等当前操作结束后再保存调色结果。");
      if (!sourcesMatch) throw new IOException("壁纸文件已更改或无法读取。本批调色未保存，请刷新壁纸库后重新调色。");

      CommitBatchProfiles(profiles =>
      {
        if (!changes.SequenceEqual(PendingColorChanges()))
          throw new InvalidOperationException("预览或已存参数已变化，请重新确认保存。");
        foreach (var change in changes) profiles[change.Edit.Key] = change.Next;
      });

      // A saved color should also appear after reopening a local draft. Keep
      // its previously remembered framing and playback edits, even on opt-out.
      var dirty = false;
      foreach (var change in changes)
      {
        var key = change.Edit.Key;
        if (_editorMemory.Drafts.TryGetValue(key, out var remembered))
          dirty |= UpdateDraftRecord(key, WallpaperColorPresets.WithColors(remembered, change.Next));
      }
      var savedKeys = changes.Select(change => change.Edit.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
      _lastColors.RemoveAll(edit => savedKeys.Contains(edit.Key));
      Changed(nameof(HasBatchColors)); Changed(nameof(HasBatchColorUndo));
      if (dirty) EditorMemoryChanged();
      NotifyParameterState();
      SetMessage($"已保存 {changes.Length} 张壁纸的调色，当前画面保持不变。");
    }
    catch (OperationCanceledException) when (check.IsCancellationRequested) { }
    catch (Exception error) { ReportError(error); }
    finally
    {
      if (ReferenceEquals(_colorSaveCheck, check))
      {
        _colorSaveCheck = null;
        CancelColorSave();
      }
      EndLibraryOperation();
    }
  }
}

public partial class ManagerWindow
{
  private async void OnBatchAutoColor(object sender, RoutedEventArgs args)
  {
    if (!CommitWallpaperEdits()) return;
    FinishSettingsGestures();
    await _viewModel.BatchAutoColorAsync();
  }
  private void OnCancelBatchColor(object sender, RoutedEventArgs args) => _viewModel.CancelBatchColor();
  private void OnUndoBatchColors(object sender, RoutedEventArgs args)
  { if (CommitWallpaperEdits()) _viewModel.UndoBatchColors(); }
  private void OnRequestColorSave(object sender, RoutedEventArgs args)
  { if (CommitWallpaperEdits()) _viewModel.RequestColorSave(); }
  private void OnCancelColorSave(object sender, RoutedEventArgs args) => _viewModel.CancelColorSave();
  private async void OnConfirmColorSave(object sender, RoutedEventArgs args)
  { if (CommitWallpaperEdits()) await _viewModel.ConfirmColorSaveAsync(); }
}
