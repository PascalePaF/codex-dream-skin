using System.Windows;

namespace CodexDreamSkin.Manager;

public partial class AdvancedWallpaperPanel : System.Windows.Controls.UserControl
{
  private readonly DraftNumberSlider[] _editors;
  public event EventHandler? ResetRequested;
  public event EventHandler? PlaylistRequested;
  public event EventHandler? UndoRequested;
  public event EventHandler? RedoRequested;
  public event EventHandler? CopyLookRequested;
  public event EventHandler? PasteLookRequested;
  public event EventHandler? SettingsEditStarted;
  public event EventHandler? SettingsEditCompleted;
  public event EventHandler<string>? ValidationFailed;
  internal bool HasPendingTextEdit => _editors.Any(editor => editor.Editor.IsEditing);

  public AdvancedWallpaperPanel()
  {
    InitializeComponent();
    CropFitSelector.ItemsSource = ManagerViewModel.FitChoices;
    _editors = new[] { TemperatureEditor, TintEditor, ExposureEditor, BrightnessEditor, ContrastEditor,
      HighlightsEditor, ShadowsEditor, WhitesEditor, BlacksEditor, GammaEditor, VibranceEditor,
      SaturationEditor, HueEditor, ZoomEditor, OffsetXEditor, OffsetYEditor,
      CropLeftEditor, CropRightEditor, CropTopEditor, CropBottomEditor, SpeedEditor };
    foreach (var editor in _editors)
    {
      editor.ValidationFailed += (_, message) => ValidationFailed?.Invoke(this, message);
      editor.EditStarted += (_, _) => SettingsEditStarted?.Invoke(this, EventArgs.Empty);
      editor.EditCompleted += (_, _) => SettingsEditCompleted?.Invoke(this, EventArgs.Empty);
    }
  }
  internal bool CommitEdits() => _editors.All(editor => editor.CommitEdit());
  internal void CancelEdits() { foreach (var editor in _editors) editor.CancelEdit(); }
  internal void EndEditingGestures() { foreach (var editor in _editors) editor.CompleteEditingGesture(); }
  private async void OnColorPreset(object sender, RoutedEventArgs args)
  {
    if (sender is not FrameworkElement { Tag: WallpaperColorPreset preset } ||
        DataContext is not ManagerViewModel model || !CommitEdits()) return;
    EndEditingGestures();
    await model.RecommendColorsAsync(preset);
  }
  private void OnReset(object sender, RoutedEventArgs args)
  { CancelEdits(); ResetRequested?.Invoke(this, EventArgs.Empty); }
  private void OnResetCrop(object sender, RoutedEventArgs args)
  {
    if (DataContext is not ManagerViewModel model || !CommitEdits()) return;
    EndEditingGestures();
    model.ResetManualCrop();
  }
  private void OnCopyLook(object sender, RoutedEventArgs args) => CopyLookRequested?.Invoke(this, EventArgs.Empty);
  private void OnPasteLook(object sender, RoutedEventArgs args) => PasteLookRequested?.Invoke(this, EventArgs.Empty);
  private void OnPlaylistRequested(object sender, RoutedEventArgs args) => PlaylistRequested?.Invoke(this, EventArgs.Empty);
  private void OnUndo(object sender, RoutedEventArgs args)
  { if (UndoSettingsButton.IsEnabled) UndoRequested?.Invoke(this, EventArgs.Empty); }
  private void OnRedo(object sender, RoutedEventArgs args)
  { if (RedoSettingsButton.IsEnabled) RedoRequested?.Invoke(this, EventArgs.Empty); }
}
