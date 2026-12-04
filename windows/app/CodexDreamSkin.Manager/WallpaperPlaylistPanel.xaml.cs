using System.Windows;
using System.Windows.Input;

namespace CodexDreamSkin.Manager;

public partial class WallpaperPlaylistPanel : System.Windows.Controls.UserControl
{
  private sealed record ModeChoice(PlaylistMode Value, string Label);
  public event EventHandler? CloseRequested;
  private ManagerViewModel? Model => DataContext as ManagerViewModel;
  private PlaylistEntry? _editingMember;
  public WallpaperPlaylistPanel()
  {
    InitializeComponent();
    ModeSelector.ItemsSource = new[] {
      new ModeChoice(PlaylistMode.Loop, "循环"), new ModeChoice(PlaylistMode.Sequential, "顺序"),
      new ModeChoice(PlaylistMode.Shuffle, "随机"), new ModeChoice(PlaylistMode.RepeatOne, "单个循环") };
  }
  private void OnClose(object sender, RoutedEventArgs args) => CloseRequested?.Invoke(this, EventArgs.Empty);
  private void OnAll(object sender, RoutedEventArgs args) => Model?.SelectPlaylistMembers(true);
  private void OnNone(object sender, RoutedEventArgs args) => Model?.SelectPlaylistMembers(false);
  private void OnIntervalKey(object sender, System.Windows.Input.KeyEventArgs args)
  {
    if (args.Key == Key.Enter) { Model?.CommitPlaylistInterval(IntervalEditor.Text); args.Handled = true; }
  }
  private void OnIntervalBlur(object sender, KeyboardFocusChangedEventArgs args)
  {
    if (Model?.CanEditPlaylist == true) Model.CommitPlaylistInterval(IntervalEditor.Text);
  }
  private void OnMemberTimeFocus(object sender, KeyboardFocusChangedEventArgs args) => _editingMember = Model?.PlaylistDetail;
  private void OnMemberTimeBlur(object sender, KeyboardFocusChangedEventArgs args)
  {
    if (Model?.CanEditPlaylist == true && ReferenceEquals(_editingMember, Model.PlaylistDetail))
      Model.CommitMemberInterval(_editingMember, MemberIntervalEditor.Text);
    _editingMember = null;
  }
  private void OnMemberTimeKey(object sender, System.Windows.Input.KeyEventArgs args)
  {
    if (args.Key == Key.Enter) { Model?.CommitMemberInterval(_editingMember, MemberIntervalEditor.Text); args.Handled = true; }
  }
  private void OnUseGroupTime(object sender, RoutedEventArgs args)
  {
    if (Model is { } model && model.CommitMemberInterval(model.PlaylistDetail, ""))
      MemberIntervalEditor.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateTarget();
  }
  private async void OnTogglePlayback(object sender, RoutedEventArgs args)
  {
    if (Model is not { } model) return;
    if (model.PlaylistRunning) model.StopPlaylist();
    else if (model.CommitPlaylistInterval(IntervalEditor.Text) && model.CommitMemberInterval(model.PlaylistDetail, MemberIntervalEditor.Text))
      await model.StartPlaylistAsync();
  }
}
