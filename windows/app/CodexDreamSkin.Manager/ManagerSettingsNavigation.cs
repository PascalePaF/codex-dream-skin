using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal sealed record SettingsNavigationEntry(string Label, Wpf.FrameworkElement Heading);

public partial class ManagerWindow
{
  private SettingsNavigationEntry[] _settingsSections = Array.Empty<SettingsNavigationEntry>();
  private bool _syncingSettingsOutline, _settingsScrollUpdateQueued;
  private int _settingsSectionIndex;
  internal IReadOnlyList<SettingsNavigationEntry> SettingsNavigationEntries => _settingsSections;
  internal int SettingsSectionIndex => _settingsSectionIndex;

  private void InitializeSettingsNavigation()
  {
    _settingsSections = new[] {
      new SettingsNavigationEntry("自动生成", SettingsGenerationHeading),
      new SettingsNavigationEntry("性能控制", SettingsPerformanceHeading),
      new SettingsNavigationEntry("缓存管理", SettingsCacheHeading),
      new SettingsNavigationEntry("软件更新", SettingsUpdateHeading),
      new SettingsNavigationEntry("壁纸库", SettingsLibraryHeading),
      new SettingsNavigationEntry("管理器", SettingsManagerHeading),
      new SettingsNavigationEntry("已保存主题", SettingsThemesHeading),
    };
    SettingsOutline.ItemsSource = _settingsSections;
    SelectSettingsOutline(0);
  }

  private void OnSettingsSectionChanged(object sender, Controls.SelectionChangedEventArgs args)
  {
    if (_syncingSettingsOutline || _settingsSections.Length == 0) return;
    var target = SettingsOutline.SelectedIndex;
    if (!NavigateSettingsSection(target)) SelectSettingsOutline(_settingsSectionIndex);
  }

  internal bool NavigateSettingsSection(int index)
  {
    if (_disposed || index < 0 || index >= _settingsSections.Length) return false;
    // Do not move an unfinished numeric edit out of view. Valid entered values
    // are committed by the same controls as Enter; invalid values remain editable.
    foreach (var editor in EnumerateVisuals(SettingsContents).OfType<DraftNumberSlider>())
    {
      editor.CompleteEditingGesture();
      if (!editor.CommitEdit()) return false;
    }
    SettingsScroll.UpdateLayout();
    UpdateSettingsEndSpacing();
    SettingsScroll.UpdateLayout();
    SelectSettingsOutline(index);
    SettingsScroll.ScrollToVerticalOffset(Math.Max(0, SettingsHeadingOffset(index) - 12));
    return true;
  }

  private void SelectSettingsOutline(int index)
  {
    _settingsSectionIndex = index;
    _syncingSettingsOutline = true;
    try { SettingsOutline.SelectedIndex = index; }
    finally { _syncingSettingsOutline = false; }
  }

  private double SettingsHeadingOffset(int index) =>
    _settingsSections[index].Heading.TransformToAncestor(SettingsContents).Transform(new Wpf.Point()).Y;

  private void OnSettingsScrollChanged(object sender, Controls.ScrollChangedEventArgs args)
  {
    if (!ReferenceEquals(args.OriginalSource, SettingsScroll) || _settingsSections.Length == 0 || _disposed || _settingsScrollUpdateQueued) return;
    _settingsScrollUpdateQueued = true;
    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
    {
      _settingsScrollUpdateQueued = false;
      if (_disposed || SettingsPage.Visibility != Wpf.Visibility.Visible || SettingsScroll.ViewportHeight <= 0) return;
      UpdateSettingsEndSpacing();
      var index = 0;
      for (var candidate = 1; candidate < _settingsSections.Length; candidate++)
      {
        if (SettingsHeadingOffset(candidate) <= SettingsScroll.VerticalOffset + 14) index = candidate;
        else break;
      }
      SelectSettingsOutline(index);
    }));
  }

  private void UpdateSettingsEndSpacing()
  {
    // Leave exactly enough trailing space for the last heading to reach the
    // same reading position as every other category, without an empty extra page.
    var tail = SettingsThemesHeading.ActualHeight + SettingsThemesHeading.Margin.Bottom +
      SavedThemesSection.ActualHeight + SettingsContents.Margin.Bottom + 12;
    var height = Math.Max(0, SettingsScroll.ViewportHeight - tail);
    if (Math.Abs(SettingsEndSpacing.Height - height) > 0.5) SettingsEndSpacing.Height = height;
  }

  private void OnSettingsPageSizeChanged(object sender, Wpf.SizeChangedEventArgs args)
  {
    if (SettingsOutlineColumn is null) return;
    SettingsOutlineColumn.Width = new Wpf.GridLength(args.NewSize.Width < 730 ? 128 : 160);
  }
}
