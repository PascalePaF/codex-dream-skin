namespace CodexDreamSkin.Manager;

internal enum LibraryKindFilter { All, Image, Video, Scene }
internal enum LibraryOriginFilter { All, Local, WallpaperEngine }
internal enum LibrarySortOrder { Newest, Name, Largest }

internal static class LibraryQuery
{
  internal static bool MatchesKind(WallpaperItem item, LibraryKindFilter kind) => kind switch
  {
    LibraryKindFilter.All => true, LibraryKindFilter.Image => item.Kind == WallpaperKind.Image,
    LibraryKindFilter.Video => item.Kind == WallpaperKind.Video, LibraryKindFilter.Scene => item.Kind == WallpaperKind.Scene,
    _ => false
  };
  internal static bool MatchesOrigin(WallpaperItem item, LibraryOriginFilter origin) =>
    origin == LibraryOriginFilter.All || (origin == LibraryOriginFilter.WallpaperEngine) == (item.Source == WallpaperSource.WallpaperEngine);

  internal static IEnumerable<WallpaperItem> Apply(IEnumerable<WallpaperItem> items, LibraryKindFilter kind,
    LibraryOriginFilter origin, LibrarySortOrder sort, bool favoritesOnly, IReadOnlyCollection<string> favorites)
  {
    var favoriteKeys = favorites.ToHashSet(StringComparer.OrdinalIgnoreCase);
    var result = items.Where(item => MatchesKind(item, kind) && MatchesOrigin(item, origin) &&
      (!favoritesOnly || favoriteKeys.Contains(WallpaperLibraryState.KeyFor(item))));
    return sort switch
    {
      LibrarySortOrder.Name => result.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase),
      LibrarySortOrder.Largest => result.OrderByDescending(item => item.Length).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase),
      _ => result.OrderByDescending(item => item.LastWriteTime).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase),
    };
  }
}

internal sealed partial class ManagerViewModel
{
  private LibraryKindFilter _kindFilter;
  private LibraryOriginFilter _originFilter;
  private bool _favoritesOnly, _batchMode, _batchEditing;
  private readonly HashSet<string> _markedKeys = new(StringComparer.OrdinalIgnoreCase);
  private string? _markAnchor;
  public LibraryKindFilter KindFilter { get => _kindFilter; set { if (Enum.IsDefined(value) && Set(ref _kindFilter, value)) QueryChanged(); } }
  public LibraryOriginFilter OriginFilter { get => _originFilter; set { if (Enum.IsDefined(value) && Set(ref _originFilter, value)) QueryChanged(); } }
  public LibrarySortOrder SortOrder
  {
    get => Enum.IsDefined(_settings.LibrarySort) ? _settings.LibrarySort : LibrarySortOrder.Newest;
    set
    {
      if (_disposed || IsUpdateReserved || !Enum.IsDefined(value) || value == SortOrder) return;
      ChangeSettings(settings => settings.LibrarySort = value, nameof(SortOrder), invalidatePlaylist: false);
      if (SortOrder != value) return;
      PlaylistSortChanged();
      QueryChanged();
    }
  }
  public bool FavoritesOnly { get => _favoritesOnly; set { if (Set(ref _favoritesOnly, value)) QueryChanged(); } }
  public bool IsBatchMode
  {
    get => _batchMode;
    set { if (!Set(ref _batchMode, value)) return; if (!value) ClearBatchSelection(); }
  }
  public bool IsBatchEditing { get => _batchEditing; private set { if (Set(ref _batchEditing, value)) { NotifyMaintenanceAvailability(); NotifyLookActions(); Changed(nameof(BatchCanRemoveFromGroup)); } } }
  public int BatchSelectionCount => _markedKeys.Count;
  public string BatchSelectionLabel => HasLibraryPages
    ? $"共选 {_markedKeys.Count} 项 · 本页 {LibraryPageCards.Count(card => _markedKeys.Contains(card.Key))} 项"
    : $"已选 {_markedKeys.Count} 项";
  public string SelectAllResultsLabel => HasLibraryPages ? $"全选所有页（{Wallpapers.Count}）" : "全选当前结果";
  public bool HasBatchSelection => _markedKeys.Count > 0 && !IsBatchEditing && CanSelectLibraryItems;
  public bool BatchCanRemoveFromGroup => HasBatchSelection && SelectedGroup?.CanEditMembers == true;
  public bool HasBatchMoveTargets => SelectedGroup?.IsCustom == true && Groups.Any(group => group.IsCustom && group.Id != SelectedGroup.Id);
  private void QueryChanged() { BeginLibraryScope(); _ = ReloadLibraryAsync(); }
  internal WallpaperCard[] BatchSelection() => Wallpapers.Where(card => _markedKeys.Contains(card.Key)).ToArray();
  public bool IsFavorite(WallpaperCard card) => _settings.FavoriteWallpaperKeys.Contains(WallpaperLibraryState.KeyFor(card.Item), StringComparer.OrdinalIgnoreCase);
  public async Task ToggleFavoriteAsync(WallpaperCard card)
  {
    try
    {
      var remove = IsFavorite(card);
      SaveSettings(settings =>
      {
        if (remove) WallpaperLibraryState.RemoveFromGroup(settings, WallpaperLibraryState.FavoritesGroupId, card.Item);
        else WallpaperLibraryState.AddToGroup(settings, WallpaperLibraryState.FavoritesGroupId, card.Item);
      });
      if (FavoritesOnly || SelectedGroup?.Id == WallpaperLibraryState.FavoritesGroupId) await ReloadLibraryAsync();
      SetMessage(IsFavorite(card) ? "已收藏。" : "已取消收藏。");
    }
    catch (Exception error) { ReportError(error); }
  }
  public void MarkWallpaper(WallpaperCard card, bool marked, bool extend = false)
  {
    if (!CanSelectLibraryItems || IsBatchEditing || !Wallpapers.Contains(card)) return;
    CancelBatchColor();
    CancelColorSave();
    IsBatchMode = true;
    var first = -1;
    if (extend && _markAnchor is { } anchor)
      for (var index = 0; index < Wallpapers.Count; index++)
        if (Wallpapers[index].Key.Equals(anchor, StringComparison.OrdinalIgnoreCase)) { first = index; break; }
    if (first >= 0)
    {
      var last = Wallpapers.IndexOf(card);
      for (var index = Math.Min(first, last); index <= Math.Max(first, last); index++)
        _markedKeys.Add(Wallpapers[index].Key);
    }
    else
    {
      if (marked) _markedKeys.Add(card.Key); else _markedKeys.Remove(card.Key);
      _markAnchor = card.Key;
    }
    ReconcileBatchSelection();
  }
  public void SelectVisibleForBatch() => MarkBatch(Wallpapers);
  public void SelectCurrentPageForBatch() => MarkBatch(LibraryPageCards);
  private void MarkBatch(IEnumerable<WallpaperCard> cards)
  {
    if (!CanSelectLibraryItems || IsBatchEditing) return;
    CancelBatchColor();
    CancelColorSave();
    IsBatchMode = true;
    _markAnchor = null;
    foreach (var card in cards) _markedKeys.Add(card.Key);
    ReconcileBatchSelection();
  }
  public void ClearBatchSelection()
  {
    CancelBatchColor(); CancelColorSave();
    _markedKeys.Clear(); _markAnchor = null; ReconcileBatchSelection();
  }
  private void ReconcileBatchSelection()
  {
    if (_markedKeys.Count > 0 || _markAnchor is not null)
    {
      var visible = Wallpapers.Select(card => card.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
      _markedKeys.RemoveWhere(key => !visible.Contains(key));
      if (_markAnchor is not null && !visible.Contains(_markAnchor)) _markAnchor = null;
    }
    foreach (var card in Wallpapers) card.IsMarked = _markedKeys.Contains(card.Key);
    Changed(nameof(BatchSelectionCount)); Changed(nameof(BatchSelectionLabel)); Changed(nameof(HasBatchSelection));
    Changed(nameof(BatchCanRemoveFromGroup));
  }
  public async Task AddBatchToGroupAsync(LibraryGroup group)
  {
    var items = BatchSelection().Select(card => card.Item).ToArray();
    if (items.Length == 0 || IsBatchEditing || !group.CanEditMembers) return;
    await EditBatchAsync(settings => WallpaperLibraryState.AddToGroup(settings, group.Id, items), $"已将 {items.Length} 项加入“{group.Name}”。");
  }
  public Task MoveBatchToGroupAsync(LibraryGroup target) =>
    HasBatchSelection ? MoveToGroupAsync(target, BatchSelection().Select(card => card.Item).ToArray(), batch: true) : Task.CompletedTask;
  internal Task MoveToGroupAsync(WallpaperCard card, LibraryGroup target) =>
    Wallpapers.Contains(card) ? MoveToGroupAsync(target, [card.Item], batch: false) : Task.CompletedTask;
  private Task MoveToGroupAsync(LibraryGroup target, WallpaperItem[] items, bool batch)
  {
    var source = SelectedGroup;
    if (!CanSelectLibraryItems || IsBatchEditing || items.Length == 0 || source?.IsCustom != true ||
        !target.IsCustom || source.Id == target.Id || !Groups.Any(group => group.Id == target.Id)) return Task.CompletedTask;
    // One settings transaction. Other groups, favorites and source files stay intact.
    void Move(AppSettings settings)
    {
      WallpaperLibraryState.RemoveFromGroup(settings, source.Id, items);
      WallpaperLibraryState.AddToGroup(settings, target.Id, items);
    }
    var message = $"已将 {items.Length} 项从“{source.Name}”移至“{target.Name}”。";
    return batch ? EditBatchAsync(Move, message) : EditLibraryAsync(Move, message);
  }
  public async Task RemoveBatchFromGroupAsync()
  {
    var items = BatchSelection().Select(card => card.Item).ToArray(); var group = SelectedGroup;
    if (items.Length == 0 || IsBatchEditing || group?.CanEditMembers != true) return;
    await EditBatchAsync(settings => WallpaperLibraryState.RemoveFromGroup(settings, group.Id, items), $"已从分组移出 {items.Length} 项。");
  }
  public async Task RemoveBatchFromLibraryAsync()
  {
    if (!CanEditLibrary) return;
    var items = BatchSelection().Select(card => card.Item).ToArray();
    if (items.Length == 0 || IsBatchEditing) return;
    IsBatchEditing = true; Changed(nameof(HasBatchSelection));
    try
    {
      foreach (var item in items) await CancelQueuedImportAsync(item);
      SaveSettings(settings => WallpaperLibraryState.RemoveFromLibrary(settings, items));
      var failure = items.Any(item => SameItem(item, SelectedWallpaper?.Item)) ? ClearDraft(false) : null;
      ClearBatchSelection();
      await ReloadAfterEditAsync($"已从壁纸库移除 {items.Length} 项，原文件保留。", failure);
    }
    catch (Exception error) { ReportError(error); }
    finally { IsBatchEditing = false; Changed(nameof(HasBatchSelection)); }
  }
  private async Task EditBatchAsync(Action<AppSettings> edit, string success)
  {
    if (!CanEditLibrary) return;
    IsBatchEditing = true; Changed(nameof(HasBatchSelection));
    try { SaveSettings(edit); ClearBatchSelection(); RefreshGroups(); await ReloadAfterEditAsync(success); }
    catch (Exception error) { ReportError(error); }
    finally { IsBatchEditing = false; Changed(nameof(HasBatchSelection)); }
  }
}
