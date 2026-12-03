using Wpf = System.Windows;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

// Original static vectors only: no bitmap assets, timers, rendering loop or
// native windows. Parent layouts may place this behind content as an overlay.
public sealed class WinterThemeDecoration : Wpf.FrameworkElement
{
  public static readonly Wpf.DependencyProperty ThemeIdProperty = Wpf.DependencyProperty.Register(nameof(ThemeId), typeof(string),
    typeof(WinterThemeDecoration), new Wpf.FrameworkPropertyMetadata("classic", Wpf.FrameworkPropertyMetadataOptions.AffectsRender));
  public static readonly Wpf.DependencyProperty IsLightThemeProperty = Wpf.DependencyProperty.Register(nameof(IsLightTheme), typeof(bool),
    typeof(WinterThemeDecoration), new Wpf.FrameworkPropertyMetadata(false, Wpf.FrameworkPropertyMetadataOptions.AffectsRender));
  public static readonly Wpf.DependencyProperty IsSidebarProperty = Wpf.DependencyProperty.Register(nameof(IsSidebar), typeof(bool),
    typeof(WinterThemeDecoration), new Wpf.FrameworkPropertyMetadata(false, Wpf.FrameworkPropertyMetadataOptions.AffectsRender));
  public string ThemeId { get => (string)GetValue(ThemeIdProperty); set => SetValue(ThemeIdProperty, value); }
  public bool IsLightTheme { get => (bool)GetValue(IsLightThemeProperty); set => SetValue(IsLightThemeProperty, value); }
  public bool IsSidebar { get => (bool)GetValue(IsSidebarProperty); set => SetValue(IsSidebarProperty, value); }

  public WinterThemeDecoration()
  { IsHitTestVisible = false; Focusable = false; ClipToBounds = true; SnapsToDevicePixels = true; }

  protected override Media.HitTestResult? HitTestCore(Media.PointHitTestParameters hitTestParameters) => null;

  protected override void OnRender(Media.DrawingContext drawingContext)
  {
    base.OnRender(drawingContext);
    if (ManagerTheme.NormalizeThemeId(ThemeId) != ManagerTheme.WinterId || ActualWidth <= 0 || ActualHeight <= 0) return;
    var stroke = TryFindResource("ThemeDecorationBrush") as Media.Brush ??
      new Media.SolidColorBrush(IsLightTheme ? Media.Color.FromArgb(102, 120, 175, 203) : Media.Color.FromArgb(98, 154, 215, 245));
    var soft = TryFindResource("ThemeDecorationSoftBrush") as Media.Brush ??
      new Media.SolidColorBrush(IsLightTheme ? Media.Color.FromArgb(34, 122, 185, 223) : Media.Color.FromArgb(36, 86, 159, 204));
    Draw(drawingContext, new Wpf.Size(ActualWidth, ActualHeight), IsSidebar, stroke, soft);
  }

  internal static void Draw(Media.DrawingContext context, Wpf.Size size, bool sidebar, Media.Brush stroke, Media.Brush soft)
  {
    if (size.Width <= 0 || size.Height <= 0) return;
    context.PushClip(new Media.RectangleGeometry(new Wpf.Rect(size)));
    var pen = new Media.Pen(stroke, 1); pen.Freeze();
    if (sidebar)
    {
      Crystal(context, soft, new(size.Width - 70, 0), new(size.Width, 0), new(size.Width, 145));
      Crystal(context, soft, new(0, Math.Max(0, size.Height - 130)), new(0, size.Height), new(78, size.Height));
      Snowflake(context, pen, size.Width * .82, 54, 17);
      Snowflake(context, pen, size.Width * .64, 106, 7);
      Snowflake(context, pen, size.Width * .13, Math.Max(170, size.Height - 55), 11);
      context.DrawEllipse(stroke, null, new Wpf.Point(size.Width * .9, 96), 1.5, 1.5);
    }
    else
    {
      Crystal(context, soft, new(size.Width - 150, 0), new(size.Width - 28, 0), new(size.Width - 56, Math.Min(100, size.Height)));
      Crystal(context, soft, new(size.Width - 70, 0), new(size.Width, 0), new(size.Width, Math.Min(134, size.Height)));
      Snowflake(context, pen, size.Width - 66, 39, 22);
      Snowflake(context, pen, size.Width - 143, 20, 9);
      Snowflake(context, pen, size.Width - 190, 65, 6);
      Snowflake(context, pen, size.Width * .56, 15, 7);
      context.DrawEllipse(stroke, null, new Wpf.Point(size.Width - 109, 83), 1.4, 1.4);
      context.DrawEllipse(stroke, null, new Wpf.Point(size.Width - 226, 28), 1, 1);
    }
    context.Pop();
  }

  private static void Crystal(Media.DrawingContext context, Media.Brush brush, Wpf.Point a, Wpf.Point b, Wpf.Point c)
  {
    var geometry = new Media.StreamGeometry();
    using (var path = geometry.Open())
    { path.BeginFigure(a, true, true); path.LineTo(b, true, false); path.LineTo(c, true, false); }
    geometry.Freeze(); context.DrawGeometry(brush, null, geometry);
  }

  private static void Snowflake(Media.DrawingContext context, Media.Pen pen, double x, double y, double radius)
  {
    for (var spoke = 0; spoke < 6; spoke++)
    {
      var angle = spoke * Math.PI / 3 - Math.PI / 2;
      var dx = Math.Cos(angle); var dy = Math.Sin(angle);
      context.DrawLine(pen, new Wpf.Point(x, y), new Wpf.Point(x + dx * radius, y + dy * radius));
      var branch = radius * .57; var reach = radius * .23;
      for (var side = -1; side <= 1; side += 2)
        context.DrawLine(pen, new Wpf.Point(x + dx * branch, y + dy * branch),
          new Wpf.Point(x + dx * (branch - reach) - dy * reach * side, y + dy * (branch - reach) + dx * reach * side));
    }
  }
}
