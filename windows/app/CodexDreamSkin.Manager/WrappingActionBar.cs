using System.Windows;
using Size = System.Windows.Size;

namespace CodexDreamSkin.Manager;

// Leading fields keep their requested widths. Trailing actions share the right
// edge, wrapping as a group when the user narrows a pane.
public sealed class WrappingActionBar : System.Windows.Controls.Panel
{
  public static readonly DependencyProperty LeadingCountProperty = DependencyProperty.Register(nameof(LeadingCount),
    typeof(int), typeof(WrappingActionBar), new FrameworkPropertyMetadata(3, FrameworkPropertyMetadataOptions.AffectsMeasure),
    value => (int)value >= 0);
  public int LeadingCount { get => (int)GetValue(LeadingCountProperty); set => SetValue(LeadingCountProperty, value); }
  private const double Gap = 8;

  protected override Size MeasureOverride(Size availableSize)
  {
    foreach (UIElement child in InternalChildren)
      child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
    return LayoutItems(availableSize.Width, arrange: false);
  }

  protected override Size ArrangeOverride(Size finalSize)
  {
    LayoutItems(finalSize.Width, arrange: true);
    return finalSize;
  }

  private Size LayoutItems(double offeredWidth, bool arrange)
  {
    var widths = new double[InternalChildren.Count];
    var lefts = new double[widths.Length];
    var leadingCount = Math.Min(LeadingCount, widths.Length);
    for (var i = 0; i < widths.Length; i++)
    {
      var item = (FrameworkElement)InternalChildren[i];
      var preferred = i < leadingCount && double.IsFinite(item.MaxWidth)
        ? item.MaxWidth + item.Margin.Left + item.Margin.Right : item.DesiredSize.Width;
      widths[i] = Math.Min(preferred, offeredWidth);
    }
    var requested = widths.Sum() + Gap;
    var width = double.IsPositiveInfinity(offeredWidth) ? requested : offeredWidth;
    double x = 0, top = 0, rowHeight = 0;
    int rowStart = 0;

    void EndRow(int end)
    {
      if (arrange)
        for (int i = rowStart; i < end; i++)
          InternalChildren[i].Arrange(new Rect(lefts[i], top, widths[i], rowHeight));
      top += rowHeight;
      rowStart = end;
      x = rowHeight = 0;
    }
    void Place(int i)
    {
      var item = InternalChildren[i];
      lefts[i] = x;
      x += widths[i];
      rowHeight = Math.Max(rowHeight, item.DesiredSize.Height);
    }
    for (var i = 0; i < leadingCount; i++)
    {
      if (x > 0 && x + widths[i] > width) EndRow(i);
      Place(i);
    }
    var actionsWidth = widths.Skip(leadingCount).Sum();
    if (x > 0 && x + Gap + actionsWidth > width) EndRow(leadingCount);
    x = Math.Max(x, width - actionsWidth);
    for (var i = leadingCount; i < widths.Length; i++)
    {
      if (actionsWidth > width)
      {
        if (i > leadingCount) EndRow(i);
        x = width - widths[i];
      }
      Place(i);
    }
    EndRow(widths.Length);
    return new Size(Math.Min(requested, width), top);
  }
}
