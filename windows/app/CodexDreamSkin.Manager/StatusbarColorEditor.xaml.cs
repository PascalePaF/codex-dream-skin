using System.Windows;
using System.Windows.Automation;
using Controls = System.Windows.Controls;
using Input = System.Windows.Input;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

public enum StatusbarColorRole
{
  Icon,
  Text,
  DetailText,
  DetailAccent
}

public sealed class StatusbarColorCommittedEventArgs(StatusbarColorRole role, string? color) : EventArgs
{
  public StatusbarColorRole Role { get; } = role;
  public string? Color { get; } = color;
}

public partial class StatusbarColorEditor : Controls.UserControl
{
  private sealed record PresetChoice(Controls.Button Button, string Label, string? Hex);
  private sealed record RoleChoice(StatusbarColorRole Role, Controls.RadioButton Button, Controls.Border Swatch,
    Controls.Grid AutoIndicator, string Label);

  private readonly RoleChoice[] _roles;
  private readonly PresetChoice[] _presets;
  private readonly Dictionary<StatusbarColorRole, string?> _colors = new()
  {
    [StatusbarColorRole.Icon] = null,
    [StatusbarColorRole.Text] = null,
    [StatusbarColorRole.DetailText] = null,
    [StatusbarColorRole.DetailAccent] = null,
  };
  private StatusbarColorRole _selectedRole = StatusbarColorRole.Icon;
  private bool _isSyncing;

  public event EventHandler<StatusbarColorCommittedEventArgs>? ColorCommitted;

  public StatusbarColorRole SelectedRole => _selectedRole;

  public StatusbarColorEditor()
  {
    InitializeComponent();
    var roleGroup = "StatusbarColorRole_" + Guid.NewGuid().ToString("N");
    _roles =
    [
      new(StatusbarColorRole.Icon, RoleIconButton, RoleIconSwatch, RoleIconAuto, "胶囊图标"),
      new(StatusbarColorRole.Text, RoleTextButton, RoleTextSwatch, RoleTextAuto, "数字与单位"),
      new(StatusbarColorRole.DetailText, RoleDetailTextButton, RoleDetailTextSwatch, RoleDetailTextAuto, "详情正文"),
      new(StatusbarColorRole.DetailAccent, RoleDetailAccentButton, RoleDetailAccentSwatch, RoleDetailAccentAuto, "详情强调"),
    ];
    foreach (var role in _roles) role.Button.GroupName = roleGroup;

    _presets =
    [
      new(PresetDefaultButton, "主题默认", null),
      new(PresetBlackButton, "纯黑", "#000000"),
      new(PresetWhiteButton, "纯白", "#FFFFFF"),
      new(PresetGreenButton, "绿色", "#22C55E"),
      new(PresetBlueButton, "蓝色", "#3B82F6"),
      new(PresetOrangeButton, "橙色", "#F97316"),
      new(PresetRedButton, "红色", "#EF4444"),
      new(PresetPurpleButton, "紫色", "#A855F7"),
    ];

    _isSyncing = true;
    try
    {
      RoleIconButton.IsChecked = true;
      RefreshAllUi(syncInput: true);
    }
    finally { _isSyncing = false; }
  }

  internal void SetColors(string? iconColor, string? textColor, string? detailTextColor, string? detailAccentColor,
    bool resetDraft = true)
  {
    _colors[StatusbarColorRole.Icon] = NormalizeOrNull(iconColor);
    _colors[StatusbarColorRole.Text] = NormalizeOrNull(textColor);
    _colors[StatusbarColorRole.DetailText] = NormalizeOrNull(detailTextColor);
    _colors[StatusbarColorRole.DetailAccent] = NormalizeOrNull(detailAccentColor);

    _isSyncing = true;
    try
    {
      if (resetDraft) ClearError();
      RefreshAllUi(syncInput: resetDraft);
    }
    finally { _isSyncing = false; }
  }

  internal void CancelCustomInput()
  {
    _isSyncing = true;
    try
    {
      ClearError();
      SyncInputToSavedColor();
    }
    finally { _isSyncing = false; }
  }

  internal bool TryApplyCustomColor()
  {
    if (!StatusbarMetricStyle.TryNormalizeColor(CustomColorInput.Text, out var normalized))
    {
      ShowError("请输入 #RRGGBB 格式的颜色值（如 #22C55E），或点击「主题默认」恢复。");
      return false;
    }

    ClearError();
    _isSyncing = true;
    try
    {
      CustomColorInput.Text = normalized;
      CustomColorInput.CaretIndex = normalized.Length;
      UpdateInputPreview(normalized);
    }
    finally { _isSyncing = false; }

    CommitActiveRoleColor(normalized);
    return true;
  }

  private void OnRoleChecked(object sender, RoutedEventArgs args)
  {
    if (_isSyncing) return;
    var match = Array.Find(_roles, item => ReferenceEquals(item.Button, sender));
    if (match is null || match.Role == _selectedRole) return;
    _selectedRole = match.Role;
    _isSyncing = true;
    try
    {
      ClearError();
      RefreshAllUi(syncInput: true);
    }
    finally { _isSyncing = false; }
  }

  private void OnPresetClick(object sender, RoutedEventArgs args)
  {
    var preset = Array.Find(_presets, item => ReferenceEquals(item.Button, sender));
    if (preset is null) return;
    ClearError();
    _isSyncing = true;
    try
    {
      CustomColorInput.Text = preset.Hex ?? "";
      UpdateInputPreview(preset.Hex);
    }
    finally { _isSyncing = false; }

    CommitActiveRoleColor(preset.Hex);
  }

  private void OnApplyCustomColor(object sender, RoutedEventArgs args) => TryApplyCustomColor();

  private void OnCustomInputChanged(object sender, Controls.TextChangedEventArgs args)
  {
    var text = CustomColorInput.Text;
    CustomColorHint.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
    if (_isSyncing) return;

    if (string.IsNullOrWhiteSpace(text))
    {
      UpdateInputPreview(null);
      ClearError();
      return;
    }
    if (StatusbarMetricStyle.TryNormalizeColor(text, out var valid))
    {
      UpdateInputPreview(valid);
      ClearError();
      return;
    }
    InputPreviewSwatch.Background = Media.Brushes.Transparent;
    InputPreviewAuto.Visibility = Visibility.Collapsed;
  }

  private void OnCustomInputPreviewKeyDown(object sender, Input.KeyEventArgs args)
  {
    if (Input.Keyboard.Modifiers != Input.ModifierKeys.None) return;
    if (args.Key == Input.Key.Enter)
    {
      TryApplyCustomColor();
      args.Handled = true;
    }
    else if (args.Key == Input.Key.Escape)
    {
      CancelCustomInput();
      args.Handled = true;
    }
  }

  private void CommitActiveRoleColor(string? nextColor)
  {
    var current = _colors[_selectedRole];
    if (string.Equals(current, nextColor, StringComparison.Ordinal))
    {
      RefreshAllUi(syncInput: false);
      return;
    }
    _colors[_selectedRole] = nextColor;
    RefreshAllUi(syncInput: false);
    ColorCommitted?.Invoke(this, new StatusbarColorCommittedEventArgs(_selectedRole, nextColor));
  }

  private void RefreshAllUi(bool syncInput)
  {
    foreach (var role in _roles)
    {
      var saved = _colors[role.Role];
      ApplySwatch(role.Swatch, role.AutoIndicator, saved);
      AutomationProperties.SetName(role.Button, $"配色部位：{role.Label}，当前 {DescribeColor(saved)}");
    }

    var activeRole = Array.Find(_roles, item => item.Role == _selectedRole) ?? _roles[0];
    var activeColor = _colors[_selectedRole];
    ActiveRoleLabel.Text = activeRole.Label;
    ActiveColorValue.Text = DescribeColor(activeColor);
    ApplySwatch(ActiveColorSwatch, ActiveColorAuto, activeColor);

    foreach (var preset in _presets)
    {
      var selected = string.Equals(preset.Hex, activeColor, StringComparison.Ordinal);
      preset.Button.Tag = selected ? "selected" : null;
    }

    if (syncInput) SyncInputToSavedColor();
  }

  private void SyncInputToSavedColor()
  {
    var saved = _colors[_selectedRole];
    CustomColorInput.Text = saved ?? "";
    CustomColorHint.Visibility = string.IsNullOrEmpty(CustomColorInput.Text) ? Visibility.Visible : Visibility.Collapsed;
    UpdateInputPreview(saved);
  }

  private void UpdateInputPreview(string? hex) => ApplySwatch(InputPreviewSwatch, InputPreviewAuto, hex);

  private void ShowError(string message)
  {
    ValidationFeedback.Text = message;
    ValidationFeedback.Visibility = Visibility.Visible;
    CustomColorInput.SetResourceReference(Controls.Control.BorderBrushProperty,
      SystemParameters.HighContrast ? System.Windows.SystemColors.ControlTextBrushKey : "ErrorBrush");
  }

  private void ClearError()
  {
    ValidationFeedback.Text = "";
    ValidationFeedback.Visibility = Visibility.Collapsed;
    CustomColorInput.ClearValue(Controls.Control.BorderBrushProperty);
  }

  private string DescribeColor(string? hex)
  {
    if (hex is null) return "主题默认";
    var preset = Array.Find(_presets, item => string.Equals(item.Hex, hex, StringComparison.Ordinal));
    return preset is not null ? $"{preset.Label} · {hex}" : $"自定义 · {hex}";
  }

  private static string? NormalizeOrNull(string? value) =>
    StatusbarMetricStyle.TryNormalizeColor(value, out var normalized) ? normalized : null;

  private static void ApplySwatch(Controls.Border swatch, UIElement autoIndicator, string? hex)
  {
    if (TryCreateBrush(hex) is { } brush)
    {
      swatch.Background = brush;
      autoIndicator.Visibility = Visibility.Collapsed;
    }
    else
    {
      swatch.Background = Media.Brushes.Transparent;
      autoIndicator.Visibility = Visibility.Visible;
    }
  }

  internal static Media.SolidColorBrush? TryCreateBrush(string? hex)
  {
    if (!StatusbarMetricStyle.TryNormalizeColor(hex, out var normalized)) return null;
    byte r = Convert.ToByte(normalized.Substring(1, 2), 16);
    byte g = Convert.ToByte(normalized.Substring(3, 2), 16);
    byte b = Convert.ToByte(normalized.Substring(5, 2), 16);
    var brush = new Media.SolidColorBrush(Media.Color.FromRgb(r, g, b));
    brush.Freeze();
    return brush;
  }
}
