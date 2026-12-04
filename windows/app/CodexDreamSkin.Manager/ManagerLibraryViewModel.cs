namespace CodexDreamSkin.Manager;

internal enum LibraryKindFilter { All, Image, Video, Scene }
internal enum LibraryOriginFilter { All, Local, WallpaperEngine }
internal enum LibrarySortOrder { Newest, Name, Largest }

internal static class LibraryQuery
{
  internal static IEnumerable<WallpaperItem> Apply(IEnumerable<WallpaperItem> items, LibraryKindFilter kind,
    LibraryOriginFilter origin, LibrarySortOrder sort, bool favoritesOnly, IReadOnlyCollection<string> favorites)
  {
    var favoriteKeys = favorites.ToHashSet(StringComparer.OrdinalIgnoreCase);
    var result = items.Where(item => (kind == LibraryKindFilter.All || (kind switch
      { LibraryKindFilter.Image => item.Kind == WallpaperKind.Image, LibraryKindFilter.Video => item.Kind == WallpaperKind.Video,
        LibraryKindFilter.Scene => item.Kind == WallpaperKind.Scene, _ => false })) &&
      (origin == LibraryOriginFilter.All || (origin == LibraryOriginFilter.WallpaperEngine) == (item.Source == WallpaperSource.WallpaperEngine)) &&
      (!favoritesOnly || favoriteKeys.Contains(WallpaperLibraryState.KeyFor(item))));
    return sort switch
    {
      LibrarySortOrder.Name => result.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase),
      LibrarySortOrder.Largest => result.OrderByDescending(item => item.Length).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
      _ => result.OrderByDescending(item => item.LastWriteTime).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
    };
  }
}

internal sealed partial class ManagerViewModel
{
  private LibraryKindFilter _kindFilter;
  private LibraryOriginFilter _originFilter;
  private LibrarySortOrder _sortOrder;
  private bool _favoritesOnly, _batchMode, _batchEditing;
  private readonly HashSet<string> _markedKeys = new(StringComparer.OrdinalIgnoreCase);
  private string? _markAnchor;
  public LibraryKindFilter KindFilter { get => _kindFilter; set { if (Enum.IsDefined(value) && Set(ref _kindFilter, value)) QueryChanged(); } }
  public LibraryOriginFilter OriginFilter { get => _originFilter; set { if (Enum.IsDefined(value) && Set(ref _originFilter, value)) QueryChanged(); } }
  public LibrarySortOrder SortOrder { get => _sortOrder; set { if (Enum.IsDefined(value) && Set(ref _sortOrder, value)) QueryChanged(); } }
  public bool FavoritesOnly { get => _favoritesOnly; set { if (Set(ref _favoritesOnly, value)) QueryChanged(); } }
  public bool IsBatchMode
  {
    get => _batchMode;
    set { if (!Set(ref _batchMode, value)) return; if (!value) ClearBatchSelection(); }
  }
  public bool IsBatchEditing { get => _batchEditing; private set { if (Set(ref _batchEditing, value)) { NotifyMaintenanceAvailability(); Changed(nameof(BatchCanRemoveFromGroup)); } } }
  public int BatchSelectionCount => _markedKeys.Count;
  public string BatchSelectionLabel => $"已选 {_markedKeys.Count} 项";
  public bool HasBatchSelection => _markedKeys.Count > 0 && !IsBatchEditing;
  public bool BatchCanRemoveFromGroup => HasBatchSelection && SelectedGroup?.CanEditMembers == true;
  private void QueryChanged() { ClearBatchSelection(); _ = ReloadLibraryAsync(); }
  internal WallpaperCard[] BatchSelection() => Wallpapers.Where(card => _markedKeys.Contains(WallpaperLibraryState.KeyFor(card.Item))).ToArray();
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
    if (!Wallpapers.Contains(card)) return;
    IsBatchMode = true;
    var key = WallpaperLibraryState.KeyFor(card.Item);
    if (extend && _markAnchor is { } anchor)
    {
      var first = Wallpapers.ToList().FindIndex(item => WallpaperLibraryState.KeyFor(item.Item).Equals(anchor, StringComparison.OrdinalIgnoreCase));
      var last = Wallpapers.IndexOf(card);
      if (first >= 0)
        for (var index = Math.Min(first, last); index <= Math.Max(first, last); index++)
          _markedKeys.Add(WallpaperLibraryState.KeyFor(Wallpapers[index].Item));
    }
    else
    {
      if (marked) _markedKeys.Add(key); else _markedKeys.Remove(key);
      _markAnchor = key;
    }
    ReconcileBatchSelection();
  }
  public void SelectVisibleForBatch()
  {
    IsBatchMode = true;
    foreach (var card in Wallpapers) _markedKeys.Add(WallpaperLibraryState.KeyFor(card.Item));
    ReconcileBatchSelection();
  }
  public void ClearBatchSelection() { _markedKeys.Clear(); _markAnchor = null; ReconcileBatchSelection(); }
  private void ReconcileBatchSelection()
  {
    var visible = Wallpapers.Select(card => WallpaperLibraryState.KeyFor(card.Item)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    _markedKeys.RemoveWhere(key => !visible.Contains(key));
    foreach (var card in Wallpapers) card.IsMarked = _markedKeys.Contains(WallpaperLibraryState.KeyFor(card.Item));
    Changed(nameof(BatchSelectionCount)); Changed(nameof(BatchSelectionLabel)); Changed(nameof(HasBatchSelection));
    Changed(nameof(BatchCanRemoveFromGroup));
  }
  public async Task AddBatchToGroupAsync(LibraryGroup group)
  {
    var items = BatchSelection().Select(card => card.Item).ToArray();
    if (items.Length == 0 || IsBatchEditing || !group.CanEditMembers) return;
    await EditBatchAsync(settings => WallpaperLibraryState.AddToGroup(settings, group.Id, items), $"已将 {items.Length} 项加入“{group.Name}”。");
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
