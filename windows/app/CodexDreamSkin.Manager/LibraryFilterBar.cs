using System.Windows;
using Size = System.Windows.Size;

namespace CodexDreamSkin.Manager;

// Selectors keep enough room for their longest option. Actions stay at the
// right edge of the pane, moving onto another line when the splitter narrows it.
public sealed class LibraryFilterBar : System.Windows.Controls.Panel
{
  private const int SelectorCount = 3;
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
    for (var i = 0; i < widths.Length; i++)
    {
      var item = (FrameworkElement)InternalChildren[i];
      var preferred = i < SelectorCount ? item.MaxWidth + item.Margin.Left + item.Margin.Right : item.DesiredSize.Width;
      widths[i] = Math.Min(preferred, offeredWidth);
    }
    var requested = widths.Sum() + Gap;
    var width = double.IsPositiveInfinity(offeredWidth) ? requested : offeredWidth;
    double x = 0, top = 0, rowHeight = 0;

    void NextLine()
    {
      top += rowHeight;
      x = rowHeight = 0;
    }
    void Place(int i)
    {
      var item = InternalChildren[i];
      if (arrange) item.Arrange(new Rect(x, top, widths[i], item.DesiredSize.Height));
      x += widths[i];
      rowHeight = Math.Max(rowHeight, item.DesiredSize.Height);
    }
    for (var i = 0; i < Math.Min(SelectorCount, widths.Length); i++)
    {
      if (x > 0 && x + widths[i] > width) NextLine();
      Place(i);
    }
    var actionsWidth = widths.Skip(SelectorCount).Sum();
    if (x + Gap + actionsWidth > width) NextLine();
    x = Math.Max(x, width - actionsWidth);
    for (var i = SelectorCount; i < widths.Length; i++)
    {
      if (actionsWidth > width)
      {
        if (i > SelectorCount) NextLine();
        x = width - widths[i];
      }
      Place(i);
    }
    return new Size(Math.Min(requested, width), top + rowHeight);
  }
}
