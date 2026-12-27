using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow
{
  private readonly DispatcherTimer _playlistTimer = new() { Interval = TimeSpan.FromSeconds(1) };
  private bool _awaitingPlaylistTick;
  private bool _playlistOpen;

  private void InitializePlaylistPane()
  {
    _playlistTimer.Tick += OnPlaylistTime;
    _viewModel.PlaylistPollChanged += UpdatePlaylistTimer;
    _viewModel.DisplaySession.Changed += _viewModel.ObserveManualPlaylistPause;
    RootGrid.SizeChanged += OnPlaylistWindowSizeChanged;
    SourceInitialized += AttachEditorPanels;
    LocationChanged += FollowEditorOwner;
    StateChanged += FollowEditorOwner;
    IsVisibleChanged += OnEditorOwnerVisibilityChanged;
    PlaylistPanel.ApplyRequested += OnApplyPlaylist;
  }
  private void DisposePlaylistPane()
  {
    _playlistTimer.Stop();
    _playlistTimer.Tick -= OnPlaylistTime;
    _viewModel.PlaylistPollChanged -= UpdatePlaylistTimer;
    _viewModel.DisplaySession.Changed -= _viewModel.ObserveManualPlaylistPause;
    RootGrid.SizeChanged -= OnPlaylistWindowSizeChanged;
    SourceInitialized -= AttachEditorPanels;
    LocationChanged -= FollowEditorOwner;
    StateChanged -= FollowEditorOwner;
    IsVisibleChanged -= OnEditorOwnerVisibilityChanged;
    _editorWindow?.Close();
    PlaylistPanel.ApplyRequested -= OnApplyPlaylist;
    _viewModel.SetPlaylistPanelOpen(false);
    _viewModel.StopPlaylist();
  }
  private void UpdatePlaylistTimer()
  {
    if (_disposed || _awaitingPlaylistTick || !_viewModel.PlaylistRunning)
    {
      _playlistTimer.Stop();
      return;
    }
    var delay = _viewModel.PlaylistPollInterval;
    if (_playlistTimer.Interval != delay) _playlistTimer.Interval = delay;
    _playlistTimer.Start();
  }

  private async void OnPlaylistTime(object? sender, EventArgs args)
  {
    if (_awaitingPlaylistTick) return;
    _awaitingPlaylistTick = true;
    try
    {
      var tick = _viewModel.TickPlaylistAsync();
      // A slow scan or Apply already owns the next decision. Do not attach
      // another continuation to the same task on every dispatcher tick.
      if (!tick.IsCompleted) _playlistTimer.Stop();
      await tick;
    }
    finally { _awaitingPlaylistTick = false; UpdatePlaylistTimer(); }
  }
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
    else if (args.HeightChanged) UpdateEditorWindow();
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
    if (_disposed) return;
    var width = RootGrid.ActualWidth;
    var showAdvanced = _advancedOpen && !_viewModel.IsSettingsPage;
    var showPlaylist = _playlistOpen && showAdvanced;
    // An unhosted visual can still be measured as a composite. In a native
    // window only the three original panes share this grid's available width.
    var inline = !_editorsAttached && showAdvanced;
    var beside = showPlaylist && (!inline || width >= 1280);
    var available = Math.Max(0, width - (inline ? 24 : 16) - (inline && beside ? PlaylistExtent : 0));
    var drawerWidth = !showAdvanced ? 0 : !inline ? EditorWidth :
      Math.Clamp(available - 744, Math.Min(248, available * .40), EditorWidth);
    var main = available - (inline ? drawerWidth : 0);
    SidebarColumn.MinWidth = Math.Min(inline ? 170 : 180, main * .28);
    LibraryColumn.MinWidth = Math.Min(inline ? 180 : 240, main * .30);
    PreviewColumn.MinWidth = Math.Min(inline ? 250 : 285, main * .40);
    var narrow = main < 625;
    SidebarContent.Margin = narrow ? new Thickness(8,20,8,16) : new Thickness(14,20,14,16);
    SmallPreviewContent.Margin = narrow ? new Thickness(8,16,8,14) : new Thickness(18,16,18,14);
    LibraryPage.Margin = narrow ? new Thickness(8,24,6,18) : new Thickness(20,24,14,18);
    AdvancedColumn.Width = new GridLength(drawerWidth);
    AdvancedGutterColumn.Width = new GridLength(inline ? 8 : 0);
    PlaylistColumn.Width = new GridLength(beside ? PlaylistExtent - 8 : 0);
    PlaylistGutterColumn.Width = new GridLength(beside ? 8 : 0);
    Grid.SetColumn(PlaylistPanel, beside ? 3 : 1);
    PlaylistPanel.Visibility = showPlaylist ? Visibility.Visible : Visibility.Collapsed;
    AdvancedPage.Visibility = showAdvanced && (!showPlaylist || beside) ? Visibility.Visible : Visibility.Collapsed;
    UpdateEditorWindow();
  }
}
