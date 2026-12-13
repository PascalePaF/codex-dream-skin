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
    _viewModel.LibraryPageCards.CollectionChanged += ThumbnailViewportCollectionChanged;
    ScheduleThumbnailViewport();
  }
  private void DisposeThumbnailViewport()
  {
    _thumbnailViewportAttached = false;
    if (_thumbnailScrollHandler is not null) WallpaperItems.RemoveHandler(ScrollViewer.ScrollChangedEvent, _thumbnailScrollHandler);
    WallpaperItems.SizeChanged -= ThumbnailViewportSizeChanged;
    WallpaperItems.Loaded -= ThumbnailViewportLoaded;
    _viewModel.LibraryPageCards.CollectionChanged -= ThumbnailViewportCollectionChanged;
    _thumbnailScrollHandler = null;
  }
  private void ThumbnailViewportSizeChanged(object sender, SizeChangedEventArgs args) => ScheduleThumbnailViewport();
  private void ThumbnailViewportLoaded(object sender, RoutedEventArgs args) => ScheduleThumbnailViewport();
  private void ThumbnailViewportCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => ScheduleThumbnailViewport();
  private void ScheduleThumbnailViewport()
  {
    if (!_thumbnailViewportAttached || _disposed || _thumbnailViewportScheduled) return;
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
    if (_disposed || WallpaperItems.Visibility != Visibility.Visible || height <= 0) return;
    var visible = new Rect(0, 0, WallpaperItems.ActualWidth, height);
    var nearby = new Rect(0, -height, visible.Width, height * 3);
    var candidates = new List<(WallpaperCard Card, bool Visible, double Distance)>();
    for (var index = 0; index < WallpaperItems.Items.Count; index++)
    {
      if (WallpaperItems.Items[index] is not WallpaperCard card || (card.Thumbnail is not null && !_viewModel.UsesViewportThumbnailBudget) ||
          WallpaperItems.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container || container.RenderSize.Height <= 0) continue;
      var bounds = container.TransformToAncestor(WallpaperItems).TransformBounds(new Rect(container.RenderSize));
      if (nearby.IntersectsWith(bounds)) candidates.Add((card, visible.IntersectsWith(bounds), Math.Abs(bounds.Top + bounds.Height / 2 - height / 2)));
    }
    _viewModel.PrioritizeWallpaperThumbnails(candidates.OrderByDescending(value => value.Visible).ThenBy(value => value.Distance)
      .Take(96).Select(value => value.Card).ToArray());
  }
}
