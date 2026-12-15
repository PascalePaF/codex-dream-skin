using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace CodexDreamSkin.Manager;

public partial class PresentationPresetsPanel : System.Windows.Controls.UserControl
{
  private string? _wallpaperKey;
  private Action<ManagerViewModel>? _pending;
  internal Func<bool>? CommitEdits { get; set; }
  internal bool HasPendingTextEdit => _pending is not null || !string.IsNullOrWhiteSpace(PresetNameInput.Text);

  public PresentationPresetsPanel() => InitializeComponent();

  private void OnModelChanged(object sender, DependencyPropertyChangedEventArgs e)
  {
    if (e.OldValue is ManagerViewModel oldModel)
      PropertyChangedEventManager.RemoveHandler(oldModel, SelectionChanged, nameof(ManagerViewModel.SelectedWallpaper));
    if (e.NewValue is ManagerViewModel newModel)
      PropertyChangedEventManager.AddHandler(newModel, SelectionChanged, nameof(ManagerViewModel.SelectedWallpaper));
    ResetEditor((e.NewValue as ManagerViewModel)?.SelectedWallpaper?.Key);
  }

  private void SelectionChanged(object? sender, PropertyChangedEventArgs e)
  {
    // The same card can be refreshed while its preview is rendering.
    var key = (DataContext as ManagerViewModel)?.SelectedWallpaper?.Key;
    if (!StringComparer.OrdinalIgnoreCase.Equals(key, _wallpaperKey)) ResetEditor(key);
  }

  private void ResetEditor(string? key)
  {
    _wallpaperKey = key;
    DismissConfirmation();
    PresetNameInput.Clear();
    PresetChoice.IsDropDownOpen = false;
    if (key is null) PresetsToggle.IsChecked = false;
  }

  private ManagerViewModel? Commit()
  {
    if (DataContext is not ManagerViewModel { CanEditParameters: true } model || _wallpaperKey is not { } key)
      return null;
    if (CommitEdits?.Invoke() == false) return null;
    return ReferenceEquals(DataContext, model) && StringComparer.OrdinalIgnoreCase.Equals(key, model.SelectedWallpaper?.Key)
      ? model : null;
  }

  private void Expand(object sender, RoutedEventArgs e) => SelectFirstIfNeeded();

  private void SelectFirstIfNeeded()
  {
    if (PresetChoice.HasItems && PresetChoice.SelectedIndex < 0) PresetChoice.SelectedIndex = 0;
  }

  private void Collapse(object sender, RoutedEventArgs e)
  {
    DismissConfirmation();
    PresetNameInput.Clear();
  }

  private void Restore(object sender, RoutedEventArgs e)
  {
    DismissConfirmation();
    if (Commit() is { CanRestoreParameters: true } model) model.RestoreParameters();
  }

  private void UsePreset(object sender, RoutedEventArgs e)
  {
    if (PresetChoice.SelectedItem is string name) Commit()?.UseParameterPreset(name);
  }

  private void UseDefault(object sender, RoutedEventArgs e) => Commit()?.UseDefaultParameters();

  private void SetDefault(object sender, RoutedEventArgs e) =>
    Ask("将当前预览参数设为默认值？已单独保存的壁纸参数会保留。", "设为默认", model => model.SetDefaultParameters());

  private void ResetDefault(object sender, RoutedEventArgs e) =>
    Ask("恢复出厂默认参数？已单独保存的壁纸参数会保留。", "恢复默认", model => model.ResetDefaultParameters());

  private void DeletePreset(object sender, RoutedEventArgs e)
  {
    if (PresetChoice.SelectedItem is not string name) return;
    Ask($"删除预设「{name}」？已使用它的壁纸不受影响。", "删除预设", model =>
    {
      model.DeleteParameterPreset(name);
      SelectFirstIfNeeded();
    });
  }

  private void OverwritePreset(object sender, RoutedEventArgs e)
  {
    if (PresetChoice.SelectedItem is string name) AskOverwrite(name, clearInput: false);
  }

  private void AskOverwrite(string name, bool clearInput) =>
    Ask($"用当前预览参数覆盖预设「{name}」？", "覆盖预设", model => Save(model, name, true, clearInput));

  private void NameKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
  {
    if (e.Key != Key.Enter) return;
    e.Handled = true;
    if (!e.IsRepeat) SavePreset(sender, e);
  }

  private void SavePreset(object sender, RoutedEventArgs e)
  {
    var name = PresetNameInput.Text.Trim();
    if (name.Length == 0)
    {
      PresetNameInput.Focus();
      return;
    }
    if (DataContext is not ManagerViewModel model) return;
    var existing = model.ParameterPresetNames.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item, name));
    if (existing is not null) AskOverwrite(existing, clearInput: true);
    else if (Commit() is { } current) Save(current, name, false, true);
  }

  private void Save(ManagerViewModel model, string name, bool overwrite, bool clearInput)
  {
    if (!model.SaveParameterPreset(name, overwrite)) return;
    if (clearInput) PresetNameInput.Clear();
    PresetChoice.SelectedItem = name;
  }

  private void Ask(string message, string label, Action<ManagerViewModel> action)
  {
    _pending = action;
    ConfirmMessage.Text = message;
    ConfirmPresetButton.Content = label;
    PresetEditor.Visibility = Visibility.Collapsed;
    PresetConfirmation.Visibility = Visibility.Visible;
    CancelPresetButton.Focus();
  }

  private void Confirm(object sender, RoutedEventArgs e)
  {
    if (Commit() is not { } model || _pending is not { } action) return;
    DismissConfirmation();
    action(model);
  }

  private void Cancel(object sender, RoutedEventArgs e) => DismissConfirmation();

  private void DismissConfirmation()
  {
    _pending = null;
    PresetConfirmation.Visibility = Visibility.Collapsed;
    PresetEditor.Visibility = Visibility.Visible;
  }
}
