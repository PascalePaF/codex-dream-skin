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

      CheckWindowPlacement();
      report.Add("PASS saved normal size, maximized state, negative-origin and mixed-DPI displays, compact desktop and A14 settings preservation");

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

  private static void CheckWindowPlacement()
  {
    var wide = new Rectangle(-2560, 40, 2560, 1400);
    var first = ManagerWindowPlacement.DefaultFor("left", wide, 1, 1560, 840);
    var firstBounds = first.Fit(wide, 1, 1040, 680);
    Require(wide.Contains(firstBounds) && firstBounds.Size == new Size(2150, 1176), "First run did not use the wide work area.");
    var exact = new Rectangle(-2400, 170, 1350, 915);
    var saved = ManagerWindowPlacement.Capture("left", exact, wide, 1.25);
    Require(saved.IsValid && saved.Fit(wide, 1.25, 800, 500) == exact, "Normal bounds did not round-trip at 125%.");
    var compact = new Rectangle(0, 32, 1920, 1000);
    Require(saved.Fit(compact, 2, 1040, 680) == compact, "Reopening on a 200% screen lost a window edge.");
    var fractional = new Rectangle(1366, 0, 1600, 1080);
    Require(fractional.Contains(saved.Fit(fractional, 1.5, 1040, 680)), "Restore on a 150% display exceeded the work area.");
    Require(!(saved with { Height = -1 }).IsValid && !(saved with { HorizontalAnchor = double.NaN }).IsValid,
      "Invalid optional placement could be restored.");

    var path = Path.Combine(Path.GetTempPath(), "codex-a15-window-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
      var store = new SettingsStore(path);
      File.WriteAllText(path, """{"SidebarFraction":0.23,"LibraryFraction":0.59,"StartWithWindows":true,"FixtureExtra":"keep"}""");
      var settings = store.Load();
      Require(settings.WindowPlacement is null, "A14 settings should start with the default window.");
      settings.WindowPlacement = saved with { Maximized = true };
      store.Save(settings);
      var restored = new SettingsStore(path).Load();
      Require(restored.WindowPlacement == settings.WindowPlacement && restored.SidebarFraction == .23 && restored.LibraryFraction == .59 &&
        restored.StartWithWindows && restored.ExtensionData?["FixtureExtra"].GetString() == "keep",
        "Saving maximized or normal geometry changed existing library settings.");
    }
    finally { SettingsStore.EnsureNoReparsePoints(path); File.Delete(path); }
  }

  private static Wpf.Rect Bounds(Wpf.FrameworkElement item, Media.Visual parent) =>
    item.TransformToAncestor(parent).TransformBounds(new Wpf.Rect(item.RenderSize));

  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
