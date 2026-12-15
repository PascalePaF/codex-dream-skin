using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal sealed record SettingsNavigationEntry(string Label, Wpf.FrameworkElement Heading);

public partial class ManagerWindow
{
  private enum SidebarTab { Workspace, Settings, Statusbar }
  private sealed record SidebarLocation(SidebarTab Tab, int Section = 0, double OffsetWithinSection = 0);
  private readonly List<SidebarLocation> _sidebarHistory = new();
  private SidebarTab _settingsTab = SidebarTab.Settings;
  private int _navigationRequest;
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
      new SettingsNavigationEntry("Codex 状态栏", SettingsStatusbarHeading),
      new SettingsNavigationEntry("定时壁纸", SettingsScheduleHeading),
      new SettingsNavigationEntry("配置迁移", SettingsMigrationHeading),
      new SettingsNavigationEntry("已保存主题", SettingsThemesHeading),
    };
    SettingsOutline.ItemsSource = _settingsSections;
    SelectSettingsOutline(0);
    // A ListBox can select a row on right-button down or keyboard focus before
    // the context-menu handler runs and before the view model can leave Settings.
    GroupsList.PreviewMouseRightButtonDown += (_, args) => { if (!CanLeaveSettings()) args.Handled = true; };
    GroupsList.PreviewGotKeyboardFocus += (_, args) => { if (!CanLeaveSettings()) args.Handled = true; };
  }

  private bool CanLeaveSettings() => !_viewModel.IsSettingsPage || CommitSettingsEditors();

  private bool TryShowLibrary()
  {
    if (!CanLeaveSettings()) return false;
    SetExpandedPreview(false);
    _viewModel.IsSettingsPage = false;
    return true;
  }

  private void OnSettings(object sender, Wpf.RoutedEventArgs args) => OpenSettingsTab(SidebarTab.Settings);
  private void OnStatusbarTab(object sender, Wpf.RoutedEventArgs args) => OpenSettingsTab(SidebarTab.Statusbar);

  private SidebarLocation CurrentSidebarLocation()
  {
    if (!_viewModel.IsSettingsPage) return new(SidebarTab.Workspace);
    return new(_settingsTab, _settingsSectionIndex,
      Math.Max(0, SettingsScroll.VerticalOffset - SettingsHeadingOffset(_settingsSectionIndex) + 12));
  }

  private void OpenSettingsTab(SidebarTab target, int? section = null)
  {
    var current = CurrentSidebarLocation();
    if (current.Tab == target && section is null) { GoBackFromSettings(); return; }
    if (current.Tab != SidebarTab.Workspace && !CommitSettingsEditors()) return;
    var previous = _sidebarHistory.FindLastIndex(location => location.Tab == target);
    var destination = new SidebarLocation(target, target == SidebarTab.Statusbar
      ? Array.FindIndex(_settingsSections, entry => entry.Heading == SettingsStatusbarHeading) : 0);
    if (current.Tab != target)
    {
      if (previous >= 0)
      {
        destination = _sidebarHistory[previous];
        _sidebarHistory.RemoveRange(previous, _sidebarHistory.Count - previous);
      }
      else _sidebarHistory.Add(current);
    }
    ShowSidebarLocation(section is int index ? new(target, index) : destination);
  }

  private void GoBackFromSettings()
  {
    if (!CommitSettingsEditors()) return;
    var previous = _sidebarHistory.Count - 1;
    if (previous < 0) { _viewModel.IsSettingsPage = false; return; }
    var destination = _sidebarHistory[previous];
    _sidebarHistory.RemoveAt(previous);
    ShowSidebarLocation(destination);
  }

  private void ShowSidebarLocation(SidebarLocation location)
  {
    if (location.Tab == SidebarTab.Workspace) { _viewModel.IsSettingsPage = false; return; }
    _settingsTab = location.Tab;
    _viewModel.IsSettingsPage = true;
    RefreshSidebarSelection();
    var request = ++_navigationRequest;
    // Allow the previously collapsed settings viewport to acquire its new size.
    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
    {
      if (_disposed || request != _navigationRequest || !_viewModel.IsSettingsPage) return;
      if (NavigateSettingsSection(location.Section) && location.OffsetWithinSection > 0)
        SettingsScroll.ScrollToVerticalOffset(Math.Max(0, SettingsHeadingOffset(location.Section) - 12 + location.OffsetWithinSection));
    }));
  }

  private void RefreshSidebarSelection()
  {
    SettingsButton.Tag = _viewModel.IsSettingsPage && _settingsTab == SidebarTab.Settings ? "selected" : null;
    StatusbarTabButton.Tag = _viewModel.IsSettingsPage && _settingsTab == SidebarTab.Statusbar ? "selected" : null;
  }

  private void ClearSidebarNavigation()
  {
    _sidebarHistory.Clear();
    _settingsTab = SidebarTab.Settings;
    _navigationRequest++;
  }

  private void OnSettingsSectionChanged(object sender, Controls.SelectionChangedEventArgs args)
  {
    if (_syncingSettingsOutline || _settingsSections.Length == 0) return;
    var target = SettingsOutline.SelectedIndex;
    if (!NavigateSettingsSection(target)) SelectSettingsOutline(_settingsSectionIndex);
  }

  internal bool NavigateSettingsSection(int index)
  {
    if (_disposed || index < 0 || index >= _settingsSections.Length || !CommitSettingsEditors()) return false;
    SettingsScroll.UpdateLayout();
    UpdateSettingsEndSpacing();
    SettingsScroll.UpdateLayout();
    SelectSettingsOutline(index);
    SettingsScroll.ScrollToVerticalOffset(Math.Max(0, SettingsHeadingOffset(index) - 12));
    return true;
  }

  private bool CommitSettingsEditors()
  {
    // Do not move an unfinished numeric edit out of view. Valid entered values
    // are committed by the same controls as Enter; invalid values remain editable.
    foreach (var editor in EnumerateVisuals(SettingsContents).OfType<DraftNumberSlider>())
    {
      editor.CompleteEditingGesture();
      if (!editor.CommitEdit()) { editor.BringIntoView(); return false; }
    }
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
