using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  private bool _thumbnailViewportScheduled;
  private bool _thumbnailViewportAttached;
  private ScrollChangedEventHandler? _thumbnailScrollHandler;

  private void InitializeThumbnailViewport()
  {
    _thumbnailViewportAttached = true;
    _thumbnailScrollHandler = (_, _) => ScheduleThumbnailViewport();
    WallpaperItems.AddHandler(ScrollViewer.ScrollChangedEvent, _thumbnailScrollHandler);
    WallpaperItems.SizeChanged += ThumbnailViewportSizeChanged;
    WallpaperItems.Loaded += ThumbnailViewportLoaded;
    if (_enableTray) LibraryPage.IsVisibleChanged += ThumbnailGridVisibilityChanged;
    _viewModel.LibraryPageCards.CollectionChanged += ThumbnailViewportCollectionChanged;
    ScheduleThumbnailViewport();
  }
  private void DisposeThumbnailViewport()
  {
    _thumbnailViewportAttached = false;
    if (_thumbnailScrollHandler is not null) WallpaperItems.RemoveHandler(ScrollViewer.ScrollChangedEvent, _thumbnailScrollHandler);
    WallpaperItems.SizeChanged -= ThumbnailViewportSizeChanged;
    WallpaperItems.Loaded -= ThumbnailViewportLoaded;
    if (_enableTray) LibraryPage.IsVisibleChanged -= ThumbnailGridVisibilityChanged;
    _viewModel.LibraryPageCards.CollectionChanged -= ThumbnailViewportCollectionChanged;
    _thumbnailScrollHandler = null;
  }
  private void ThumbnailViewportSizeChanged(object sender, SizeChangedEventArgs args) => ScheduleThumbnailViewport();
  private void ThumbnailViewportLoaded(object sender, RoutedEventArgs args) => ScheduleThumbnailViewport();
  private void ThumbnailGridVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
  {
    if (!_disposed && _viewModel.SetLibraryGridVisibility(LibraryPage.IsVisible)) ScheduleThumbnailViewport();
  }
  private void ThumbnailViewportCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => ScheduleThumbnailViewport();
  private void ScheduleThumbnailViewport()
  {
    if (!_thumbnailViewportAttached || _disposed || _thumbnailViewportScheduled || (_enableTray && !LibraryPage.IsVisible)) return;
    _thumbnailViewportScheduled = true;
    Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
    {
      _thumbnailViewportScheduled = false;
      if (_thumbnailViewportAttached && !_disposed) RefreshThumbnailViewport();
    }));
  }
  internal void RefreshThumbnailViewport()
  {
    var height = WallpaperItems.ActualHeight;
    if (_disposed || WallpaperItems.Visibility != Visibility.Visible || (_enableTray && !LibraryPage.IsVisible) || height <= 0) return;
    var visible = new Rect(0, 0, WallpaperItems.ActualWidth, height);
    var nearby = new Rect(0, -height, visible.Width, height * 3);
    var candidates = new List<(WallpaperCard Card, bool Visible, double Distance)>();
    // ResponsiveWallpaperPanel lays out complete, ordered rows. Find the
    // first neighboring row without transforming every container on each
    // scroll. Fall back to a linear walk if layout is still being realized.
    Rect Bounds(int index) =>
      WallpaperItems.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement container && container.RenderSize.Height > 0
        ? container.TransformToAncestor(WallpaperItems).TransformBounds(new Rect(container.RenderSize)) : Rect.Empty;
    var first = 0;
    var end = WallpaperItems.Items.Count;
    while (first < end)
    {
      var middle = first + (end - first) / 2;
      var bounds = Bounds(middle);
      if (bounds.IsEmpty) { first = 0; break; }
      if (bounds.Bottom < nearby.Top) first = middle + 1;
      else end = middle;
    }
    for (var index = first; index < WallpaperItems.Items.Count; index++)
    {
      var bounds = Bounds(index);
      if (bounds.IsEmpty || WallpaperItems.Items[index] is not WallpaperCard card) continue;
      if (bounds.Top > nearby.Bottom) break;
      if (!nearby.IntersectsWith(bounds)) continue;
      if (WallpaperItems.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement item &&
          !ResponsiveWallpaperPanel.GetCardReady(item))
        ResponsiveWallpaperPanel.SetCardReady(item, true);
      candidates.Add((card, visible.IntersectsWith(bounds), Math.Abs(bounds.Top + bounds.Height / 2 - height / 2)));
    }
    _viewModel.PrioritizeWallpaperThumbnails(candidates.OrderByDescending(value => value.Visible).ThenBy(value => value.Distance)
      .Take(96).Select(value => value.Card).ToArray());
  }
}
