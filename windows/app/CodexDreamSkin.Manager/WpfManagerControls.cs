using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using WpfSize = System.Windows.Size;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseWheelEventArgs = System.Windows.Input.MouseWheelEventArgs;

namespace CodexDreamSkin.Manager;

public sealed class ResponsiveWallpaperPanel : System.Windows.Controls.Panel
{
  // Keep the ListBoxItem (selection, keyboard navigation and scroll target)
  // but defer its image, footer and controls until the viewport approaches.
  public static readonly DependencyProperty CardReadyProperty = DependencyProperty.RegisterAttached(
    "CardReady", typeof(bool), typeof(ResponsiveWallpaperPanel), new FrameworkPropertyMetadata(false));
  public static bool GetCardReady(DependencyObject element) => (bool)element.GetValue(CardReadyProperty);
  public static void SetCardReady(DependencyObject element, bool ready) => element.SetValue(CardReadyProperty, ready);

  public static readonly DependencyProperty DesiredItemWidthProperty = DependencyProperty.Register(
    nameof(DesiredItemWidth), typeof(double), typeof(ResponsiveWallpaperPanel),
    new FrameworkPropertyMetadata(226d, FrameworkPropertyMetadataOptions.AffectsMeasure));
  public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
    nameof(Gap), typeof(double), typeof(ResponsiveWallpaperPanel),
    new FrameworkPropertyMetadata(14d, FrameworkPropertyMetadataOptions.AffectsMeasure));
  public double DesiredItemWidth { get => (double)GetValue(DesiredItemWidthProperty); set => SetValue(DesiredItemWidthProperty, value); }
  public double Gap { get => (double)GetValue(GapProperty); set => SetValue(GapProperty, value); }

  protected override WpfSize MeasureOverride(WpfSize available)
  {
    var width = double.IsFinite(available.Width) ? Math.Max(1, available.Width) : Math.Max(1, DesiredItemWidth);
    var columns = Columns(width);
    var itemWidth = Math.Max(1, (width - (columns - 1) * Gap) / columns);
    double height = 0, rowHeight = 0;
    // Every library card uses the same image aspect and two single-line
    // captions. Measure one real card at the current width/font/DPI rather
    // than baking in a height for the as-yet empty containers.
    var initial = Math.Max(12, columns * 2);
    var firstHeight = 0d;
    for (var index = 0; index < InternalChildren.Count; index++)
    {
      var child = InternalChildren[index];
      if (index < initial && !GetCardReady(child)) SetCardReady(child, true);
      child.Measure(new WpfSize(itemWidth, double.PositiveInfinity));
      if (index == 0) firstHeight = child.DesiredSize.Height;
      rowHeight = Math.Max(rowHeight, GetCardReady(child) ? child.DesiredSize.Height : firstHeight);
      if ((index + 1) % columns == 0 || index == InternalChildren.Count - 1)
      {
        height += rowHeight + (index < InternalChildren.Count - 1 ? Gap : 0);
        rowHeight = 0;
      }
    }
    return new WpfSize(width, height);
  }

  protected override WpfSize ArrangeOverride(WpfSize finalSize)
  {
    var columns = Columns(finalSize.Width);
    var itemWidth = Math.Max(1, (finalSize.Width - (columns - 1) * Gap) / columns);
    double y = 0;
    for (var start = 0; start < InternalChildren.Count; start += columns)
    {
      var count = Math.Min(columns, InternalChildren.Count - start);
      var rowHeight = 0d;
      for (var offset = 0; offset < count; offset++)
      {
        var child = InternalChildren[start + offset];
        rowHeight = Math.Max(rowHeight, GetCardReady(child) ? child.DesiredSize.Height : InternalChildren[0].DesiredSize.Height);
      }
      for (var offset = 0; offset < count; offset++)
        InternalChildren[start + offset].Arrange(new WpfRect(offset * (itemWidth + Gap), y, itemWidth, rowHeight));
      y += rowHeight + Gap;
    }
    return finalSize;
  }

  private int Columns(double width) => Math.Max(1,
    (int)Math.Floor((Math.Max(1, width) + Math.Max(0, Gap)) / (Math.Max(100, DesiredItemWidth) + Math.Max(0, Gap))));
}

public sealed class WallpaperAspectFrame : Decorator
{
  private System.Drawing.Size _reference;
  internal System.Drawing.Size ReferencePixels
  {
    get => _reference;
    set
    {
      if (value == _reference) return;
      _reference = value;
      InvalidateMeasure();
    }
  }
  private WpfSize Fit(double width, double height)
  {
    // Only the client preview opts into a reference size. Keep the library
    // card grid and import dialog at their established 16:9 proportions.
    var ratio = _reference.Width / (double)_reference.Height;
    var h = Math.Min(Math.Min(height, 390), width / ratio);
    return new WpfSize(h * ratio, h);
  }
  protected override WpfSize MeasureOverride(WpfSize available)
  {
    var width = double.IsFinite(available.Width) ? Math.Max(1, available.Width) : 226;
    var size = _reference.IsEmpty ? new WpfSize(width, width * 9 / 16) : Fit(width, available.Height);
    Child?.Measure(size);
    return size;
  }
  protected override WpfSize ArrangeOverride(WpfSize finalSize)
  {
    var size = _reference.IsEmpty ? finalSize : Fit(finalSize.Width, finalSize.Height);
    Child?.Arrange(new WpfRect(new WpfPoint((finalSize.Width - size.Width) / 2, (finalSize.Height - size.Height) / 2), size));
    return finalSize;
  }
}

public sealed class WpfFocusSlider : System.Windows.Controls.Slider
{
  public WpfFocusSlider()
  { IsMoveToPointEnabled = true; IsSnapToTickEnabled = true; TickFrequency = 1; }
  protected override void OnPreviewMouseLeftButtonDown(WpfMouseButtonEventArgs e)
  {
    Focus();
    if (GetTemplateChild("PART_Track") is System.Windows.Controls.Primitives.Track track &&
        !IsThumbSource(e.OriginalSource as DependencyObject))
    {
      SetCurrentValue(ValueProperty, ValueForTrackPoint(e.GetPosition(track)));
      // The new value is already set. WPF's move-to-point handler would calculate
      // a second change against the thumb's position from the previous layout.
      e.Handled = true;
      return;
    }
    base.OnPreviewMouseLeftButtonDown(e);
  }
  protected override void OnMouseWheel(WpfMouseWheelEventArgs e)
  {
    if (!IsKeyboardFocusWithin) return;
    SetCurrentValue(ValueProperty, SnapValue(Value + Math.Sign(e.Delta) * SmallChange));
    e.Handled = true;
  }
  internal double SnapValue(double value)
  {
    var bounded = Math.Clamp(value, Minimum, Maximum);
    return TickFrequency > 0 && IsSnapToTickEnabled
      ? Math.Clamp(Minimum + Math.Round((bounded - Minimum) / TickFrequency, MidpointRounding.AwayFromZero) * TickFrequency, Minimum, Maximum)
      : bounded;
  }
  internal double ValueForTrackPoint(WpfPoint point)
  {
    if (GetTemplateChild("PART_Track") is not System.Windows.Controls.Primitives.Track track) return Value;
    var proposed = track.ValueFromPoint(point);
    return double.IsFinite(proposed) ? SnapValue(proposed) : Value;
  }
  private static bool IsThumbSource(DependencyObject? source)
  {
    while (source is System.Windows.Media.Visual)
    {
      if (source is System.Windows.Controls.Primitives.Thumb) return true;
      source = System.Windows.Media.VisualTreeHelper.GetParent(source);
    }
    return false;
  }
}

// One indicator advances only to real milestones. An interrupted transition
// starts from the currently displayed width, never from the preceding stage's
// origin. The completed bar is held without a running animation.
public sealed class StageProgressBar : System.Windows.Controls.ProgressBar
{
  public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(nameof(Progress), typeof(double),
    typeof(StageProgressBar), new PropertyMetadata(0d, OnProgressChanged));
  public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
  private double _target;
  private System.Windows.Media.Animation.AnimationClock? _progressClock;
  internal System.Windows.Media.Animation.AnimationClock? ProgressAnimationClock => _progressClock;

  internal void ResetForApplication()
  {
    ClearProgressAnimation();
    _target = Minimum;
    SetValue(ValueProperty, Minimum);
  }

  private static void OnProgressChanged(DependencyObject dependency, DependencyPropertyChangedEventArgs args)
  {
    var bar = (StageProgressBar)dependency;
    var requested = (double)args.NewValue;
    var target = double.IsFinite(requested) ? Math.Clamp(requested, bar.Minimum, bar.Maximum) : bar.Minimum;
    if (target <= bar.Minimum) { bar.ResetForApplication(); return; }
    if (target <= bar._target) return;
    // Capture the animated effective value before removing the old clock.
    var from = Math.Clamp(bar.Value, bar.Minimum, bar.Maximum);
    bar.ClearProgressAnimation();
    bar._target = target;
    // Progress is the bound input; Value is this control's private animated
    // output. A local base value must survive animation/coercion invalidation
    // so FillBehavior.Stop retains the completed milestone.
    bar.SetValue(ValueProperty, target);
    if (!bar.IsVisible || target >= bar.Maximum || target <= from) return;
    var animation = new System.Windows.Media.Animation.DoubleAnimation(from, target,
      new Duration(TimeSpan.FromMilliseconds(180)))
    {
      FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
      EasingFunction = new System.Windows.Media.Animation.CubicEase
        { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
    };
    bar._progressClock = (System.Windows.Media.Animation.AnimationClock)animation.CreateClock(true);
    bar.ApplyAnimationClock(ValueProperty, bar._progressClock, System.Windows.Media.Animation.HandoffBehavior.SnapshotAndReplace);
    bar._progressClock.Controller?.Begin();
    bar._progressClock.Controller?.SeekAlignedToLastTick(TimeSpan.Zero, System.Windows.Media.Animation.TimeSeekOrigin.BeginTime);
  }
  private void ClearProgressAnimation()
  {
    _progressClock?.Controller?.Stop();
    _progressClock = null;
    BeginAnimation(ValueProperty, null);
  }
}

public sealed class DraftNumberSlider : System.Windows.Controls.UserControl
{
  public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(DraftNumberSlider), new PropertyMetadata(""));
  public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(DraftNumberSlider),
    new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, ValueChanged), value => double.IsFinite((double)value));
  public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(DraftNumberSlider),
    new PropertyMetadata(0d, ValueChanged), value => double.IsFinite((double)value));
  public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(DraftNumberSlider),
    new PropertyMetadata(100d, ValueChanged), value => double.IsFinite((double)value));
  public static readonly DependencyProperty StepProperty = DependencyProperty.Register(nameof(Step), typeof(double), typeof(DraftNumberSlider),
    new PropertyMetadata(1d), value => double.IsFinite((double)value) && (double)value > 0);
  public static readonly DependencyProperty DecimalPlacesProperty = DependencyProperty.Register(nameof(DecimalPlaces), typeof(int), typeof(DraftNumberSlider),
    new PropertyMetadata(0, ValueChanged), value => (int)value is >= 0 and <= 4);
  public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(nameof(Suffix), typeof(string), typeof(DraftNumberSlider), new PropertyMetadata(""));
  private readonly InlineEditText _editor;
  private System.Windows.Controls.Primitives.Thumb? _editingThumb;
  internal WpfFocusSlider Slider { get; }
  internal InlineEditText Editor => _editor;
  internal System.Windows.Controls.Button DecreaseButton { get; }
  internal System.Windows.Controls.Button IncreaseButton { get; }
  public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
  public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
  public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
  public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
  public double Step { get => (double)GetValue(StepProperty); set => SetValue(StepProperty, value); }
  public int DecimalPlaces { get => (int)GetValue(DecimalPlacesProperty); set => SetValue(DecimalPlacesProperty, value); }
  public string Suffix { get => (string)GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }
  public event EventHandler<string>? ValidationFailed;
  public event EventHandler? EditStarted;
  public event EventHandler? EditCompleted;
  public bool IsEditingGesture => _editingThumb is not null;

  public DraftNumberSlider()
  {
    var root = new Grid();
    root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    var header = new Grid();
    header.ColumnDefinitions.Add(new ColumnDefinition());
    header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
    var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
      Margin = new Thickness(0, 0, 8, 0) }; label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
    label.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Label)) { Source = this });
    header.Children.Add(label);
    _editor = new InlineEditText { Height = 28, IsDoubleClickRequired = false, HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
      TextAlignment = TextAlignment.Right, MinWidth = 76 };
    _editor.SetBinding(InlineEditText.SuffixProperty, new System.Windows.Data.Binding(nameof(Suffix)) { Source = this });
    _editor.TextCommitted += OnCommitted;
    _editor.Editor.TextChanged += (_, _) => UpdateButtonState();
    _editor.Editor.AddHandler(Keyboard.PreviewKeyDownEvent, new System.Windows.Input.KeyEventHandler((_, _) => UpdateButtonState()), true);
    _editor.Editor.IsVisibleChanged += (_, _) => UpdateButtonState();
    _editor.Editor.LostKeyboardFocus += (_, _) => UpdateButtonState();
    Grid.SetColumn(_editor, 1); header.Children.Add(_editor); root.Children.Add(header);
    var adjustment = new Grid { Margin = new Thickness(0, 4, 0, 0) };
    adjustment.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
    adjustment.ColumnDefinitions.Add(new ColumnDefinition());
    adjustment.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
    DecreaseButton = StepButton("−", "DecreaseButton", "减小");
    IncreaseButton = StepButton("+", "IncreaseButton", "增大");
    DecreaseButton.Click += (_, _) => Adjust(-1);
    IncreaseButton.Click += (_, _) => Adjust(1);
    adjustment.Children.Add(DecreaseButton); Grid.SetColumn(IncreaseButton, 2); adjustment.Children.Add(IncreaseButton);
    Slider = new WpfFocusSlider { Margin = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
    Slider.SetResourceReference(FrameworkElement.StyleProperty, typeof(System.Windows.Controls.Slider));
    Slider.SetBinding(System.Windows.Controls.Slider.MinimumProperty, new System.Windows.Data.Binding(nameof(Minimum)) { Source = this });
    Slider.SetBinding(System.Windows.Controls.Slider.MaximumProperty, new System.Windows.Data.Binding(nameof(Maximum)) { Source = this });
    Slider.SetBinding(System.Windows.Controls.Slider.SmallChangeProperty, new System.Windows.Data.Binding(nameof(Step)) { Source = this });
    Slider.SetBinding(System.Windows.Controls.Slider.LargeChangeProperty, new System.Windows.Data.Binding(nameof(Step)) { Source = this });
    Slider.SetBinding(System.Windows.Controls.Slider.TickFrequencyProperty, new System.Windows.Data.Binding(nameof(Step)) { Source = this });
    Slider.SetBinding(System.Windows.Controls.Slider.ValueProperty, new System.Windows.Data.Binding(nameof(Value)) { Source = this,
      Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
    Slider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragStartedEvent,
      new System.Windows.Controls.Primitives.DragStartedEventHandler(OnSliderDragStarted), true);
    Slider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
      new System.Windows.Controls.Primitives.DragCompletedEventHandler(OnSliderDragCompleted), true);
    Slider.AddHandler(Mouse.LostMouseCaptureEvent, new System.Windows.Input.MouseEventHandler(OnSliderLostMouseCapture), true);
    Slider.Unloaded += (_, _) => CompleteEditingGesture();
    Unloaded += (_, _) => CompleteEditingGesture();
    IsVisibleChanged += (_, _) => { if (!IsVisible) CompleteEditingGesture(); };
    IsEnabledChanged += (_, _) => { if (!IsEnabled) CompleteEditingGesture(); };
    Grid.SetColumn(Slider, 1); adjustment.Children.Add(Slider);
    Grid.SetRow(adjustment, 1); root.Children.Add(adjustment);
    PreviewMouseLeftButtonDown += (_, args) =>
    { if (IsSliderSource(args.OriginalSource as DependencyObject) && !CommitEdit()) args.Handled = true; };
    PreviewMouseWheel += (_, args) =>
    { if (Slider.IsKeyboardFocusWithin && !CommitEdit()) args.Handled = true; };
    CommandManager.AddPreviewExecutedHandler(Slider, (_, args) =>
    {
      if ((args.Command == System.Windows.Controls.Slider.IncreaseSmall || args.Command == System.Windows.Controls.Slider.DecreaseSmall ||
          args.Command == System.Windows.Controls.Slider.IncreaseLarge || args.Command == System.Windows.Controls.Slider.DecreaseLarge ||
          args.Command == System.Windows.Controls.Slider.MinimizeValue || args.Command == System.Windows.Controls.Slider.MaximizeValue) && !CommitEdit())
        args.Handled = true;
    });
    Content = root;
    UpdateText();
    UpdateButtonState();
  }
  private System.Windows.Controls.Button StepButton(string content, string name, string description)
  {
    var button = new System.Windows.Controls.Button { Name = name, Content = content, Width = 28, Height = 28,
      MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), FontSize = 17, Focusable = false,
      HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    button.SetResourceReference(FrameworkElement.StyleProperty, typeof(System.Windows.Controls.Button));
    button.SetBinding(ToolTipProperty, new System.Windows.Data.Binding(nameof(Label)) { Source = this, StringFormat = description + "{0}" });
    button.SetBinding(System.Windows.Automation.AutomationProperties.NameProperty,
      new System.Windows.Data.Binding(nameof(Label)) { Source = this, StringFormat = description + "{0}" });
    return button;
  }
  public bool CommitEdit() { var accepted = _editor.CommitEdit(); UpdateButtonState(); return accepted; }
  public void CancelEdit() { _editor.CancelEdit(); UpdateButtonState(); }
  public void CompleteEditingGesture()
  {
    var thumb = _editingThumb;
    try { if (thumb?.IsDragging == true) thumb.CancelDrag(); }
    finally { if (ReferenceEquals(_editingThumb, thumb)) CompleteGesture(); }
  }
  private void OnSliderDragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs args)
  {
    if (!IsEnabled || !IsVisible) return;
    if (args.OriginalSource is not System.Windows.Controls.Primitives.Thumb thumb || !IsSliderSource(thumb)) return;
    if (ReferenceEquals(_editingThumb, thumb)) return;
    if (!CommitEdit())
    {
      args.Handled = true;
      if (thumb.IsDragging) thumb.CancelDrag();
      return;
    }
    CompleteGesture();
    _editingThumb = thumb;
    EditStarted?.Invoke(this, EventArgs.Empty);
  }
  private void OnSliderDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs args)
  {
    if (ReferenceEquals(args.OriginalSource, _editingThumb)) CompleteGesture();
  }
  private void OnSliderLostMouseCapture(object sender, WpfMouseEventArgs args)
  {
    if (ReferenceEquals(args.OriginalSource, _editingThumb)) CompleteGesture();
  }
  private void CompleteGesture()
  {
    if (_editingThumb is null) return;
    _editingThumb = null;
    EditCompleted?.Invoke(this, EventArgs.Empty);
  }
  private void Adjust(int direction)
  {
    if (!IsEnabled || !(direction < 0 ? DecreaseButton.IsEnabled : IncreaseButton.IsEnabled) || !CommitEdit()) return;
    SetCurrentValue(ValueProperty, Canonical(Value + direction * Step));
  }
  private void OnCommitted(object? sender, InlineTextCommittedEventArgs args)
  {
    if (!TryReadValue(args.NewText, out var proposed))
    {
      args.Cancel = true;
      ValidationFailed?.Invoke(this, $"{Label}请输入 {Minimum} 到 {Maximum} 之间的{(DecimalPlaces == 0 ? "整数" : "数值")}。");
      return;
    }
    SetCurrentValue(ValueProperty, Canonical(proposed));
  }
  private bool TryReadValue(string text, out double proposed) =>
    double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out proposed) &&
    double.IsFinite(proposed) && proposed >= Minimum && proposed <= Maximum &&
    Math.Abs(proposed - Math.Round(proposed, DecimalPlaces, MidpointRounding.AwayFromZero)) <= 0.000001;
  private double Canonical(double value) => Math.Clamp(Math.Round(value, DecimalPlaces, MidpointRounding.AwayFromZero),
    Math.Min(Minimum, Maximum), Math.Max(Minimum, Maximum));
  private static void ValueChanged(DependencyObject target, DependencyPropertyChangedEventArgs _)
  {
    var control = (DraftNumberSlider)target;
    var rounded = control.Canonical(control.Value);
    if (rounded != control.Value) { control.SetCurrentValue(ValueProperty, rounded); return; }
    control.UpdateText(); control.UpdateButtonState();
  }
  private void UpdateText()
  {
    if (_editor is not null) _editor.Text = Value.ToString(DecimalPlaces <= 0 ? "0" : "0." + new string('#', Math.Clamp(DecimalPlaces, 1, 4)), CultureInfo.CurrentCulture);
  }
  private void UpdateButtonState()
  {
    if (DecreaseButton is null || IncreaseButton is null) return;
    // A legal pending edit can move away from a bound before it is committed.
    // Its step button must remain reachable even if the prior draft was at it.
    var basis = _editor.IsEditing && TryReadValue(_editor.Editor.Text.Trim(), out var proposed) ? proposed : Value;
    DecreaseButton.IsEnabled = basis > Minimum; IncreaseButton.IsEnabled = basis < Maximum;
  }
  private bool IsSliderSource(DependencyObject? source)
  {
    while (source is not null)
    {
      if (ReferenceEquals(source, Slider)) return true;
      source = source is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
    }
    return false;
  }
}

internal sealed class GroupDropAdorner : System.Windows.Documents.Adorner
{
  private readonly bool _after;
  public GroupDropAdorner(UIElement row, bool after) : base(row)
  { _after = after; IsHitTestVisible = false; }

  protected override void OnRender(System.Windows.Media.DrawingContext context)
  {
    var brush = (AdornedElement as FrameworkElement)?.TryFindResource("ProgressBrush") as System.Windows.Media.Brush
      ?? System.Windows.Media.Brushes.DodgerBlue;
    var bounds = new WpfRect(new WpfPoint(1, 1), new WpfSize(Math.Max(0, ActualWidth - 2), Math.Max(0, ActualHeight - 2)));
    context.DrawRoundedRectangle(null, new System.Windows.Media.Pen(brush, 1) { DashStyle = System.Windows.Media.DashStyles.Dash }, bounds, 5, 5);
    var y = _after ? bounds.Bottom : bounds.Top;
    context.DrawLine(new System.Windows.Media.Pen(brush, 3), new WpfPoint(bounds.Left, y), new WpfPoint(bounds.Right, y));
  }
}

public sealed class InlineTextCommittedEventArgs(string originalText, string newText) : EventArgs
{
  public string OriginalText { get; } = originalText;
  public string NewText { get; } = newText;
  public bool Cancel { get; set; }
}

public sealed class InlineEditText : System.Windows.Controls.UserControl
{
  public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string),
    typeof(InlineEditText), new PropertyMetadata(string.Empty, DisplayChanged));
  public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(nameof(Suffix), typeof(string),
    typeof(InlineEditText), new PropertyMetadata(string.Empty, DisplayChanged));
  public static readonly DependencyProperty IsEditableProperty = DependencyProperty.Register(nameof(IsEditable), typeof(bool),
    typeof(InlineEditText), new PropertyMetadata(true));
  public static readonly DependencyProperty TextAlignmentProperty = DependencyProperty.Register(nameof(TextAlignment), typeof(TextAlignment),
    typeof(InlineEditText), new PropertyMetadata(TextAlignment.Left));
  public static readonly DependencyProperty IsDoubleClickRequiredProperty = DependencyProperty.Register(nameof(IsDoubleClickRequired),
    typeof(bool), typeof(InlineEditText), new PropertyMetadata(true));
  private readonly TextBlock _display;
  private readonly WpfTextBox _editor;
  private bool _editing;
  private bool _committing;
  private string _originalText = string.Empty;
  public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
  public string Suffix { get => (string)GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }
  public bool IsEditable { get => (bool)GetValue(IsEditableProperty); set => SetValue(IsEditableProperty, value); }
  public TextAlignment TextAlignment { get => (TextAlignment)GetValue(TextAlignmentProperty); set => SetValue(TextAlignmentProperty, value); }
  public bool IsDoubleClickRequired { get => (bool)GetValue(IsDoubleClickRequiredProperty); set => SetValue(IsDoubleClickRequiredProperty, value); }
  internal WpfTextBox Editor => _editor;
  public bool IsEditing => _editing;
  public event EventHandler<InlineTextCommittedEventArgs>? TextCommitted;

  public InlineEditText()
  {
    SetResourceReference(ForegroundProperty, "TextBrush");
    var root = new Grid();
    _display = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    _editor = new WpfTextBox { Visibility = Visibility.Collapsed, VerticalContentAlignment = VerticalAlignment.Center,
      Padding = new Thickness(4, 1, 4, 1), MinWidth = 24 };
    _display.SetBinding(TextBlock.TextAlignmentProperty, new System.Windows.Data.Binding(nameof(TextAlignment)) { Source = this });
    _editor.SetBinding(WpfTextBox.TextAlignmentProperty, new System.Windows.Data.Binding(nameof(TextAlignment)) { Source = this });
    _display.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = this });
    _display.SetBinding(TextBlock.FontSizeProperty, new System.Windows.Data.Binding(nameof(FontSize)) { Source = this });
    _display.SetBinding(TextBlock.FontWeightProperty, new System.Windows.Data.Binding(nameof(FontWeight)) { Source = this });
    root.Children.Add(_display);
    root.Children.Add(_editor);
    Content = root;
    _display.MouseLeftButtonDown += (_, args) =>
    {
      if (!IsDoubleClickRequired || args.ClickCount >= 2)
      {
        BeginEdit();
        if (_editing) args.Handled = true;
      }
    };
    _editor.PreviewKeyDown += EditorKeyDown;
    _editor.LostKeyboardFocus += (_, _) => CommitEdit();
  }

  public void BeginEdit()
  {
    if (!IsEditable || _editing) return;
    _editing = true;
    _originalText = Text;
    _editor.Text = Text;
    _display.Visibility = Visibility.Collapsed;
    _editor.Visibility = Visibility.Visible;
    _editor.Focus();
    _editor.SelectAll();
  }
  public bool CommitEdit()
  {
    if (!_editing) return true;
    if (_committing) return false;
    var proposed = _editor.Text.Trim();
    if (proposed != _originalText)
    {
      var args = new InlineTextCommittedEventArgs(_originalText, proposed);
      _committing = true;
      try { TextCommitted?.Invoke(this, args); }
      finally { _committing = false; }
      // Validation may reject a value without stealing focus. Keep the typed
      // text visible so Apply cannot silently fall back to the previous value.
      if (args.Cancel) return false;
    }
    EndEdit();
    return true;
  }
  public void CancelEdit()
  {
    if (_editing) EndEdit();
  }
  private void EndEdit()
  {
    _editing = false;
    _editor.Visibility = Visibility.Collapsed;
    _display.Visibility = Visibility.Visible;
    UpdateDisplay();
  }
  private void EditorKeyDown(object sender, WpfKeyEventArgs args)
  {
    if (args.Key == Key.Enter) { CommitEdit(); args.Handled = true; }
    else if (args.Key == Key.Escape) { CancelEdit(); args.Handled = true; }
  }
  private static void DisplayChanged(DependencyObject dependency, DependencyPropertyChangedEventArgs _) =>
    ((InlineEditText)dependency).UpdateDisplay();
  private void UpdateDisplay() { if (_display is not null) _display.Text = Text + Suffix; }
}

public sealed class BooleanVisibilityConverter : IValueConverter
{
  public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
  {
    var visible = value is true;
    if (parameter as string == "Invert") visible = !visible;
    return visible ? Visibility.Visible : Visibility.Collapsed;
  }
  public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
    throw new NotSupportedException();
}
