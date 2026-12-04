using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// Selection is a request: the parent saves it, then updates SelectedThemeId.
// A failed save therefore cannot leave a misleading "current theme" badge.
public sealed class ManagerThemePage : Controls.UserControl
{
  public static readonly Wpf.DependencyProperty SelectedThemeIdProperty = Wpf.DependencyProperty.Register(nameof(SelectedThemeId), typeof(string),
    typeof(ManagerThemePage), new Wpf.PropertyMetadata("classic", OnSelectionChanged));
  public static readonly Wpf.DependencyProperty IsLightThemeProperty = Wpf.DependencyProperty.Register(nameof(IsLightTheme), typeof(bool),
    typeof(ManagerThemePage), new Wpf.PropertyMetadata(false, OnLightChanged));
  public string SelectedThemeId { get => (string)GetValue(SelectedThemeIdProperty); set => SetValue(SelectedThemeIdProperty, value); }
  public bool IsLightTheme { get => (bool)GetValue(IsLightThemeProperty); set => SetValue(IsLightThemeProperty, value); }
  public event EventHandler<string>? SelectionRequested;
  internal Controls.Button ClassicCardButton { get; }
  internal Controls.Button WinterCardButton { get; }
  internal Controls.Panel CardsPanel { get; }
  private readonly ThemeMiniPreview _classicPreview;
  private readonly ThemeMiniPreview _winterPreview;
  private readonly Controls.Border _classicBadge;
  private readonly Controls.Border _winterBadge;

  public ManagerThemePage()
  {
    Wpf.NameScope.SetNameScope(this, new Wpf.NameScope());
    SetResourceReference(ForegroundProperty, "TextBrush");
    SetResourceReference(BackgroundProperty, "CanvasBrush");
    var content = new Controls.StackPanel { Margin = new Wpf.Thickness(30, 22, 30, 22), MaxWidth = 1120,
      HorizontalAlignment = Wpf.HorizontalAlignment.Stretch };
    content.Children.Add(Text("主题", 24, "TextBrush", Wpf.FontWeights.SemiBold));
    var subtitle = Text("选择喜欢的配色与装饰，深色和浅色模式可分别切换。", 13, "MutedBrush");
    subtitle.Margin = new Wpf.Thickness(0, 8, 0, 24); content.Children.Add(subtitle);
    CardsPanel = new ThemeCardsPanel();
    _classicPreview = new ThemeMiniPreview(ManagerTheme.ClassicId);
    _winterPreview = new ThemeMiniPreview(ManagerTheme.WinterId);
    ClassicCardButton = Card("ClassicThemeCard", ManagerTheme.ClassicId, "经典", "石墨与青绿，简洁清晰。", _classicPreview, out _classicBadge);
    WinterCardButton = Card("WinterThemeCard", ManagerTheme.WinterId, "冬日", "冰蓝与深蓝，点缀轻盈的雪花与冰晶。", _winterPreview, out _winterBadge);
    CardsPanel.Children.Add(ClassicCardButton); CardsPanel.Children.Add(WinterCardButton);
    content.Children.Add(CardsPanel);
    var note = Text("只改变壁纸管理器的外观，当前壁纸与调整参数会保留。", 12, "MutedBrush");
    note.Margin = new Wpf.Thickness(0, 22, 0, 0); content.Children.Add(note);
    Content = new Controls.ScrollViewer { Content = content, VerticalScrollBarVisibility = Controls.ScrollBarVisibility.Auto,
      HorizontalScrollBarVisibility = Controls.ScrollBarVisibility.Disabled, CanContentScroll = false };
    UpdateSelection(); UpdatePreviews();
  }

  private Controls.Button Card(string name, string id, string title, string description, ThemeMiniPreview preview, out Controls.Border badge)
  {
    var body = new Controls.StackPanel();
    body.Children.Add(preview);
    var copy = new Controls.StackPanel { Margin = new Wpf.Thickness(20, 16, 20, 20) };
    var titleRow = new Controls.Grid();
    titleRow.ColumnDefinitions.Add(new Controls.ColumnDefinition());
    titleRow.ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = Wpf.GridLength.Auto });
    titleRow.Children.Add(Text(title, 20, "TextBrush", Wpf.FontWeights.SemiBold));
    badge = new Controls.Border { CornerRadius = new Wpf.CornerRadius(10), Padding = new Wpf.Thickness(9, 3, 9, 3),
      VerticalAlignment = Wpf.VerticalAlignment.Center, Margin = new Wpf.Thickness(12, 0, 0, 0),
      Child = Text("✓ 当前主题", 11, "OnColorBrush", Wpf.FontWeights.SemiBold) };
    badge.SetResourceReference(Controls.Border.BackgroundProperty, "AccentBrush");
    Controls.Grid.SetColumn(badge, 1); titleRow.Children.Add(badge); copy.Children.Add(titleRow);
    var detail = Text(description, 13, "MutedBrush"); detail.Margin = new Wpf.Thickness(0, 10, 0, 0);
    copy.Children.Add(detail); body.Children.Add(copy);
    var button = new Controls.Button { Name = name, Content = body, Padding = new Wpf.Thickness(0),
      HorizontalContentAlignment = Wpf.HorizontalAlignment.Stretch, VerticalContentAlignment = Wpf.VerticalAlignment.Stretch,
      Cursor = System.Windows.Input.Cursors.Hand, Focusable = true, MinWidth = 0, MinHeight = 0, Template = CardTemplate() };
    System.Windows.Automation.AutomationProperties.SetName(button, "使用" + title + "主题");
    button.ToolTip = "使用" + title + "主题";
    button.Click += (_, _) =>
    {
      if (ManagerTheme.NormalizeThemeId(SelectedThemeId) != id) SelectionRequested?.Invoke(this, id);
    };
    RegisterName(name, button);
    return button;
  }

  private static Controls.ControlTemplate CardTemplate()
  {
    var border = new Wpf.FrameworkElementFactory(typeof(Controls.Border), "ThemeCardChrome");
    border.SetValue(Controls.Border.CornerRadiusProperty, new Wpf.CornerRadius(12));
    border.SetValue(Controls.Border.BackgroundProperty, new Wpf.TemplateBindingExtension(Controls.Control.BackgroundProperty));
    border.SetValue(Controls.Border.BorderBrushProperty, new Wpf.TemplateBindingExtension(Controls.Control.BorderBrushProperty));
    border.SetValue(Controls.Border.BorderThicknessProperty, new Wpf.TemplateBindingExtension(Controls.Control.BorderThicknessProperty));
    border.AppendChild(new Wpf.FrameworkElementFactory(typeof(Controls.ContentPresenter)));
    var template = new Controls.ControlTemplate(typeof(Controls.Button)) { VisualTree = border };
    foreach (var property in new[] { Wpf.UIElement.IsMouseOverProperty, Wpf.UIElement.IsKeyboardFocusedProperty })
    {
      var trigger = new Wpf.Trigger { Property = property, Value = true };
      trigger.Setters.Add(new Wpf.Setter(Controls.Border.BorderBrushProperty, new Wpf.DynamicResourceExtension("AccentBrush"), "ThemeCardChrome"));
      template.Triggers.Add(trigger);
    }
    var pressed = new Wpf.Trigger { Property = Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
    pressed.Setters.Add(new Wpf.Setter(Wpf.UIElement.OpacityProperty, .88, "ThemeCardChrome")); template.Triggers.Add(pressed);
    return template;
  }

  private static Controls.TextBlock Text(string text, double size, string brush, Wpf.FontWeight? weight = null)
  {
    var block = new Controls.TextBlock { Text = text, FontSize = size, FontWeight = weight ?? Wpf.FontWeights.Normal,
      TextWrapping = Wpf.TextWrapping.Wrap, VerticalAlignment = Wpf.VerticalAlignment.Center };
    block.SetResourceReference(Controls.TextBlock.ForegroundProperty, brush); return block;
  }

  private static void OnSelectionChanged(Wpf.DependencyObject value, Wpf.DependencyPropertyChangedEventArgs _) => ((ManagerThemePage)value).UpdateSelection();
  private static void OnLightChanged(Wpf.DependencyObject value, Wpf.DependencyPropertyChangedEventArgs _) => ((ManagerThemePage)value).UpdatePreviews();
  private void UpdateSelection()
  {
    if (ClassicCardButton is null || WinterCardButton is null) return;
    Set(ClassicCardButton, _classicBadge, ManagerTheme.NormalizeThemeId(SelectedThemeId) == ManagerTheme.ClassicId);
    Set(WinterCardButton, _winterBadge, ManagerTheme.NormalizeThemeId(SelectedThemeId) == ManagerTheme.WinterId);
    static void Set(Controls.Button button, Controls.Border badge, bool selected)
    {
      button.SetResourceReference(Controls.Control.BackgroundProperty, selected ? "ThemeCardSelectedBrush" : "ThemeCardBrush");
      button.SetResourceReference(Controls.Control.BorderBrushProperty, selected ? "AccentBrush" : "ThemeCardBorderBrush");
      button.BorderThickness = new Wpf.Thickness(selected ? 2 : 1);
      badge.Visibility = selected ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
    }
  }
  private void UpdatePreviews()
  { _classicPreview?.SetLight(IsLightTheme); _winterPreview?.SetLight(IsLightTheme); }

  private sealed class ThemeCardsPanel : Controls.Panel
  {
    private const double Gap = 18;
    protected override Wpf.Size MeasureOverride(Wpf.Size available)
    {
      var width = double.IsFinite(available.Width) ? Math.Max(1, available.Width) : 720;
      var columns = width >= 650 ? 2 : 1;
      var cardWidth = (width - (columns - 1) * Gap) / columns;
      foreach (Wpf.UIElement child in InternalChildren) child.Measure(new Wpf.Size(cardWidth, double.PositiveInfinity));
      var height = columns == 2 ? InternalChildren.Cast<Wpf.UIElement>().Max(child => child.DesiredSize.Height) :
        InternalChildren.Cast<Wpf.UIElement>().Sum(child => child.DesiredSize.Height) + Gap;
      return new Wpf.Size(width, height);
    }
    protected override Wpf.Size ArrangeOverride(Wpf.Size finalSize)
    {
      var columns = finalSize.Width >= 650 ? 2 : 1;
      var cardWidth = (finalSize.Width - (columns - 1) * Gap) / columns;
      double y = 0;
      for (var index = 0; index < InternalChildren.Count; index++)
      {
        var child = InternalChildren[index];
        child.Arrange(new Wpf.Rect(columns == 2 ? index * (cardWidth + Gap) : 0, y, cardWidth, child.DesiredSize.Height));
        if (columns == 1) y += child.DesiredSize.Height + Gap;
      }
      return finalSize;
    }
  }

  private sealed class ThemeMiniPreview : Wpf.FrameworkElement
  {
    private readonly ManagerTheme _theme;
    public ThemeMiniPreview(string id)
    { Height = 190; ClipToBounds = true; IsHitTestVisible = false; _theme = new ManagerTheme(false, id); _theme.Register(Resources); }
    public void SetLight(bool light) { _theme.Apply(light); InvalidateVisual(); }
    private Media.Brush Brush(string key) => (Media.Brush)Resources[key];
    protected override void OnRender(Media.DrawingContext context)
    {
      if (ActualWidth <= 0) return;
      context.PushTransform(new Media.ScaleTransform(ActualWidth / 340, ActualHeight / 190));
      context.DrawRectangle(Brush("CanvasBrush"), null, new Wpf.Rect(0, 0, 340, 190));
      context.DrawRoundedRectangle(Brush("SurfaceBrush"), new Media.Pen(Brush("LineBrush"), 1), new Wpf.Rect(12, 12, 316, 166), 8, 8);
      context.DrawRoundedRectangle(Brush("CaptionBrush"), null, new Wpf.Rect(13, 13, 314, 23), 7, 7);
      context.DrawEllipse(Brush("AccentBrush"), null, new Wpf.Point(25, 24), 4, 4);
      Bar(36, 22, 62, 4, "MutedBrush"); Bar(293, 23, 8, 2, "MutedBrush"); Bar(310, 21, 5, 5, "MutedBrush");
      context.DrawLine(new Media.Pen(Brush("LineBrush"), 1), new Wpf.Point(72, 36), new Wpf.Point(72, 177));
      context.DrawRoundedRectangle(Brush("SelectionBrush"), null, new Wpf.Rect(20, 49, 44, 19), 4, 4);
      Bar(26, 57, 29, 3, "BrandTextBrush"); Bar(25, 81, 31, 3, "MutedBrush"); Bar(25, 97, 23, 3, "MutedBrush");
      Bar(25, 147, 26, 3, "MutedBrush"); Bar(25, 161, 30, 3, "MutedBrush");
      for (var row = 0; row < 2; row++)
        for (var column = 0; column < 2; column++)
        {
          var x = 83 + column * 71; var y = 49 + row * 62;
          Landscape(new Wpf.Rect(x, y, 62, 39)); Bar(x + 4, y + 45, 42, 3, "MutedBrush");
        }
      Landscape(new Wpf.Rect(236, 49, 82, 59));
      Bar(236, 118, 49, 4, "TextBrush"); Bar(236, 129, 66, 3, "MutedBrush");
      context.DrawRoundedRectangle(Brush("AccentBrush"), null, new Wpf.Rect(236, 145, 82, 19), 4, 4);
      Bar(259, 153, 36, 3, "OnColorBrush");
      if (_theme.ThemeId == ManagerTheme.WinterId)
        WinterThemeDecoration.Draw(context, new Wpf.Size(340, 73), false, Brush("ThemeDecorationBrush"), Brush("ThemeDecorationSoftBrush"));
      context.Pop();
      void Bar(double x, double y, double width, double height, string key) =>
        context.DrawRoundedRectangle(Brush(key), null, new Wpf.Rect(x, y, width, height), height / 2, height / 2);
      void Landscape(Wpf.Rect rect)
      {
        var sky = ((Media.SolidColorBrush)Brush("ThemePreviewSkyBrush")).Color;
        var gradient = new Media.LinearGradientBrush(sky, ((Media.SolidColorBrush)Brush("CanvasBrush")).Color, 90);
        gradient.Freeze(); context.DrawRoundedRectangle(gradient, null, rect, 3, 3);
        context.PushClip(new Media.RectangleGeometry(rect));
        var mountain = new Media.StreamGeometry();
        using (var path = mountain.Open())
        {
          path.BeginFigure(new Wpf.Point(rect.Left - 2, rect.Bottom), true, true);
          path.LineTo(new Wpf.Point(rect.Left + rect.Width * .31, rect.Top + rect.Height * .35), true, false);
          path.LineTo(new Wpf.Point(rect.Left + rect.Width * .54, rect.Top + rect.Height * .69), true, false);
          path.LineTo(new Wpf.Point(rect.Left + rect.Width * .8, rect.Top + rect.Height * .28), true, false);
          path.LineTo(new Wpf.Point(rect.Right + 2, rect.Bottom), true, false);
        }
        mountain.Freeze(); context.DrawGeometry(Brush("ThemePreviewSnowBrush"), null, mountain); context.Pop();
      }
    }
  }
}
