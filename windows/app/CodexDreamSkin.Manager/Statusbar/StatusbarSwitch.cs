using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Media;
using Input = System.Windows.Input;

namespace CodexDreamSkin.Manager;

// Keep native CheckBox focus, Space and UI Automation. Only the track needs drag handling.
public sealed class StatusbarSwitch : System.Windows.Controls.CheckBox
{
  private FrameworkElement? _track;
  private TranslateTransform? _knob;
  private double? _down;
  private bool _dragging;
  private const double Travel = 24;

  public override void OnApplyTemplate()
  {
    base.OnApplyTemplate();
    _track = GetTemplateChild("Track") as FrameworkElement;
    _knob = new TranslateTransform();
    if (GetTemplateChild("Knob") is FrameworkElement knob) knob.RenderTransform = _knob;
  }

  protected override void OnMouseLeftButtonDown(Input.MouseButtonEventArgs e)
  {
    if (_track?.IsMouseOver != true || !CaptureMouse()) { base.OnMouseLeftButtonDown(e); return; }
    Focus();
    _down = e.GetPosition(_track).X;
    _dragging = false;
    e.Handled = true;
  }

  protected override void OnMouseMove(Input.MouseEventArgs e)
  {
    if (_down is not { } down || _knob == null) { base.OnMouseMove(e); return; }
    double x = e.GetPosition(_track).X;
    if (!_dragging && Math.Abs(x - down) < SystemParameters.MinimumHorizontalDragDistance) return;
    _dragging = true;
    _knob.BeginAnimation(TranslateTransform.XProperty, null);
    _knob.X = Math.Clamp(x - 15, 0, Travel) - (IsChecked == true ? Travel : 0);
    e.Handled = true;
  }

  protected override void OnMouseLeftButtonUp(Input.MouseButtonEventArgs e)
  {
    if (_down == null || _track == null) { base.OnMouseLeftButtonUp(e); return; }
    bool toggle = _dragging ? (e.GetPosition(_track).X >= _track.ActualWidth / 2) != IsChecked : IsMouseOver;
    double position = (_knob?.X ?? 0) + (IsChecked == true ? Travel : 0);
    ReleaseMouseCapture();
    if (toggle) OnClick();
    if (_dragging) Slide(position - (IsChecked == true ? Travel : 0));
    e.Handled = true;
  }

  protected override void OnLostMouseCapture(Input.MouseEventArgs e)
  {
    _down = null;
    if (_knob != null) _knob.X = 0;
    base.OnLostMouseCapture(e);
  }

  protected override void OnToggle()
  {
    bool? previous = IsChecked;
    base.OnToggle();
    if (IsChecked != previous) Slide(IsChecked == true ? -Travel : Travel);
  }

  private void Slide(double from)
  {
    if (_knob == null || !SystemParameters.ClientAreaAnimation) return;
    _knob.BeginAnimation(TranslateTransform.XProperty,
      new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop, DecelerationRatio = 1 });
  }
}
