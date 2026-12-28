using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace CodexDreamSkin.Manager;

internal sealed class LibraryCardCollection : ObservableCollection<WallpaperCard>
{
  // WPF collection views support a single Reset, not multi-item Add/Remove.
  // The new list is complete before observers see it, with no transient empty state.
  internal void ReplaceAll(IReadOnlyList<WallpaperCard> next)
  {
    CheckReentrancy();
    var previousCount = Count;
    Items.Clear();
    foreach (var card in next) Items.Add(card);
    if (previousCount != Count) OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
    OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
    OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
  }
}

internal sealed partial class ManagerViewModel
{
  // The logical result set is shared by filtering, selection and range operations.
  // Only this page creates WPF containers. Decoded images have a smaller viewport budget.
  internal const int LibraryPageSize = 160;
  private bool _libraryScopePending;
  public LibraryCardCollection LibraryPageCards { get; } = new();
  public int CurrentLibraryPage { get; private set; } = 1;
  public int LibraryPageCount => Math.Max(1, (Wallpapers.Count + LibraryPageSize - 1) / LibraryPageSize);
  public bool HasLibraryPages => LibraryPageCount > 1;
  public bool CanGoBackPage => CurrentLibraryPage > 1;
  public bool CanGoForwardPage => CurrentLibraryPage < LibraryPageCount;
  public bool CanSelectLibraryItems => !_libraryScopePending;
  internal int LibraryScopeVersion { get; private set; }

  internal async Task<WallpaperCard?> LocateCurrentWallpaperAsync()
  {
    if (!CanLocateCurrent || _service.CurrentSelection is not { } active) return null;
    // Resolve by the original library key, never the title or a generated playback proxy.
    var key = WallpaperLibraryState.KeyFor(active);
    WallpaperCard? FindCard() => Wallpapers.FirstOrDefault(card => StringComparer.OrdinalIgnoreCase.Equals(card.Key, key));
    if (!CanSelectLibraryItems && !await ReloadLibraryAsync()) return null;
    var card = FindCard();
    if (card is null)
    {
      if (!await LoadLibraryScopeAsync(reportErrors: true, locate: active)) return null;
      card = FindCard();
    }
    if (card is null || !CanLocateCurrent || IsSettingsPage || !SameItem(active, _service.CurrentSelection)) return null;

    MoveLibraryPage(Wallpapers.IndexOf(card) / LibraryPageSize + 1);
    SelectedWallpaper = card;
    var applied = _service.GetPresentation();
    if (applied != _draft)
    {
      FinishSettingsEdit();
      SetDraft(applied, notifyAll: true, remember: false);
      SetMessage("已预览当前应用的参数，按 Ctrl+Z 可找回刚才的调整。");
    }
    return card;
  }

  // A complete listing can supply both views. Waiting is limited to the same
  // group and only to the editor. Playback itself always verifies fresh media.
  // SyncPlaylistWithLibrary cancels the editor request on success. A failed
  // or filtered grid read releases the waiter to run its own complete scan.
  private TaskCompletionSource? _completeGroupPending;
  private Task WaitForLibraryGroupAsync(string groupId, CancellationToken token) =>
    _completeGroupPending is { } pending && CurrentScope is { CompleteGroup: true } scope && scope.Group == groupId
      ? pending.Task.WaitAsync(token) : Task.CompletedTask;

  private void FinishLibraryScope()
  {
    var pending = _completeGroupPending;
    _completeGroupPending = null;
    pending?.TrySetResult();
  }

  private void BeginLibraryScope(LibraryScope? destination = null)
  {
    // Between typing a new query and receiving its results the previous cards
    // are still visible. Never let batch actions affect that previous scope.
    if (_initialized && (destination ?? CurrentScope).CompleteGroup)
      _completeGroupPending ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
    _libraryScopePending = true;
    ClearBatchSelection();
    Changed(nameof(CanSelectLibraryItems));
    NotifyPlaylistAvailability();
    Changed(nameof(HasBatchMoveTargets));
  }

  internal void MoveLibraryPage(int page)
  {
    if (_disposed || !CanSelectLibraryItems || page == CurrentLibraryPage || page < 1 || page > LibraryPageCount) return;
    CurrentLibraryPage = page;
    RefreshLibraryPage();
    WarmLibraryThumbnails(_lifetime.Token);
  }

  private void RefreshLibraryPage(bool switchGroup = false)
  {
    var reset = _libraryScopePending;
    CurrentLibraryPage = reset ? 1 : Math.Min(CurrentLibraryPage, LibraryPageCount);
    var page = Wallpapers.Skip((CurrentLibraryPage - 1) * LibraryPageSize).Take(LibraryPageSize).ToArray();
    var retained = page.ToHashSet();
    var leaving = LibraryPageCards.Where(card => !retained.Contains(card)).ToArray();
    var common = LibraryPageCards.Count - leaving.Length;
    var largest = Math.Max(page.Length, LibraryPageCards.Count);
    // Going between All and a handful of favorites may share one tile yet
    // retire nearly a full page. Keep incremental updates for similar groups
    // and all single-file edits so their surviving containers stay intact.
    SynchronizeCards(LibraryPageCards, page, switchGroup && largest > 16 && common * 4 < largest);
    // Detach the old tiles before dropping their pixels. Otherwise a group
    // switch also rebinds every outgoing image to null on its way out.
    foreach (var card in leaving)
      if (!ReferenceEquals(card, SelectedWallpaper)) card.Thumbnail = null;
    foreach (var card in page) card.IsSelected = card.Key.Equals(SelectedWallpaper?.Key, StringComparison.OrdinalIgnoreCase);
    if (reset)
    {
      _libraryScopePending = false;
      LibraryScopeVersion++;
      Changed(nameof(LibraryScopeVersion));
      Changed(nameof(CanSelectLibraryItems));
      NotifyPlaylistAvailability();
    }
    Changed(nameof(CurrentLibraryPage)); Changed(nameof(LibraryPageCount));
    Changed(nameof(HasLibraryPages)); Changed(nameof(CanGoBackPage)); Changed(nameof(CanGoForwardPage));
    Changed(nameof(BatchSelectionLabel)); Changed(nameof(SelectAllResultsLabel));
  }

  private static void SynchronizeCards(LibraryCardCollection target, IReadOnlyList<WallpaperCard> next,
    bool batch)
  {
    if (target.SequenceEqual(next)) return;
    // The logical index has no item containers. One update also avoids
    // refreshing the empty-library view once per result during navigation.
    if (batch || Math.Max(next.Count, target.Count) > LibraryPageSize)
    {
      target.ReplaceAll(next);
      return;
    }
    // Removing absent cards first preserves surviving containers and scrolling.
    var retained = next.ToHashSet();
    if (next.Count + target.Count > 16 && !target.Any(retained.Contains))
    {
      target.ReplaceAll(next);
      return;
    }
    for (var index = target.Count - 1; index >= 0; index--)
      if (!retained.Contains(target[index])) target.RemoveAt(index);
    for (var index = 0; index < next.Count; index++)
    {
      var card = next[index];
      if (index < target.Count && ReferenceEquals(target[index], card)) continue;
      var previousIndex = target.IndexOf(card);
      if (previousIndex >= 0) target.Move(previousIndex, index);
      else target.Insert(index, card);
    }
  }
}
