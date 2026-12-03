using System.Windows;
using Controls = System.Windows.Controls;
using Input = System.Windows.Input;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  private void InitializeLibraryFilters()
  {
    KindFilterSelector.ItemsSource = new[] { new UiChoice<LibraryKindFilter>(LibraryKindFilter.All, "全部类型"),
      new(LibraryKindFilter.Image, "静态图片"), new(LibraryKindFilter.Video, "动态视频"), new(LibraryKindFilter.Scene, "场景壁纸") };
    OriginFilterSelector.ItemsSource = new[] { new UiChoice<LibraryOriginFilter>(LibraryOriginFilter.All, "全部来源"),
      new(LibraryOriginFilter.Local, "本地壁纸"), new(LibraryOriginFilter.WallpaperEngine, "Wallpaper Engine") };
    LibrarySortSelector.ItemsSource = new[] { new UiChoice<LibrarySortOrder>(LibrarySortOrder.Newest, "最近修改"),
      new(LibrarySortOrder.Name, "名称排序"), new(LibrarySortOrder.Largest, "文件大小") };
  }
  private void OnBatchSelectAll(object sender, RoutedEventArgs args) => _viewModel.SelectVisibleForBatch();
  private void OnBatchClear(object sender, RoutedEventArgs args) => _viewModel.ClearBatchSelection();
  private async void OnBatchRemoveGroup(object sender, RoutedEventArgs args) => await _viewModel.RemoveBatchFromGroupAsync();
  private async void OnBatchRemoveLibrary(object sender, RoutedEventArgs args) => await _viewModel.RemoveBatchFromLibraryAsync();
  private void OnWallpaperMarked(object sender, RoutedEventArgs args)
  {
    if (sender is Controls.CheckBox { DataContext: WallpaperCard card, IsChecked: var marked })
      _viewModel.MarkWallpaper(card, marked == true);
    args.Handled = true;
  }
  private void OnWallpaperBatchPointer(object sender, Input.MouseButtonEventArgs args)
  {
    if (FindAncestor<Controls.CheckBox>(args.OriginalSource as DependencyObject) is not null) return;
    if (FindAncestor<Controls.ListBoxItem>(args.OriginalSource as DependencyObject)?.DataContext is not WallpaperCard card) return;
    var modifiers = Input.Keyboard.Modifiers;
    if (!_viewModel.IsBatchMode && (modifiers & (Input.ModifierKeys.Control | Input.ModifierKeys.Shift)) == 0) return;
    _viewModel.MarkWallpaper(card, !card.IsMarked, (modifiers & Input.ModifierKeys.Shift) != 0);
    args.Handled = true;
  }
  private void OnBatchAddGroup(object sender, RoutedEventArgs args)
  {
    var menu = PrepareContextMenu(new Controls.ContextMenu());
    foreach (var group in _viewModel.Groups.Where(group => group.IsCustom))
      AddMenuItem(menu, group.Name, () => _viewModel.AddBatchToGroupAsync(group));
    if (menu.Items.Count == 0) menu.Items.Add(new Controls.MenuItem { Header = "请先新建分组", IsEnabled = false });
    menu.PlacementTarget = BatchAddGroupButton; menu.IsOpen = true;
  }
}
