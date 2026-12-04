using System.Windows.Automation;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Wpf = System.Windows;

namespace CodexDreamSkin.Manager;

internal static class ManagerA15AppearanceSelfTest
{
  internal static void Run()
  {
    var report = new List<string>();
    try
    {
      var root = new Controls.Grid { UseLayoutRounding = true, SnapsToDevicePixels = true };
      root.Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary {
        Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative)
      });
      var theme = new ManagerTheme(false);
      theme.Register(root.Resources);
      var bar = new WrappingActionBar { LeadingCount = 2, VerticalAlignment = Wpf.VerticalAlignment.Top };
      root.Children.Add(bar);
      var fit = Field("壁纸适配", "填充");
      var mode = Field("显示优化", "原始");
      var pause = new Controls.Button { Content = "暂停 / 恢复", Height = 34, Margin = new Wpf.Thickness(0, 0, 8, 4), VerticalAlignment = Wpf.VerticalAlignment.Bottom };
      var apply = new Controls.Button { Content = "应用", MinWidth = 76, Height = 34, Margin = new Wpf.Thickness(0, 0, 0, 4), VerticalAlignment = Wpf.VerticalAlignment.Bottom };
      bar.Children.Add(pause);
      bar.Children.Add(apply);
      foreach (var palette in new[] { ManagerTheme.ClassicId, ManagerTheme.WinterId })
        foreach (var light in new[] { true, false })
        {
          theme.Apply(light, palette);
          foreach (var scale in new[] { 1d, 1.25, 1.5, 2d })
          {
            Media.VisualTreeHelper.SetRootDpi(root, new Wpf.DpiScale(scale, scale));
            foreach (var width in new[] { 640, 350, 230, 170 })
            {
              var size = new Wpf.Size(width, 360);
              root.Measure(size);
              root.Arrange(new Wpf.Rect(size));
              root.UpdateLayout();
              foreach (var box in new[] { fit, mode })
              {
                box.ApplyTemplate();
                var chevron = (Wpf.Shapes.Path)box.Template.FindName("DropChevron", box);
                var text = (Controls.ContentPresenter)box.Template.FindName("SelectionPresenter", box);
                var arrow = Bounds(chevron, box);
                var value = Bounds(text, box);
                var ink = (Media.SolidColorBrush)chevron.Stroke;
                var expected = (Media.SolidColorBrush)root.FindResource("MutedBrush");
                Require(Math.Abs(arrow.Top + arrow.Height / 2 - box.ActualHeight / 2) <= 1 &&
                  Math.Abs(box.ActualWidth - arrow.Left - arrow.Width / 2 - 16) <= 1.2 && value.Right <= arrow.Left &&
                  ink.Color == expected.Color && !string.IsNullOrWhiteSpace(AutomationProperties.GetName(box)),
                  $"Selector text, arrow or theme does not align at {width} DIP / {scale:P0}.");
              }
              var controls = new Wpf.FrameworkElement[] { fit, mode, pause, apply }.Select(child => Bounds(child, bar)).ToArray();
              Require(controls.All(rect => rect.Left >= -1 && rect.Right <= width + 1 && rect.Height >= 32) &&
                Math.Abs(controls[0].Width - controls[1].Width) <= 1 && Math.Abs(controls[^1].Right - width) <= 1,
                "Responsive toolbar clipped a field or displaced the rightmost action.");
              for (int i = 0; i < controls.Length; i++)
                foreach (var other in controls.Skip(i + 1))
                {
                  var overlap = Wpf.Rect.Intersect(controls[i], other);
                  Require(overlap.IsEmpty || overlap.Width < 1 || overlap.Height < 1, "Two responsive toolbar controls overlap.");
                }
              if (width == 640) Require(controls.All(rect => Math.Abs(rect.Bottom - controls[0].Bottom) <= 1), "Wide toolbar baselines differ.");
            }
          }
        }
      report.Add("PASS selector value and vector chevron, no overlap, four palettes at 100/125/150/200% scaling");
      report.Add("PASS equal field widths, bottom-aligned commands and right-aligned Apply at 640/350/230/170 DIP");

      var minimum = new Wpf.Size(1040, 680);
      var compact = new Wpf.Rect(0, 0, 960, 500);
      var previousScreen = new Wpf.Rect(1300, 70, 1320, 840);
      Require(ManagerWindow.ExpandedBounds(previousScreen, compact, 0, minimum) == compact &&
        ManagerWindow.ExpandedBounds(previousScreen, compact, 328, minimum) == compact &&
        ManagerWindow.ExpandedBounds(previousScreen, compact, 284, minimum) == compact,
        "Starting or restoring a drawer on a 200% display put part of the manager off screen.");
      var wide = new Wpf.Rect(-1920, 0, 1920, 1040);
      var small = ManagerWindow.ExpandedBounds(new Wpf.Rect(70, 40, 850, 510), wide, 0, minimum);
      var known = new Wpf.Rect(-1630, 100, 1320, 840);
      var centered = ManagerWindow.ExpandedBounds(new Wpf.Rect(double.NaN, double.NaN, 1320, 840), wide, 0, minimum);
      Require(wide.Contains(small) && small.Size == minimum &&
        ManagerWindow.ExpandedBounds(known, wide, 0, minimum) == known &&
        centered == new Wpf.Rect(-1620, 100, 1320, 840),
        "Restoring on a second monitor lost work-area bounds, the normal minimum, or the user's valid position.");
      var scaled = new Wpf.Rect(new Wpf.Point(1366 / 1.5, 0), new Wpf.Point(2966 / 1.5, 720));
      Require(ManagerWindow.ExpandedBounds(previousScreen, scaled, 328, minimum) == scaled,
        "A fractional-DPI monitor produced invalid clamp limits for a full-width window.");
      report.Add("PASS compact display startup, both drawer footprints and monitor changes retain reachable window bounds");

      Controls.ComboBox Field(string label, string value)
      {
        var field = new Controls.StackPanel { MaxWidth = 124, Margin = new Wpf.Thickness(0, 0, 8, 4), VerticalAlignment = Wpf.VerticalAlignment.Bottom };
        field.Children.Add(new Controls.TextBlock { Text = label, Margin = new Wpf.Thickness(0, 0, 0, 6) });
        var selector = new Controls.ComboBox { ItemsSource = new[] { value }, SelectedIndex = 0 };
        AutomationProperties.SetName(selector, label);
        field.Children.Add(selector);
        bar.Children.Add(field);
        return selector;
      }
    }
    catch (Exception ex) { report.Add("FAIL " + ex); throw; }
    finally { File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a15-appearance-self-test.log"), report); }
  }

  private static Wpf.Rect Bounds(Wpf.FrameworkElement item, Media.Visual parent) =>
    item.TransformToAncestor(parent).TransformBounds(new Wpf.Rect(item.RenderSize));

  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
