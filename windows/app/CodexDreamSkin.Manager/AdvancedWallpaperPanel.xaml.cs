using System.Windows;

namespace CodexDreamSkin.Manager;

public partial class AdvancedWallpaperPanel : System.Windows.Controls.UserControl
{
  private readonly DraftNumberSlider[] _editors;
  public event EventHandler? ResetRequested;
  public event EventHandler<string>? ValidationFailed;

  public AdvancedWallpaperPanel()
  {
    InitializeComponent();
    _editors = new[] { TemperatureEditor, TintEditor, ExposureEditor, BrightnessEditor, ContrastEditor,
      HighlightsEditor, ShadowsEditor, WhitesEditor, BlacksEditor, GammaEditor, VibranceEditor,
      SaturationEditor, HueEditor, ZoomEditor, OffsetXEditor, OffsetYEditor, SpeedEditor };
    foreach (var editor in _editors)
      editor.ValidationFailed += (_, message) => ValidationFailed?.Invoke(this, message);
  }
  internal bool CommitEdits() => _editors.All(editor => editor.CommitEdit());
  internal void CancelEdits() { foreach (var editor in _editors) editor.CancelEdit(); }
  private void OnReset(object sender, RoutedEventArgs args)
  { CancelEdits(); ResetRequested?.Invoke(this, EventArgs.Empty); }
}
