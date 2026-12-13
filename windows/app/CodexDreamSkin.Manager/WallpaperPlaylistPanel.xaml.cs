using System.Windows;
using System.Windows.Input;

namespace CodexDreamSkin.Manager;

public partial class WallpaperPlaylistPanel : System.Windows.Controls.UserControl
{
  private sealed record ModeChoice(PlaylistMode Value, string Label);
  public event EventHandler? CloseRequested;
  internal event Action<PlaylistParameterChoice>? ApplyRequested;
  private ManagerViewModel? Model => DataContext as ManagerViewModel;
  private PlaylistEntry? _editingMember;
  private string? _editingGroup;
  internal bool HasPendingTextEdit => Model is { CanEditPlaylist: true } model &&
    (IntervalEditor.Text != model.PlaylistIntervalText ||
      (model.HasPlaylistDetail && MemberIntervalEditor.Text != model.PlaylistDetailInterval));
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
  private void OnIntervalFocus(object sender, KeyboardFocusChangedEventArgs args) => _editingGroup = Model?.SelectedGroup?.Id;
  private void OnIntervalChanged(object sender, System.Windows.Controls.TextChangedEventArgs args)
  {
    if (Model is { } model && _editingGroup is not null && _editingGroup == model.SelectedGroup?.Id &&
        WallpaperGroupPlaylist.TryParseInterval(IntervalEditor.Text, out _))
      model.CommitPlaylistInterval(IntervalEditor.Text, formatEditor: false);
  }
  private void OnIntervalKey(object sender, System.Windows.Input.KeyEventArgs args)
  {
    if (args.Key == Key.Enter) { Model?.CommitPlaylistInterval(IntervalEditor.Text); args.Handled = true; }
  }
  private void OnIntervalBlur(object sender, KeyboardFocusChangedEventArgs args)
  {
    if (Model?.CanEditPlaylist == true && _editingGroup == Model.SelectedGroup?.Id) Model.CommitPlaylistInterval(IntervalEditor.Text);
    _editingGroup = null;
  }
  private void OnMemberTimeFocus(object sender, KeyboardFocusChangedEventArgs args) => _editingMember = Model?.PlaylistDetail;
  private void OnMemberTimeChanged(object sender, System.Windows.Controls.TextChangedEventArgs args)
  {
    if (Model is { } model && _editingMember is not null && ReferenceEquals(_editingMember, model.PlaylistDetail) &&
        (string.IsNullOrWhiteSpace(MemberIntervalEditor.Text) || WallpaperGroupPlaylist.TryParseInterval(MemberIntervalEditor.Text, out _)))
      model.CommitMemberInterval(_editingMember, MemberIntervalEditor.Text, formatEditor: false);
  }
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
  internal bool CommitEdits() => Model is { } model && model.CommitPlaylistInterval(IntervalEditor.Text) &&
    model.CommitMemberInterval(model.PlaylistDetail, MemberIntervalEditor.Text);
  private void OnApplyPlayback(object sender, RoutedEventArgs args) => ApplyRequested?.Invoke(PlaylistParameterChoice.Ask);
  private void OnUsePreview(object sender, RoutedEventArgs args) => ApplyRequested?.Invoke(PlaylistParameterChoice.Preview);
  private void OnUseSaved(object sender, RoutedEventArgs args) => ApplyRequested?.Invoke(PlaylistParameterChoice.Saved);
  private void OnCancelChoice(object sender, RoutedEventArgs args) => Model?.DismissPlaylistChoice();
  private void OnDiscardDraft(object sender, RoutedEventArgs args)
  {
    _editingGroup = null;
    _editingMember = null;
    Model?.DiscardPlaylistDraft();
  }
  private void OnStopPlayback(object sender, RoutedEventArgs args) => Model?.StopPlaylist();
}
