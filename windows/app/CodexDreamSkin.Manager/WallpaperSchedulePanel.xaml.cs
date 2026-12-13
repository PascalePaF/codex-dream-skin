using System.Windows;
using Controls = System.Windows.Controls;

namespace CodexDreamSkin.Manager;

public partial class WallpaperSchedulePanel : Controls.UserControl
{
  private ManagerViewModel? Model => DataContext as ManagerViewModel;
  private string? _editingId;
  internal bool HasPendingTextEdit => _editingId is not null || TimeEditor.Text != "08:00" ||
    SelectedDays != 127 || UseGroup.IsChecked == true;
  public WallpaperSchedulePanel() => InitializeComponent();

  private int SelectedDays
  {
    get
    {
      var days = 0;
      for (var day = 0; day < 7; day++)
        if (((Controls.CheckBox)Days.Children[day]).IsChecked == true) days |= 1 << day;
      return days;
    }
    set
    {
      for (var day = 0; day < 7; day++) ((Controls.CheckBox)Days.Children[day]).IsChecked = (value & (1 << day)) != 0;
    }
  }
  private void OnEnable(object sender, RoutedEventArgs args) => Model?.SetScheduleEnabled(ScheduleSwitch.IsChecked == true);
  private void OnPreset(object sender, RoutedEventArgs args) => TimeEditor.Text = (string)((Controls.Button)sender).Tag;
  private void OnDays(object sender, RoutedEventArgs args) => SelectedDays = int.Parse((string)((Controls.Button)sender).Tag);
  private void OnSourceChanged(object sender, RoutedEventArgs args) => ShowSource();
  private void ShowSource()
  {
    SnapshotSource.Visibility = UseGroup.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
    GroupSource.Visibility = UseGroup.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
  }
  private async void OnSave(object sender, RoutedEventArgs args)
  {
    if (Model is not { } model) return;
    var groupId = UseGroup.IsChecked == true ? (GroupChoice.SelectedItem as LibraryGroup)?.Id ?? "" : null;
    if (await model.SaveScheduleEntryAsync(_editingId, TimeEditor.Text, SelectedDays, groupId)) ResetEditor();
  }
  private void OnEdit(object sender, RoutedEventArgs args)
  {
    if (sender is not Controls.Button { DataContext: WallpaperScheduleRow row } || Model?.ScheduleSaving == true) return;
    _editingId = row.Id;
    SourcePanel.Visibility = Visibility.Collapsed;
    EditingTitle.Text = "编辑计划 · " + row.Title; EditingTitle.Visibility = Visibility.Visible;
    TimeEditor.Text = row.Time; SelectedDays = row.Days;
    SaveScheduleButton.Content = "保存时间"; ResetScheduleButton.Content = "取消编辑";
    ScheduleForm.BringIntoView(); TimeEditor.Focus(); TimeEditor.SelectAll();
  }
  private void OnReset(object sender, RoutedEventArgs args) => ResetEditor();
  private void ResetEditor()
  {
    _editingId = null;
    EditingTitle.Visibility = Visibility.Collapsed; SourcePanel.Visibility = Visibility.Visible;
    TimeEditor.Text = "08:00"; SelectedDays = 127; UseGroup.IsChecked = false; ShowSource();
    SaveScheduleButton.Content = "添加计划"; ResetScheduleButton.Content = "重置";
  }
  private void OnToggleEntry(object sender, RoutedEventArgs args)
  {
    if (sender is Controls.CheckBox { DataContext: WallpaperScheduleRow row } toggle)
      Model?.SetScheduleEntryEnabled(row.Id, toggle.IsChecked == true);
  }
  private void OnDelete(object sender, RoutedEventArgs args)
  {
    if (sender is Controls.Button { DataContext: WallpaperScheduleRow row } &&
        Model?.RemoveScheduleEntry(row.Id) == true && _editingId == row.Id) ResetEditor();
  }
}
