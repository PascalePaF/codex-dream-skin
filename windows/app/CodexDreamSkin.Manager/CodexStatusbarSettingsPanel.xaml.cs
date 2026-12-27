using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

public partial class CodexStatusbarSettingsPanel : Controls.UserControl
{
  private static readonly Media.Geometry SessionDefaultGlyph =
    CreateFrozenGeometry("M 2.5,10.5 A 5.2,5.2 0 1 1 11.5,10.5 M 7,8.2 L 10,5.2");
  private static readonly Media.Geometry ContextDefaultGlyph =
    CreateFrozenGeometry("M 7,2 A 5,5 0 1 0 7,12 A 5,5 0 1 0 7,2 Z");

  private readonly (string Id, Controls.RadioButton Button)[] _iconOptions;
  private INotifyPropertyChanged? _observedModel;
  private StatusbarChip _selectedChip = StatusbarChip.Session;
  private (StatusbarChip Page, StatusbarPalette Palette)? _previewStyle;
  private bool _watchingContrast;
  private bool _isSyncing;

  public CodexStatusbarSettingsPanel()
  {
    InitializeComponent();

    var instanceId = Guid.NewGuid().ToString("N");
    var targetGroup = "StatusbarTarget_" + instanceId;
    SessionTargetTab.GroupName = targetGroup;
    ContextTargetTab.GroupName = targetGroup;

    var iconGroup = "StatusbarIcon_" + instanceId;
    _iconOptions =
    [
      ("default", IconDefaultOption),
      ("gauge", IconGaugeOption),
      ("ring", IconRingOption),
      ("bolt", IconBoltOption),
      ("bars", IconBarsOption),
    ];
    foreach (var (_, button) in _iconOptions) button.GroupName = iconGroup;

    _isSyncing = true;
    try
    {
      SessionTargetTab.IsChecked = true;
      SyncFromModel(resetDraft: true);
    }
    finally { _isSyncing = false; }

    DataContextChanged += OnDataContextChanged;
    Loaded += OnLoaded;
    Unloaded += OnUnloaded;
  }

  private ManagerViewModel? ViewModel => DataContext as ManagerViewModel;

  private void OnRefreshPrices(object sender, RoutedEventArgs args) => ViewModel?.RefreshStatusbarPrices();

  private StatusbarAppearance CurrentAppearance =>
    ViewModel?.StatusbarAppearance ?? StatusbarAppearance.Default;

  private void OnLoaded(object sender, RoutedEventArgs args)
  {
    AttachModel(DataContext as INotifyPropertyChanged);
    WatchContrast(true);
    SyncFromModel(resetDraft: true);
  }

  private void OnUnloaded(object sender, RoutedEventArgs args)
  {
    WatchContrast(false);
    DetachModel();
  }

  private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
  {
    AttachModel(args.NewValue as INotifyPropertyChanged);
    SyncFromModel(resetDraft: true);
  }

  private void AttachModel(INotifyPropertyChanged? model)
  {
    if (ReferenceEquals(_observedModel, model)) return;
    DetachModel();
    _observedModel = model;
    if (_observedModel is not null) _observedModel.PropertyChanged += OnModelPropertyChanged;
  }

  private void DetachModel()
  {
    if (_observedModel is null) return;
    _observedModel.PropertyChanged -= OnModelPropertyChanged;
    _observedModel = null;
  }

  private void WatchContrast(bool watch)
  {
    if (_watchingContrast == watch) return;
    _watchingContrast = watch;
    if (watch) SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    else SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
  }

  private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (!string.IsNullOrEmpty(args.PropertyName) && args.PropertyName != nameof(SystemParameters.HighContrast)) return;
    RunOnUi(UpdatePopupPreview);
  }

  private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(ManagerViewModel.StatusbarAppearance))
      RunOnUi(() => SyncFromModel(resetDraft: true));
    else if (args.PropertyName is nameof(ManagerViewModel.StatusbarPreview) or nameof(ManagerViewModel.IsLightTheme)
      or nameof(ManagerViewModel.LiveStatusbarAppearance))
      RunOnUi(UpdatePopupPreview);
  }

  private void RunOnUi(Action change)
  {
    if (Dispatcher.CheckAccess()) change();
    else if (!Dispatcher.HasShutdownStarted)
      Dispatcher.BeginInvoke(DispatcherPriority.Normal, change);
  }

  private void OnTargetChanged(object sender, RoutedEventArgs args)
  {
    if (_isSyncing) return;
    var next = ReferenceEquals(sender, ContextTargetTab) ? StatusbarChip.Context : StatusbarChip.Session;
    if (next == _selectedChip) return;
    _selectedChip = next;
    SyncFromModel(resetDraft: true);
  }

  private void OnIconChanged(object sender, RoutedEventArgs args)
  {
    if (_isSyncing) return;
    if (ViewModel is not { } model)
    {
      SyncFromModel(resetDraft: true);
      return;
    }
    var selected = Array.Find(_iconOptions, option => ReferenceEquals(option.Button, sender));
    if (selected.Button is null) return;
    var current = CurrentAppearance.For(_selectedChip);
    var updated = current with { Icon = selected.Id };
    if (updated != current) model.UpdateStatusbarStyle(_selectedChip, updated);
    SyncFromModel(resetDraft: false);
  }

  private void OnColorCommitted(object? sender, StatusbarColorCommittedEventArgs args)
  {
    if (_isSyncing) return;
    if (ViewModel is not { } model)
    {
      SyncFromModel(resetDraft: true);
      return;
    }
    var current = CurrentAppearance.For(_selectedChip);
    var updated = args.Role switch
    {
      StatusbarColorRole.Icon => current with { IconColor = args.Color },
      StatusbarColorRole.Text => current with { TextColor = args.Color },
      StatusbarColorRole.DetailText => current with { DetailTextColor = args.Color },
      StatusbarColorRole.DetailAccent => current with { DetailAccentColor = args.Color },
      _ => current
    };
    if (updated != current) model.UpdateStatusbarStyle(_selectedChip, updated);
    SyncFromModel(resetDraft: true);
  }

  private void OnResetAppearance(object sender, RoutedEventArgs args)
  {
    ColorEditor.CancelCustomInput();
    if (ViewModel is not { } model) return;
    var current = CurrentAppearance.For(_selectedChip);
    if (current != StatusbarMetricStyle.Default)
      model.UpdateStatusbarStyle(_selectedChip, StatusbarMetricStyle.Default);
    SyncFromModel(resetDraft: true);
  }

  private void SyncFromModel(bool resetDraft)
  {
    var style = CurrentAppearance.For(_selectedChip);
    _isSyncing = true;
    try
    {
      DefaultIconGlyph.Data = _selectedChip == StatusbarChip.Context ? ContextDefaultGlyph : SessionDefaultGlyph;
      IconDefaultOption.ToolTip = _selectedChip == StatusbarChip.Context
        ? "默认图标（圆环）"
        : "默认图标（仪表盘）";
      foreach (var (id, button) in _iconOptions)
        button.IsChecked = string.Equals(id, style.Icon, StringComparison.Ordinal);

      ColorEditor.SetColors(style.IconColor, style.TextColor, style.DetailTextColor, style.DetailAccentColor, resetDraft);
      UpdatePopupPreview();
      ResetAppearanceButton.IsEnabled = ViewModel is not null && style != StatusbarMetricStyle.Default;
    }
    finally { _isSyncing = false; }
  }

  private void UpdatePopupPreview()
  {
    var model = ViewModel;
    var palette = SystemParameters.HighContrast ? StatusbarPalette.ForTheme(false) :
      model?.StatusbarPreview.Palette ?? StatusbarPalette.ForTheme(model?.IsLightTheme ?? PreviewPills.LightTheme);
    palette = (model?.LiveStatusbarAppearance ?? CurrentAppearance).ApplyTo(palette);
    if (_previewStyle == (_selectedChip, palette)) return;
    _previewStyle = (_selectedChip, palette);
    var isContext = _selectedChip == StatusbarChip.Context;
    DetailPreviewTitle.Text = isContext ? "上下文窗口" : "会话统计";
    DetailPreviewHero.Text = isContext ? "34.8%" : "52.4 tok/s";
    DetailPreviewRowLabel.Text = isContext ? "最近请求 / 窗口容量" : "会话累计 token";
    DetailPreviewRowValue.Text = isContext ? "89.2k / 256k" : "12.8k";
    DetailPreviewAccentLabel.Text = isContext ? "输入缓存命中率" : "API 参考费用";
    DetailPreviewAccentValue.Text = isContext ? "99.5%" : "$0.18";

    var ink = StatusbarDetailColors.Resolve(_selectedChip, palette);
    DetailPreviewCard.Background = Brush(palette.Surface);
    DetailPreviewCaption.Foreground = Brush(palette.Muted);
    DetailPreviewTitle.Foreground = DetailPreviewRowValue.Foreground = Brush(ink.Text);
    DetailPreviewRowLabel.Foreground = DetailPreviewAccentLabel.Foreground = Brush(ink.MutedText);
    DetailPreviewHero.Foreground = DetailPreviewAccentValue.Foreground = DetailPreviewBar.Background = Brush(ink.Accent);
  }

  private static Media.Brush Brush(System.Drawing.Color color)
  {
    var brush = new Media.SolidColorBrush(Media.Color.FromRgb(color.R, color.G, color.B));
    brush.Freeze();
    return brush;
  }

  private static Media.Geometry CreateFrozenGeometry(string pathData)
  {
    var geometry = Media.Geometry.Parse(pathData);
    geometry.Freeze();
    return geometry;
  }
}

public sealed class StatusbarFillChoiceConverter : System.Windows.Data.IValueConverter
{
  public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
    value is bool transparent && transparent == Equals(parameter, "Transparent");

  public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
    value is true ? Equals(parameter, "Transparent") : System.Windows.Data.Binding.DoNothing;
}
