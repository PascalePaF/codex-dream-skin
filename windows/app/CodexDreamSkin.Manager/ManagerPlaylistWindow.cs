using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  private readonly DispatcherTimer _playlistTimer = new() { Interval = TimeSpan.FromSeconds(1) };
  private bool _playlistOpen;

  private void InitializePlaylistPane()
  {
    _playlistTimer.Tick += OnPlaylistTime;
    RootGrid.SizeChanged += OnPlaylistWindowSizeChanged;
    PlaylistPanel.ApplyRequested += OnApply;
  }
  private void DisposePlaylistPane()
  {
    _playlistTimer.Stop();
    _playlistTimer.Tick -= OnPlaylistTime;
    RootGrid.SizeChanged -= OnPlaylistWindowSizeChanged;
    PlaylistPanel.ApplyRequested -= OnApply;
    _viewModel.SetPlaylistPanelOpen(false);
    _viewModel.StopPlaylist();
  }
  private async void OnPlaylistTime(object? sender, EventArgs args) => await _viewModel.TickPlaylistAsync();
  private void OnPlaylistRequested(object? sender, EventArgs args) => SetPlaylistOpen(!_playlistOpen);
  private void OnClosePlaylist(object? sender, EventArgs args) => SetPlaylistOpen(false);
  private void OnPlaylistWindowSizeChanged(object sender, SizeChangedEventArgs args)
  {
    if (args.WidthChanged) ArrangePlaylistPane();
  }
  internal void SetPlaylistOpen(bool open)
  {
    if (_disposed || _playlistOpen == open || (open && !_advancedOpen)) return;
    _playlistOpen = open;
    _viewModel.SetPlaylistPanelOpen(open);
    ApplyButton.ToolTip = ExpandedApplyButton.ToolTip = open ? "应用当前分组的播放设置" : "应用所选壁纸";
    ArrangePlaylistPane();
    UpdateOfficialPreview();
  }
  private void ArrangePlaylistPane()
  {
    // When five columns cannot fit, the right drawer takes the advanced
    // column. Its back button returns to exactly the same scroll position.
    var width = RootGrid.ActualWidth;
    var compact = width is > 0 and < 900;
    var available = Math.Max(0, width - 24); // Three eight-DIP splitters when a drawer is open.
    SidebarColumn.MinWidth = compact ? Math.Min(130, available * .17) : _advancedOpen ? 150 : 180;
    LibraryColumn.MinWidth = compact ? Math.Min(130, available * .17) : _advancedOpen ? 160 : 240;
    PreviewColumn.MinWidth = compact ? Math.Min(170, available * .22) : _advancedOpen ? 210 : 285;
    var drawerWidth = compact ? Math.Clamp(available * .35, Math.Min(245, available * .40), 320) : 320;
    AdvancedColumn.Width = new GridLength(_advancedOpen ? drawerWidth : 0);
    AdvancedGutterColumn.Width = new GridLength(_advancedOpen ? 8 : 0);
    AdvancedDivider.Visibility = _advancedOpen ? Visibility.Visible : Visibility.Collapsed;
    var beside = _playlistOpen && width >= 1280;
    PlaylistColumn.Width = new GridLength(beside ? 276 : 0);
    PlaylistGutterColumn.Width = new GridLength(beside ? 8 : 0);
    Grid.SetColumn(PlaylistPanel, beside ? 8 : 6);
    PlaylistPanel.Visibility = _playlistOpen ? Visibility.Visible : Visibility.Collapsed;
    AdvancedPage.Visibility = _advancedOpen && (!_playlistOpen || beside) ? Visibility.Visible : Visibility.Collapsed;
  }
}
