using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  private readonly DispatcherTimer _playlistTimer = new() { Interval = TimeSpan.FromSeconds(1) };
  private bool _playlistOpen;
  private Rect? _beforePlaylistBounds;

  private void InitializePlaylistPane()
  {
    _playlistTimer.Tick += OnPlaylistTime;
    RootGrid.SizeChanged += OnPlaylistWindowSizeChanged;
  }
  private void DisposePlaylistPane()
  {
    _playlistTimer.Stop();
    _playlistTimer.Tick -= OnPlaylistTime;
    RootGrid.SizeChanged -= OnPlaylistWindowSizeChanged;
    _viewModel.SetPlaylistPanelOpen(false);
    _viewModel.StopPlaylist();
  }
  private async void OnPlaylistTime(object? sender, EventArgs args) => await _viewModel.TickPlaylistAsync();
  private void OnPlaylistRequested(object? sender, EventArgs args) => SetPlaylistOpen(!_playlistOpen);
  private void OnClosePlaylist(object? sender, EventArgs args) => SetPlaylistOpen(false);
  private void OnPlaylistWindowSizeChanged(object sender, SizeChangedEventArgs args)
  {
    if (_playlistOpen && args.WidthChanged) ArrangePlaylistPane();
  }
  internal void SetPlaylistOpen(bool open)
  {
    if (_disposed || _playlistOpen == open || (open && !_advancedOpen)) return;
    _playlistOpen = open;
    if (open && IsVisible && WindowState == WindowState.Normal)
    {
      _beforePlaylistBounds = new Rect(Left, Top, ActualWidth, ActualHeight);
      var bounds = ExpandedBounds(_beforePlaylistBounds.Value, CurrentWorkArea(), 284);
      Left = bounds.X; Top = bounds.Y; Width = bounds.Width; Height = bounds.Height;
    }
    else if (!open && _beforePlaylistBounds is { } previous)
    {
      if (WindowState == WindowState.Normal)
      { Left = previous.X; Top = previous.Y; Width = previous.Width; Height = previous.Height; }
      _beforePlaylistBounds = null;
    }
    _viewModel.SetPlaylistPanelOpen(open);
    ArrangePlaylistPane();
    UpdateOfficialPreview();
  }
  private void ArrangePlaylistPane()
  {
    // When five columns cannot fit, the right drawer takes the advanced
    // column. Its back button returns to exactly the same scroll position.
    var beside = _playlistOpen && RootGrid.ActualWidth >= 1280;
    PlaylistColumn.Width = new GridLength(beside ? 276 : 0);
    PlaylistGutterColumn.Width = new GridLength(beside ? 8 : 0);
    Grid.SetColumn(PlaylistPanel, beside ? 8 : 6);
    PlaylistPanel.Visibility = _playlistOpen ? Visibility.Visible : Visibility.Collapsed;
    AdvancedPage.Visibility = _advancedOpen && (!_playlistOpen || beside) ? Visibility.Visible : Visibility.Collapsed;
  }
}
