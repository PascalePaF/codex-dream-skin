using System.Windows;

namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  // An applied profile, a remembered draft and the live preview can all differ.
  // Merge the requested field into each independently, even when autosave is off.
  private sealed record LibraryValues(WallpaperPresentation? Saved, WallpaperPresentation? Draft, WallpaperPresentation Preview);
  private sealed record LibraryChange(string Key, WallpaperThumbnailSource Source, LibraryValues Before, LibraryValues After);
  private sealed record LibraryPlaybackEdit(PlaylistPreview Before, PlaylistPreview After);
  private sealed record LibraryReview(string Action, LibraryChange[] Changes, int Count, bool RevealOnly, bool Undo = false,
    LibraryPlaybackEdit? Playback = null);
  private LibraryReview? _libraryReview, _lastLibraryEdit;
  private bool _wholeLibraryJob;
  public bool HasLibraryEditUndo => _lastLibraryEdit is not null;
  public string LibraryRevealText { get; set; } = WallpaperPresentation.Default.RevealPercent.ToString();

  // Use an independent scan of all resolvable library identities. Never change
  // the interactive query, its cancellation token, the selected card or the queue.
  private Task<LibraryListing> ReadWholeLibraryAsync(CancellationToken token) =>
    _library.ReadAsync(CloneSettings(), new("", WallpaperLibraryState.AllGroupId,
      LibraryKindFilter.All, LibraryOriginFilter.All, SortOrder, false), null, token);

  private LibraryValues LibraryValuesFor(string key)
  {
    lock (_presentationGate)
      return new(_presentations.GetValueOrDefault(key), _editorMemory.Drafts.GetValueOrDefault(key), PreviewFor(key));
  }

  private bool MatchesLibraryEdit(LibraryChange change) =>
    _presentationHistories.GetValueOrDefault(change.Key)?.IsEditing != true && LibraryValuesFor(change.Key) == change.Before;

  private static WallpaperPresentation MergeLibraryFields(WallpaperPresentation target, WallpaperPresentation source, bool revealOnly) =>
    revealOnly ? target with { RevealPercent = source.RevealPercent } : WallpaperColorPresets.WithColors(target, source);

  internal Task RequestLibraryRevealAsync()
  {
    if (int.TryParse(LibraryRevealText, out var percent) && percent is >= 0 and <= 100)
      return PrepareLibraryEditAsync(percent);
    SetMessage("请为全部壁纸输入 0 到 100 之间的整数。", true);
    return Task.CompletedTask;
  }

  internal Task RequestLibraryColorsAsync() => PrepareLibraryEditAsync(null);

  private async Task PrepareLibraryEditAsync(int? reveal)
  {
    if (_disposed || !CanEditLibrary || IsBatchEditing || IsColorSavePending || IsBatchColoring) return;
    using var job = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    BeginLibraryOperation();
    _wholeLibraryJob = true;
    _colorJob = job;
    _batchAction = reveal is null ? "全库自动调色" : $"全库统一透明度（透出 {reveal}%）";
    BatchColorTotal = BatchColorProgress = 0;
    Changed(nameof(BatchColorTotal)); Changed(nameof(BatchColorProgress)); Changed(nameof(BatchColorProgressLabel));
    Changed(nameof(IsBatchColoring));
    try
    {
      var listing = await ReadWholeLibraryAsync(job.Token);
      job.Token.ThrowIfCancellationRequested();
      BatchColorTotal = listing.Entries.Length;
      if (BatchColorTotal == 0) { SetMessage("壁纸库中没有可用的壁纸。"); return; }
      Changed(nameof(BatchColorTotal)); Changed(nameof(BatchColorProgressLabel));

      // Snapshot before any asynchronous analysis. A later manual edit wins.
      var targets = listing.Entries.Select(entry =>
      {
        var key = WallpaperLibraryState.KeyFor(entry.Item);
        return (Key: key, entry.Item.ProjectType, Source: LibraryThumbnails.Source(entry.Source, BatchColorTotal),
          Before: LibraryValuesFor(key));
      }).ToArray();
      var changes = new List<LibraryChange>(targets.Length);
      var unreadable = 0;
      foreach (var target in targets)
      {
        job.Token.ThrowIfCancellationRequested();
        var before = target.Before;
        try
        {
          // Reveal is independent of the thumbnail and needs no media decode.
          var after = reveal is int percent ? before.Preview with { RevealPercent = percent } :
            await AnalyzeColorsAsync(target.Source, before.Preview, job.Token);
          WallpaperPresentation Merge(WallpaperPresentation value) => MergeLibraryFields(value, after, reveal is not null);
          var saved = Merge(before.Saved ?? ForSource(target.ProjectType, DefaultPresentation));
          var draft = before.Draft is null ? null : Merge(before.Draft);
          var next = new LibraryValues(saved, draft == saved ? null : draft, after);
          if (next != before || (_playback?.Preview is { } start && StringComparer.OrdinalIgnoreCase.Equals(start.Key, target.Key)
              && Merge(start.Parameters) != start.Parameters))
            changes.Add(new(target.Key, target.Source, before, next));
        }
        catch (Exception error) when (WallpaperStill.Unavailable(error) || error is ArgumentException or InvalidOperationException ||
          (error is OperationCanceledException && !job.IsCancellationRequested)) { unreadable++; }
        BatchColorProgress++;
        if (reveal is null || BatchColorProgress == BatchColorTotal)
        { Changed(nameof(BatchColorProgress)); Changed(nameof(BatchColorProgressLabel)); }
      }
      job.Token.ThrowIfCancellationRequested();
      if (_disposed || !CanEditLibrary || IsBatchEditing) return;
      var valid = changes.Where(MatchesLibraryEdit).ToArray();
      var skipped = changes.Count - valid.Length;
      var summary = (unreadable == 0 ? "" : $"无法读取 {unreadable} 张。") +
        (skipped == 0 ? "" : $"跳过已修改的 {skipped} 张。");
      if (valid.Length == 0) { SetMessage(summary + "没有需要保存的更改。", unreadable + skipped > 0); return; }
      var warning = reveal switch
      {
        100 => "100% 将隐藏官方文字和按钮并让点击穿透，可用「恢复原样」找回。",
        0 => "0% 不显示壁纸。",
        _ => ""
      };
      ReviewLibraryEdit(new(_batchAction, valid, BatchColorTotal, RevealOnly: reveal is not null),
        $"全部壁纸共 {BatchColorTotal} 张，含筛选外和未勾选的壁纸。{summary}{warning}");
    }
    catch (OperationCanceledException) when (job.IsCancellationRequested)
    { if (!_disposed) SetMessage("已取消全库操作，原参数保持不变。"); }
    catch (Exception error) { ReportError(error); }
    finally
    {
      _wholeLibraryJob = false;
      _colorJob = null;
      EndLibraryOperation();
      Changed(nameof(IsBatchColoring));
    }
  }

  private void ReviewLibraryEdit(LibraryReview review, string detail)
  {
    _libraryReview = review;
    ColorSavePrompt = $"{review.Action} · 确认保存 {review.Changes.Length} 张？{detail}" +
      "当前画面保持不变。轮播切换时可读取新参数，重新应用壁纸或播放可立即生效。";
    Changed(nameof(ColorSavePrompt)); Changed(nameof(IsColorSavePending));
  }

  internal void RequestUndoLibraryEdit()
  {
    if (_disposed || !CanEditLibrary || IsBatchEditing || IsBatchColoring || IsColorSavePending ||
        _lastLibraryEdit is not { } previous) return;
    var reverse = previous.Changes.Select(change => change with { Before = change.After, After = change.Before })
      .Where(MatchesLibraryEdit).ToArray();
    if (reverse.Length == 0) { SetMessage("壁纸已再次编辑，无可撤销的更改。"); return; }
    var skipped = previous.Changes.Length - reverse.Length;
    ReviewLibraryEdit(previous with { Action = "撤销" + previous.Action, Changes = reverse, Undo = true },
      skipped == 0 ? "恢复上次全库操作前的参数。" : $"保留 {skipped} 张壁纸的后续调整。");
  }

  // A pending selection color preview may coexist with a library reveal edit.
  // Its own undo must preserve that reveal. A confirmed color replacement
  // supersedes the pending recipe and must not offer to save it a second time.
  private void ReconcileSelectedColors(LibraryReview review)
  {
    if (_lastColors.Count == 0) return;
    var changes = review.Changes.ToDictionary(change => change.Key, StringComparer.OrdinalIgnoreCase);
    for (var i = _lastColors.Count - 1; i >= 0; i--)
    {
      var edit = _lastColors[i];
      if (!changes.TryGetValue(edit.Key, out var change)) continue;
      if (!review.RevealOnly || change.Before.Preview != edit.After)
      { _lastColors.RemoveAt(i); continue; }
      _lastColors[i] = edit with
      {
        Before = edit.Before with { RevealPercent = change.After.Preview.RevealPercent },
        After = change.After.Preview
      };
    }
  }

  // Direct Apply pins the starting item's parameters for future laps. This
  // fourth copy may differ from all three editor values. Leave the visible
  // frame (including CurrentParameters for reconnects) and its timer alone.
  private LibraryPlaybackEdit? ReconcilePlaylistPreview(LibraryReview review)
  {
    if (_playback is not { Preview: { } start } session || review.Changes.FirstOrDefault(change =>
        StringComparer.OrdinalIgnoreCase.Equals(change.Key, start.Key)) is not { } edit) return null;

    var source = edit.After.Preview;
    if (review.Undo)
    {
      if (review.Playback is { } prior && ReferenceEquals(start, prior.After))
        source = prior.Before.Parameters;
      else if (MergeLibraryFields(start.Parameters, edit.Before.Preview, review.RevealOnly) != start.Parameters)
        return null; // A newer submission already replaced these fields.
    }
    var updated = start with { Parameters = MergeLibraryFields(start.Parameters, source, review.RevealOnly) };
    session.Preview = updated;
    return new(start, updated);
  }

  private async Task ConfirmLibraryEditAsync(LibraryReview review)
  {
    if (_disposed || _colorSaveCheck is not null) return;
    if (!CanCommitBatch) { SetMessage("请等当前操作结束后再保存。", true); return; }
    using var check = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    _colorSaveCheck = check;
    BeginLibraryOperation();
    try
    {
      var version = _playlistSettingsVersion;
      ColorSavePrompt = $"正在核对 {review.Changes.Length} 张壁纸，核对通过后保存。";
      Changed(nameof(ColorSavePrompt));
      var listing = await ReadWholeLibraryAsync(check.Token);
      if (_disposed || check.IsCancellationRequested || !ReferenceEquals(_libraryReview, review)) return;
      var sources = listing.Entries.ToDictionary(entry => WallpaperLibraryState.KeyFor(entry.Item),
        entry => entry.Source, StringComparer.OrdinalIgnoreCase);
      if (!CanCommitBatch || version != _playlistSettingsVersion || (!review.Undo && listing.Entries.Length != review.Count) ||
          review.Changes.Any(change => !sources.TryGetValue(change.Key, out var source) || !source.SameAs(change.Source)))
        throw new InvalidOperationException("壁纸库或播放状态已变化，本次未保存，请重新操作。");

      CommitBatchProfiles(profiles =>
      {
        foreach (var change in review.Changes)
        {
          if (!MatchesLibraryEdit(change))
            throw new InvalidOperationException("预览或已存参数已变化，本次未保存，请重新操作。");
          if (change.After.Saved is { } saved) profiles[change.Key] = saved;
          else profiles.Remove(change.Key);
        }
      });
      var dirty = false;
      foreach (var change in review.Changes)
      {
        if (change.Before.Draft == change.After.Draft) continue;
        if (change.After.Draft is { } draft) _editorMemory.Drafts[change.Key] = draft;
        else _editorMemory.Drafts.Remove(change.Key);
        dirty = true;
      }
      var playback = ReconcilePlaylistPreview(review);
      _lastLibraryEdit = review.Undo ? null : review with { Playback = playback };
      ReconcileSelectedColors(review);
      Changed(nameof(HasLibraryEditUndo));
      EditBatchPreviews(review.Changes.Select(change => new ColorEdit(change.Key, change.Source,
        change.Before.Preview, change.After.Preview)), undo: false, remember: false);
      if (dirty) EditorMemoryChanged();
      NotifyParameterState();
      SetMessage($"{review.Action}已保存，共 {review.Changes.Length} 张。当前画面保持不变。");
    }
    catch (OperationCanceledException) when (check.IsCancellationRequested) { }
    catch (Exception error) { ReportError(error); }
    finally
    {
      if (ReferenceEquals(_colorSaveCheck, check)) { _colorSaveCheck = null; CancelColorSave(); }
      EndLibraryOperation();
    }
  }
}

public partial class ManagerWindow
{
  private async void OnLibraryBatchAction(object sender, RoutedEventArgs args)
  {
    if (!CommitWallpaperEdits()) return;
    FinishSettingsGestures();
    if (sender == LibraryColorsButton) await _viewModel.RequestLibraryColorsAsync();
    else if (sender == LibraryRevealButton) await _viewModel.RequestLibraryRevealAsync();
    else if (sender == UndoLibraryEditButton) _viewModel.RequestUndoLibraryEdit();
  }
}
