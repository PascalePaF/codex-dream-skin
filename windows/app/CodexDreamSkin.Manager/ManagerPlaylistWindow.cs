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
    PlaylistPanel.ApplyRequested += OnApplyPlaylist;
  }
  private void DisposePlaylistPane()
  {
    _playlistTimer.Stop();
    _playlistTimer.Tick -= OnPlaylistTime;
    RootGrid.SizeChanged -= OnPlaylistWindowSizeChanged;
    PlaylistPanel.ApplyRequested -= OnApplyPlaylist;
    _viewModel.SetPlaylistPanelOpen(false);
    _viewModel.StopPlaylist();
  }
  private async void OnPlaylistTime(object? sender, EventArgs args) => await _viewModel.TickPlaylistAsync();
  private async void OnApplyPlaylist(PlaylistParameterChoice choice)
  {
    if (!PlaylistPanel.CommitEdits() || (choice != PlaylistParameterChoice.Saved && !CommitWallpaperEdits())) return;
    await _viewModel.ApplyPlaylistAsync(choice);
  }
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
    ArrangePlaylistPane();
    UpdateOfficialPreview();
  }
  private void ArrangePlaylistPane()
  {
    // When five columns cannot fit, the right drawer takes the advanced
    // column. Its back button returns to exactly the same scroll position.
    var width = RootGrid.ActualWidth;
    var showAdvanced = _advancedOpen && !_viewModel.IsSettingsPage;
    var showPlaylist = _playlistOpen && showAdvanced;
    var beside = showPlaylist && width >= 1280;
    var available = Math.Max(0, width - (showAdvanced ? 24 : 16) - (beside ? 284 : 0));
    // Leave room for both preview actions, the title and the two sidebar tabs.
    // Keep the two imports side by side where possible, then reduce the margins.
    const double preferredMainWidth = 170 + 324 + 250;
    var drawerWidth = showAdvanced ? Math.Clamp(available - preferredMainWidth, Math.Min(248, available * .40), 320) : 0;
    var main = available - drawerWidth;
    SidebarColumn.MinWidth = Math.Min(showAdvanced ? 170 : 180, main * .28);
    LibraryColumn.MinWidth = Math.Min(showAdvanced ? 180 : 240, main * .30);
    PreviewColumn.MinWidth = Math.Min(showAdvanced ? 250 : 285, main * .40);
    var narrow = main < 625;
    SidebarContent.Margin = narrow ? new Thickness(8,20,8,16) : new Thickness(14,20,14,16);
    SmallPreviewContent.Margin = narrow ? new Thickness(8,16,8,14) : new Thickness(18,16,18,14);
    LibraryPage.Margin = narrow ? new Thickness(8,24,6,18) : new Thickness(20,24,14,18);
    AdvancedColumn.Width = new GridLength(drawerWidth);
    AdvancedGutterColumn.Width = new GridLength(showAdvanced ? 8 : 0);
    AdvancedDivider.Visibility = showAdvanced ? Visibility.Visible : Visibility.Collapsed;
    PlaylistColumn.Width = new GridLength(beside ? 276 : 0);
    PlaylistGutterColumn.Width = new GridLength(beside ? 8 : 0);
    Grid.SetColumn(PlaylistPanel, beside ? 8 : 6);
    PlaylistPanel.Visibility = showPlaylist ? Visibility.Visible : Visibility.Collapsed;
    AdvancedPage.Visibility = showAdvanced && (!showPlaylist || beside) ? Visibility.Visible : Visibility.Collapsed;
  }
}
