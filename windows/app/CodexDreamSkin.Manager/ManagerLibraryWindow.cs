using System.Windows;
using Controls = System.Windows.Controls;
using Input = System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  private readonly Action<string> _writeClipboardText;
  private DispatcherTimer? _copyNoticeTimer;
  private readonly Dictionary<int, double> _pageOffsets = new();

  private void OnPreviewHeaderSizeChanged(object sender, SizeChangedEventArgs args)
  {
    if (!args.WidthChanged) return;
    var wrap = args.NewSize.Width < 264;
    Controls.Grid.SetRow(PreviewShortcuts, wrap ? 1 : 0);
    Controls.Grid.SetColumn(PreviewShortcuts, wrap ? 0 : 1);
    Controls.Grid.SetColumnSpan(PreviewShortcuts, wrap ? 3 : 1);
    PreviewShortcuts.Margin = wrap ? new Thickness(0, 6, 0, 0) : new Thickness(0, 0, 5, 0);
  }

  private async void OnLocateCurrent(object sender, RoutedEventArgs args)
  {
    if (_disposed || !_viewModel.CanLocateCurrent || !CommitWallpaperEdits()) return;
    RememberLibraryOffset();
    var card = await _viewModel.LocateCurrentWallpaperAsync();
    if (card is null || _disposed) return;
    // Let the new page and its variable-height rows finish layout before scrolling.
    await Dispatcher.Yield(DispatcherPriority.Loaded);
    if (!_disposed && ReferenceEquals(_viewModel.SelectedWallpaper, card) && WallpaperItems.Items.Contains(card))
      WallpaperItems.ScrollIntoView(card);
  }

  private void ResetLibraryScroll()
  {
    LibraryPageEditor.CancelEdit();
    _pageOffsets.Clear();
    EnumerateVisuals(WallpaperItems).OfType<Controls.ScrollViewer>().FirstOrDefault()?.ScrollToTop();
  }
  private void OnPreviousLibraryPage(object sender, RoutedEventArgs args) => NavigateLibraryPage(-1);
  private void OnNextLibraryPage(object sender, RoutedEventArgs args) => NavigateLibraryPage(1);
  private void OnLibraryPageCommitted(object? sender, InlineTextCommittedEventArgs args)
  {
    if (!int.TryParse(args.NewText, out var page) || page < 1 || page > _viewModel.LibraryPageCount)
    {
      // A rejected page is navigation, not a draft. Let the editor return to
      // the actual page so a mistyped number never blocks a future update.
      _viewModel.ReportError(new ArgumentException($"请输入 1 到 {_viewModel.LibraryPageCount} 之间的页码。"));
      return;
    }
    NavigateLibraryPage(page - _viewModel.CurrentLibraryPage);
  }
  private void NavigateLibraryPage(int direction)
  {
    if (direction == 0) return;
    var scroll = RememberLibraryOffset();
    var current = _viewModel.CurrentLibraryPage;
    _viewModel.MoveLibraryPage(current + direction);
    if (_viewModel.CurrentLibraryPage != current)
      scroll?.ScrollToVerticalOffset(_pageOffsets.GetValueOrDefault(_viewModel.CurrentLibraryPage));
  }
  private Controls.ScrollViewer? RememberLibraryOffset()
  {
    var scroll = EnumerateVisuals(WallpaperItems).OfType<Controls.ScrollViewer>().FirstOrDefault();
    if (scroll is not null) _pageOffsets[_viewModel.CurrentLibraryPage] = scroll.VerticalOffset;
    return scroll;
  }

  private void OnCopyWallpaperName(object sender, RoutedEventArgs args)
  {
    if (_viewModel.CanCopyActiveWallpaperName) CopyWallpaperName(_viewModel.ActiveWallpaperName);
  }

  private void OnCopyCardName(object sender, RoutedEventArgs args)
  {
    if (sender is Controls.Button { DataContext: WallpaperCard card }) CopyWallpaperName(card.Name);
    args.Handled = true;
  }

  private void OnWallpaperKeyDown(object sender, Input.KeyEventArgs args)
  {
    if (args.Key != Input.Key.C || Input.Keyboard.Modifiers != Input.ModifierKeys.Control ||
        WallpaperItems.SelectedItem is not WallpaperCard card) return;
    CopyWallpaperName(card.Name);
    args.Handled = true;
  }

  private void CopyWallpaperName(string name)
  {
    try
    {
      _writeClipboardText(name);
      ShowCopyNotice("已复制壁纸名称");
    }
    catch (System.Runtime.InteropServices.ExternalException)
    {
      ShowCopyNotice("剪贴板暂时不可用，请重试");
    }
  }

  private void ShowCopyNotice(string text)
  {
    var duration = TimeSpan.FromMilliseconds(1700);
    if (_copyNoticeTimer is null)
    {
      _copyNoticeTimer = new DispatcherTimer { Interval = duration };
      _copyNoticeTimer.Tick += (_, _) =>
      {
        _copyNoticeTimer.Stop();
        CopyNotice.Visibility = Visibility.Collapsed;
        CopyNotice.BeginAnimation(OpacityProperty, null);
      };
    }
    _copyNoticeTimer.Stop();
    CopyNoticeLabel.Text = text;
    CopyNotice.Visibility = Visibility.Visible;
    if (SystemParameters.ClientAreaAnimation)
    {
      var animation = new DoubleAnimationUsingKeyFrames { Duration = duration };
      animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.Zero));
      animation.KeyFrames.Add(new LinearDoubleKeyFrame(.94, TimeSpan.FromMilliseconds(120)));
      animation.KeyFrames.Add(new LinearDoubleKeyFrame(.94, TimeSpan.FromMilliseconds(1300)));
      animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, duration));
      CopyNotice.BeginAnimation(OpacityProperty, animation);
    }
    _copyNoticeTimer.Start();
  }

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
  private void OnBatchSelectPage(object sender, RoutedEventArgs args) => _viewModel.SelectCurrentPageForBatch();
  private void OnBatchClear(object sender, RoutedEventArgs args) => _viewModel.ClearBatchSelection();
  private async void OnBatchRemoveGroup(object sender, RoutedEventArgs args) => await _viewModel.RemoveBatchFromGroupAsync();
  private async void OnBatchRemoveLibrary(object sender, RoutedEventArgs args) => await _viewModel.RemoveBatchFromLibraryAsync();
  private void OnWallpaperMarked(object sender, RoutedEventArgs args)
  {
    if (sender is Controls.CheckBox { DataContext: WallpaperCard card, IsChecked: var marked })
      _viewModel.MarkWallpaper(card, marked == true, (Input.Keyboard.Modifiers & Input.ModifierKeys.Shift) != 0);
    args.Handled = true;
  }
  private void OnWallpaperBatchPointer(object sender, Input.MouseButtonEventArgs args)
  {
    if (FindAncestor<Controls.Primitives.ButtonBase>(args.OriginalSource as DependencyObject) is not null) return;
    if (FindAncestor<Controls.ListBoxItem>(args.OriginalSource as DependencyObject)?.DataContext is not WallpaperCard card) return;
    var modifiers = Input.Keyboard.Modifiers;
    if (!_viewModel.IsBatchMode && (modifiers & (Input.ModifierKeys.Control | Input.ModifierKeys.Shift)) == 0)
    {
      _viewModel.ReaffirmPlaylistStart(card);
      return;
    }
    _viewModel.MarkWallpaper(card, !card.IsMarked, (modifiers & Input.ModifierKeys.Shift) != 0);
    args.Handled = true;
  }
  private void OnBatchAddGroup(object sender, RoutedEventArgs args)
  {
    var menu = PrepareContextMenu(new Controls.ContextMenu());
    foreach (var group in _viewModel.Groups.Where(group => group.CanEditMembers))
      AddMenuItem(menu, group.Name, () => _viewModel.AddBatchToGroupAsync(group));
    if (menu.Items.Count == 0) menu.Items.Add(new Controls.MenuItem { Header = "请先新建分组", IsEnabled = false });
    menu.PlacementTarget = BatchAddGroupButton; menu.IsOpen = true;
  }
  private void OnBatchMoveGroup(object sender, RoutedEventArgs args)
  {
    var menu = PrepareContextMenu(new Controls.ContextMenu());
    foreach (var group in _viewModel.Groups.Where(group => group.IsCustom && group.Id != _viewModel.SelectedGroup?.Id))
      AddMenuItem(menu, group.Name, () => _viewModel.MoveBatchToGroupAsync(group));
    if (menu.Items.Count == 0) return;
    menu.PlacementTarget = BatchMoveGroupButton; menu.IsOpen = true;
  }
}
