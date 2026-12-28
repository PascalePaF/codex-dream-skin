using System.ComponentModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfListBoxItem = System.Windows.Controls.ListBoxItem;
using WpfContextMenuEventArgs = System.Windows.Controls.ContextMenuEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfTextBox = System.Windows.Controls.TextBox;
using Forms = System.Windows.Forms;

namespace CodexDreamSkin.Manager;

public partial class ManagerWindow : System.Windows.Window, IDisposable
{
  private readonly ManagerViewModel _viewModel;
  private bool _startHidden;
  private readonly ManagerTrayWindows _trayWindows;
  private readonly bool _enableTray;
  private readonly DispatcherTimer _statusTimer;
  private readonly DispatcherTimer _previewTimer;
  private readonly WallpaperPreviewSurface _previewSurface;
  private readonly OfficialWindowPreview _officialPreview = new();
  private WallpaperCard? _previewCard;
  private CancellationTokenSource? _previewCancellation;
  private long _previewRequest;
  private IReadOnlyCollection<string> _officialPreviewExecutables = Array.Empty<string>();
  private long _officialPreviewRequest;
  private bool _advancedOpen;
  private bool _expandedPreview;
  private readonly double _designMinWidth;
  private readonly double _designMinHeight;
  private readonly ManagerTheme _theme;
  private const string GroupDragFormat = "CodexDreamSkin.LibraryGroup";
  private System.Windows.Point? _groupDragOrigin;
  private string? _dragGroupId;
  private bool _draggingGroup;
  private readonly HashSet<string> _previewExcludedProjects = new(StringComparer.OrdinalIgnoreCase);
  private GroupDropAdorner? _groupDropAdorner;
  private System.Windows.Documents.AdornerLayer? _groupAdornerLayer;
  private Forms.NotifyIcon? _tray;
  private System.Drawing.Icon? _trayIcon;
  private bool _exitRequested;
  private bool _exitReady;
  private bool _disposed;
  internal FrameworkElement RootView => RootGrid;
  internal ManagerViewModel ViewModel => _viewModel;
  internal ManagerTheme Theme => _theme;
  internal Task PreviewReady { get; private set; } = Task.CompletedTask;
  internal bool IsAdvancedOpen => _advancedOpen;
  internal bool IsExpandedPreview => _expandedPreview;
  public static readonly DependencyProperty OfficialPreviewMessageProperty = DependencyProperty.Register(nameof(OfficialPreviewMessage),
    typeof(string), typeof(ManagerWindow), new PropertyMetadata(""));
  public string OfficialPreviewMessage { get => (string)GetValue(OfficialPreviewMessageProperty); private set => SetValue(OfficialPreviewMessageProperty, value); }

  internal ManagerWindow(ManagerViewModel viewModel, bool minimized = false, bool enableTray = true, string? previewCacheRoot = null,
    Action<string>? clipboardWriter = null)
  {
    _viewModel = viewModel; _startHidden = minimized; _enableTray = enableTray;
    _trayWindows = new(this, () => ManagerDialogs.GetOpenImport(viewModel),
      () => _normalPlacement?.Maximized == true);
    _writeClipboardText = clipboardWriter ?? System.Windows.Clipboard.SetText;
    _theme = new ManagerTheme(viewModel.IsLightTheme);
    _previewSurface = previewCacheRoot is null ? new WallpaperPreviewSurface() : new WallpaperPreviewSurface(previewCacheRoot);
    _previewSurface.AllowAudio = false;
    _previewSurface.SetPlaybackPolicy(viewModel.EffectiveLowGpuPlayback, viewModel.AdaptivePlayback);
    InitializeComponent();
    PreviewPresets.CommitEdits = AdvancedPanel.AdvancedPresets.CommitEdits = CommitWallpaperEdits;
    InitializePreviewResources();
    Deactivated += (_, _) => SetComparingOriginal(false);
    RefreshCanvasTools();
    _designMinWidth = MinWidth;
    _designMinHeight = MinHeight;
    InitializeWindowPlacement();
    SmallPreviewHost.Content = _previewSurface;
    _previewSurface.MediaFailed += OnPreviewFailed;
    OfficialPreviewNotice.SetBinding(System.Windows.Controls.TextBlock.TextProperty,
      new System.Windows.Data.Binding(nameof(OfficialPreviewMessage)) { Source = this });
    _theme.Register(this);
    _theme.Register(RootGrid.Resources);
    SetResourceReference(BackgroundProperty, "CanvasBrush");
    SetResourceReference(ForegroundProperty, "TextBrush");
    RootGrid.DataContext = viewModel;
    TrackHistoryGesture(RevealSlider);
    TrackHistoryGesture(ExpandedRevealSlider);
    Title = BrandResources.Name;
    Icon = BrandResources.WindowIcon;
    ModernWindowChrome.Configure(this, resizable: true, captionHeight: 48);
    var caption = ModernWindowChrome.CreateTitleBar(this, $"{BrandResources.Name} · {viewModel.Version}", resizable: true);
    caption.SetResourceReference(System.Windows.Controls.Panel.BackgroundProperty, "CaptionBrush");
    TitleBarHost.Content = caption;
    FitSelector.ItemsSource = ManagerViewModel.FitChoices;
    ExpandedFitSelector.ItemsSource = ManagerViewModel.FitChoices;
    var displayModes = new[] {
      new UiChoice<WallpaperDisplayMode>(WallpaperDisplayMode.Original, "原始"),
      new UiChoice<WallpaperDisplayMode>(WallpaperDisplayMode.DarkWallpaperPriority, "深色界面 · 壁纸优先"),
      new UiChoice<WallpaperDisplayMode>(WallpaperDisplayMode.LightWallpaperPriority, "浅色界面 · 壁纸优先"),
      new UiChoice<WallpaperDisplayMode>(WallpaperDisplayMode.DarkReadingPriority, "深色界面 · 阅读优先"),
      new UiChoice<WallpaperDisplayMode>(WallpaperDisplayMode.LightReadingPriority, "浅色界面 · 阅读优先"),
    };
    DisplayModeSelector.ItemsSource = displayModes;
    ExpandedDisplayModeSelector.ItemsSource = displayModes;
    InitializeLibraryFilters();
    InitializeSettingsNavigation();
    InitializeThumbnailViewport();
    InitializePlaylistPane();
    CardSizeSelector.ItemsSource = new[] { new UiChoice<int>(180, "小"), new UiChoice<int>(226, "中"), new UiChoice<int>(300, "大") };
    CloseBehaviorSelector.ItemsSource = new[] { new UiChoice<bool>(true, "隐藏到托盘"), new UiChoice<bool>(false, "退出管理器") };
    GenerationDurationSelector.ItemsSource = new[] { new UiChoice<int>(5, "5 秒"), new UiChoice<int>(10, "10 秒"),
      new UiChoice<int>(15, "15 秒"), new UiChoice<int>(30, "30 秒") };
    RestorePaneLayout();
    _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
    _statusTimer.Tick += (_, _) =>
    {
      _viewModel.DisplaySession.EnsureSessionNotifications();
      if (_viewModel.UpdateReady) _viewModel.SetUpdateEditorPrompt(PendingEditorPrompt);
      _viewModel.RefreshStatus();
      _ = _viewModel.TickWallpaperScheduleAsync();
      UpdatePreviewPlayback();
    };
    _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
    _previewTimer.Tick += (_, _) => UpdateOfficialPreview();
    _viewModel.PropertyChanged += ViewModelChanged;
    _viewModel.WallpaperSelectionChanging += OnWallpaperSelectionChanging;
    _viewModel.LibraryPageCards.CollectionChanged += WallpapersChanged;
    if (enableTray) CreateTray();
    if (enableTray)
    {
      _viewModel.DisplaySession.Changed += UpdatePreviewVisibility;
      SourceInitialized += (_, _) =>
      {
        if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle) is { } source) _viewModel.DisplaySession.Attach(source);
      };
    }
    Loaded += OnLoaded;
    Closing += OnClosing;
    Closed += (_, _) => Dispose();
    LocationChanged += (_, _) => UpdateOfficialPreview();
    DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
    {
      FitVisibleWindowToWorkArea();
      UpdateOfficialPreview();
    }));
    StateChanged += (_, _) =>
    {
      UpdatePreviewVisibility();
      if (WindowState == WindowState.Normal)
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitVisibleWindowToWorkArea));
    };
    IsVisibleChanged += (_, _) => UpdatePreviewVisibility();
    UpdatePreview();
    UpdateContentVisibility();
    UpdateLibraryEmptyState();
    if (enableTray) _viewModel.InitializeCodexStatusbar();
  }

  private void OnStatusbarChoice(object sender, RoutedEventArgs args) =>
    _viewModel.AnswerStatusbarOffer(ReferenceEquals(sender, EnableStatusbarOffer));

  private async void OnLoaded(object sender, RoutedEventArgs args)
  {
    RestoreWindowPlacement();
    if (_startHidden && _enableTray) HideManager();
    await _viewModel.InitializeAsync();
    if (_disposed) return;
    if (_enableTray)
    {
      _statusTimer.Start();
      _ = _viewModel.TickWallpaperScheduleAsync();
    }
    UpdatePreview();
    UpdatePreviewVisibility();
  }

  internal void ShowManager()
  {
    if (_disposed || _exitRequested) return;
    _startHidden = false;
    _trayWindows.Show();
    FitVisibleWindowToWorkArea();
    UpdatePreview();
  }

  private void HideManager()
  {
    _startHidden = false;
    _previewSurface.Pause();
    HideOfficialPreview();
    _trayWindows.Hide();
  }

  internal async void RequestExit()
  {
    if (_exitRequested || _disposed) return;
    _exitRequested = true;
    OnWallpaperSelectionChanging(this, EventArgs.Empty);
    await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
    try { await _viewModel.StopAutoRenderAsync(); }
    catch (Exception error) { _viewModel.ReportError(error); }
    finally
    {
      _exitReady = true;
      if (!_disposed) Close();
    }
  }

  private void OnClosing(object? sender, CancelEventArgs args)
  {
    FlushWindowPlacement();
    if (_exitReady || _disposed) return;
    args.Cancel = true;
    if (_exitRequested) return;
    if (!_enableTray || !_viewModel.CloseToTray) { RequestExit(); return; }
    HideManager();
  }

  public void Dispose()
  {
    if (_disposed) return;
    DisposeWindowPlacement();
    _disposed = true;
    if (_enableTray)
    {
      _viewModel.DisplaySession.Changed -= UpdatePreviewVisibility;
      _viewModel.DisplaySession.Dispose();
    }
    _viewModel.DisposeCodexStatusbar();
    ResourceStatusCard.Dispose();
    _copyNoticeTimer?.Stop();
    DisposeThumbnailViewport();
    DisposePlaylistPane();
    _previewRequest++;
    _previewCancellation?.Cancel();
    _statusTimer.Stop();
    _previewTimer.Stop();
    _previewSizeDelay.Stop();
    _viewModel.PropertyChanged -= ViewModelChanged;
    _viewModel.WallpaperSelectionChanging -= OnWallpaperSelectionChanging;
    _viewModel.LibraryPageCards.CollectionChanged -= WallpapersChanged;
    ClearGroupDropAdorner();
    _officialPreviewRequest++;
    if (_previewCard is not null) _previewCard.PropertyChanged -= PreviewCardChanged;
    _previewSurface.MediaFailed -= OnPreviewFailed;
    _previewSurface.FramingChanged -= OnFramingChanged;
    _previewSurface.Dispose();
    _officialPreview.Dispose();
    if (_tray is not null) { _tray.Visible = false; _tray.ContextMenuStrip?.Dispose(); _tray.Dispose(); _tray = null; }
    _trayIcon?.Dispose(); _trayIcon = null;
  }

  private void CreateTray()
  {
    var menu = new Forms.ContextMenuStrip();
    menu.Items.Add("打开 " + BrandResources.Name, null, (_, _) => Dispatcher.Invoke(ShowManager));
    menu.Items.Add("暂停 / 恢复壁纸", null, (_, _) => Dispatcher.Invoke(async () => await _viewModel.TogglePauseAsync()));
    menu.Items.Add(new Forms.ToolStripSeparator());
    menu.Items.Add("退出管理器", null, (_, _) => Dispatcher.Invoke(RequestExit));
    _trayIcon = BrandResources.CreateTrayIcon();
    _tray = new Forms.NotifyIcon
    {
      Icon = _trayIcon, Text = BrandResources.Name, ContextMenuStrip = menu, Visible = true,
    };
    _tray.MouseClick += (_, click) =>
    {
      if (click.Button != Forms.MouseButtons.Left || _exitRequested || _disposed) return;
      if (_trayWindows.ShouldHide(NativeWallpaperWindows.GetForegroundWindow())) HideManager();
      else ShowManager();
    };
    UpdateTrayTheme();
  }

  private void UpdateTrayTheme()
  {
    if (_tray?.ContextMenuStrip is not { } menu) return;
    var background = (SolidColorBrush)RootGrid.FindResource("RaisedBrush");
    var foreground = (SolidColorBrush)RootGrid.FindResource("TextBrush");
    menu.BackColor = System.Drawing.Color.FromArgb(background.Color.R, background.Color.G, background.Color.B);
    menu.ForeColor = System.Drawing.Color.FromArgb(foreground.Color.R, foreground.Color.G, foreground.Color.B);
    foreach (Forms.ToolStripItem item in menu.Items) { item.BackColor = menu.BackColor; item.ForeColor = menu.ForeColor; }
  }

  private void ViewModelChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (args.PropertyName is nameof(ManagerViewModel.EffectiveLowGpuPlayback) or nameof(ManagerViewModel.AdaptivePlayback))
      _previewSurface.SetPlaybackPolicy(_viewModel.EffectiveLowGpuPlayback, _viewModel.AdaptivePlayback);
    if (args.PropertyName == nameof(ManagerViewModel.PlaybackViewport)) UpdateCompactViewport();
    if (args.PropertyName == nameof(ManagerViewModel.PlaylistRunning)) UpdatePlaylistTimer();
    if (args.PropertyName == nameof(ManagerViewModel.IsApplying) && _viewModel.IsApplying) ApplicationProgress.ResetForApplication();
    if (args.PropertyName == nameof(ManagerViewModel.SelectedWallpaper) ||
        (args.PropertyName == nameof(ManagerViewModel.IsApplying) && !_viewModel.IsApplying)) UpdatePreview();
    if (args.PropertyName == nameof(ManagerViewModel.SelectedGroup)) SetExpandedPreview(false);
    if (args.PropertyName == nameof(ManagerViewModel.LibraryScopeVersion)) ResetLibraryScroll();
    if (args.PropertyName == nameof(ManagerViewModel.DraftPresentation))
    {
      if (_previewMode != _viewModel.DraftPresentation.MediaMode || (_requestedPreview is { } current &&
          !ReferenceEquals(current.SharedPlayer, CompatiblePreviewVideo(current.Card)?.Player))) UpdatePreview();
      else SetPreviewPresentation();
      UpdateOfficialPreview();
    }
    if (args.PropertyName == nameof(ManagerViewModel.IsSettingsPage))
    {
      SetComparingOriginal(false);
      if (!_viewModel.IsSettingsPage) { _viewModel.DismissCachePreview(); ClearSidebarNavigation(); }
      UpdateContentVisibility();
      UpdatePreview();
      if (IsVisible) UpdatePreviewVisibility();
    }
    if (args.PropertyName == nameof(ManagerViewModel.IsLightTheme))
    { _theme.Apply(_viewModel.IsLightTheme); UpdateTrayTheme(); }
    if (args.PropertyName is nameof(ManagerViewModel.SearchText) or nameof(ManagerViewModel.SelectedGroup) or
      nameof(ManagerViewModel.KindFilter) or nameof(ManagerViewModel.OriginFilter) or nameof(ManagerViewModel.FavoritesOnly))
      UpdateLibraryEmptyState();
  }

  private void WallpapersChanged(object? sender, NotifyCollectionChangedEventArgs args) => UpdateLibraryEmptyState();
  private void UpdateLibraryEmptyState()
  {
    var searching = !string.IsNullOrWhiteSpace(_viewModel.SearchText);
    var filtered = _viewModel.KindFilter != LibraryKindFilter.All || _viewModel.OriginFilter != LibraryOriginFilter.All ||
      _viewModel.FavoritesOnly;
    ClearSearchButton.Visibility = _viewModel.SearchText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    LibraryEmptyState.Visibility = _viewModel.Wallpapers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    EmptyLibraryTitle.Text = searching || filtered ? "没有找到壁纸" :
      _viewModel.SelectedGroup?.Id is not (null or WallpaperLibraryState.AllGroupId) ? "这个分组还没有壁纸" : "还没有壁纸";
    EmptyLibraryDescription.Text = filtered ? (searching ? "试试其他关键词，或调整上方的筛选条件" : "试试调整上方的类型、来源或收藏筛选") :
      searching ? "试试其他关键词" :
      _viewModel.SelectedGroup?.Id == WallpaperLibraryState.FavoritesGroupId ? "右键壁纸即可收藏" : "拖入图片或视频，开始你的壁纸库";
    EmptyClearSearchButton.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
  }
  private void OnClearSearch(object sender, RoutedEventArgs args)
  {
    _viewModel.SearchText = "";
    FocusSearch();
  }
  private void FocusSearch()
  {
    if (!TryShowLibrary()) return;
    System.Windows.Input.FocusManager.SetFocusedElement(RootGrid, SearchBox);
    SearchBox.Focus();
    SearchBox.SelectAll();
  }
  private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs args)
  {
    if (!args.Handled && HandleShortcut(args.Key, System.Windows.Input.Keyboard.Modifiers, args.OriginalSource as DependencyObject, args.IsRepeat))
      args.Handled = true;
  }
  internal bool HandleShortcut(System.Windows.Input.Key key, System.Windows.Input.ModifierKeys modifiers,
    DependencyObject? focusSource = null, bool repeat = false)
  {
    if (key == System.Windows.Input.Key.M && modifiers == System.Windows.Input.ModifierKeys.None)
    {
      focusSource ??= System.Windows.Input.Keyboard.FocusedElement as DependencyObject;
      if (!_expandedPreview || _viewModel.IsSettingsPage || _viewModel.IsPlaylistChoicePending ||
          FindAncestor<System.Windows.Controls.Primitives.TextBoxBase>(focusSource) is not null ||
          FindAncestor<System.Windows.Controls.PasswordBox>(focusSource) is not null ||
          FindAncestor<System.Windows.Controls.ComboBox>(focusSource) is not null) return false;
      if (!repeat) CanvasHandTool.IsChecked = CanvasHandTool.IsChecked != true;
      return true;
    }
    if (key == System.Windows.Input.Key.F && modifiers == System.Windows.Input.ModifierKeys.Control)
    { FocusSearch(); return true; }
    if (modifiers == System.Windows.Input.ModifierKeys.Control && key is System.Windows.Input.Key.Z or System.Windows.Input.Key.Y)
    {
      // Text editing keeps its ordinary local undo stack. Wallpaper history is
      // only used outside text entry and while the library/preview is active.
      focusSource ??= System.Windows.Input.Keyboard.FocusedElement as DependencyObject;
      if (_viewModel.IsSettingsPage || _viewModel.SelectedWallpaper is null ||
          FindAncestor<System.Windows.Controls.Primitives.TextBoxBase>(focusSource) is not null) return false;
      ChangeWallpaperHistory(redo: key == System.Windows.Input.Key.Y);
      return true;
    }
    if (key != System.Windows.Input.Key.Escape || modifiers != System.Windows.Input.ModifierKeys.None) return false;
    var editing = EditingFields().ToArray();
    if (editing.Length > 0)
    {
      foreach (var editor in editing) editor.CancelEdit();
      return true;
    }
    if (_viewModel.IsSettingsPage) { GoBackFromSettings(); return true; }
    if (_viewModel.IsPlaylistChoicePending) { _viewModel.DismissPlaylistChoice(); return true; }
    if (_playlistOpen) { SetPlaylistOpen(false); return true; }
    if (_advancedOpen) { SetAdvancedOpen(false); return true; }
    if (_expandedPreview) { SetExpandedPreview(false); return true; }
    return false;
  }
  private IEnumerable<InlineEditText> EditingFields() =>
    (_editorsAttached ? EnumerateVisuals(RootGrid).Concat(EnumerateVisuals(EditorPanels)) : EnumerateVisuals(RootGrid))
      .OfType<InlineEditText>().Where(editor => editor.IsEditing);
  private static IEnumerable<DependencyObject> EnumerateVisuals(DependencyObject root)
  {
    yield return root;
    if (root is not Visual) yield break;
    for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
      foreach (var child in EnumerateVisuals(VisualTreeHelper.GetChild(root, index))) yield return child;
  }

  // Only an ordinary FileDrop is accepted. The group reorder payload stays
  // private to the sidebar; neither path changes or moves a source file.
  internal static bool TryReadDroppedFiles(System.Windows.IDataObject data, out string[] paths)
  {
    paths = Array.Empty<string>();
    try
    {
      if (data.GetDataPresent(GroupDragFormat, autoConvert: false) ||
          !data.GetDataPresent(System.Windows.DataFormats.FileDrop, autoConvert: false) ||
          data.GetData(System.Windows.DataFormats.FileDrop, autoConvert: false) is not string[] supplied ||
          supplied.Length is < 1 || supplied.Length > WallpaperLibraryState.MaximumItems) return false;
      var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var path in supplied)
      {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        var full = Path.GetFullPath(path);
        if (!WallpaperCatalog.IsSupported(full) || !File.Exists(full) || Directory.Exists(full)) return false;
        unique.Add(full);
      }
      paths = unique.ToArray();
      return paths.Length > 0;
    }
    catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Runtime.InteropServices.ExternalException)
    { return false; }
  }
  private void OnLibraryDragOver(object sender, WpfDragEventArgs args)
  {
    var accepted = (args.AllowedEffects & System.Windows.DragDropEffects.Copy) != 0 && TryReadDroppedFiles(args.Data, out _);
    args.Effects = accepted ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
    LibraryDropOverlay.Visibility = accepted ? Visibility.Visible : Visibility.Collapsed;
    args.Handled = true;
  }
  private void OnLibraryDragLeave(object sender, WpfDragEventArgs args)
  {
    var point = args.GetPosition(LibraryPage);
    if (point.X < 0 || point.Y < 0 || point.X > LibraryPage.ActualWidth || point.Y > LibraryPage.ActualHeight)
      LibraryDropOverlay.Visibility = Visibility.Collapsed;
  }
  private async void OnLibraryDrop(object sender, WpfDragEventArgs args)
  {
    LibraryDropOverlay.Visibility = Visibility.Collapsed;
    args.Handled = true;
    args.Effects = System.Windows.DragDropEffects.None;
    if ((args.AllowedEffects & System.Windows.DragDropEffects.Copy) == 0) return;
    if (TryReadDroppedFiles(args.Data, out _)) args.Effects = System.Windows.DragDropEffects.Copy;
    await ImportDroppedFilesAsync(args.Data);
  }
  internal async Task<bool> ImportDroppedFilesAsync(System.Windows.IDataObject data)
  {
    if (!TryReadDroppedFiles(data, out var paths))
    {
      _viewModel.ReportError(new ArgumentException("请拖入 PNG、JPEG、WebP、MP4 或 WebM 文件。"));
      return false;
    }
    await _viewModel.AddLocalFilesAsync(paths);
    return !_viewModel.IsErrorMessage;
  }

  private WallpaperMediaMode _previewMode;
  private void OnLibraryMetaSizeChanged(object sender, SizeChangedEventArgs args)
  {
    if (!args.WidthChanged) return;
    var stacked = args.NewSize.Width < 520;
    System.Windows.Controls.Grid.SetRow(LibraryPager, stacked ? 1 : 0);
    System.Windows.Controls.Grid.SetColumn(LibraryPager, stacked ? 0 : 1);
    System.Windows.Controls.Grid.SetColumnSpan(LibraryPager, stacked ? 3 : 1);
    LibraryPager.Margin = stacked ? new Thickness(0, 5, 0, 0) : new Thickness(8, 0, 0, 0);
  }

  private void UpdatePreview()
  {
    if (_disposed) return;
    if (!ReferenceEquals(_previewCard, _viewModel.SelectedWallpaper))
    {
      SetComparingOriginal(false);
      ResetCanvasView();
      if (_previewCard is not null) _previewCard.PropertyChanged -= PreviewCardChanged;
      _previewCard = _viewModel.SelectedWallpaper;
      if (_previewCard is not null) _previewCard.PropertyChanged += PreviewCardChanged;
    }
    _previewMode = _viewModel.DraftPresentation.MediaMode;
    if (_requestedPreview is { } previousRequest && !previousRequest.Matches(_previewCard, _previewMode))
      ReleaseManagerPreview();
    SetPreviewPresentation();
    if (_viewModel.IsSettingsPage || _previewCard is null ||
        _previewExcludedProjects.Any(project => IsPathInside(_previewCard.Item.Path, project)))
    {
      if (_requestedPreview is not null) ReleaseManagerPreview();
      return;
    }
    if (_previewHidden || _releasedWhileCovered) return;
    var shared = CompatiblePreviewVideo(_previewCard);
    var request = new PreviewRequest(_previewCard, _previewCard.ThumbnailRevision, _previewMode,
      _previewCard.Item.Kind == WallpaperKind.Scene && shared is null ? _previewCard.Thumbnail : null, shared?.Player);
    var bounds = CompactPreviewBounds();
    if (_requestedPreview == request && (_previewSurface.IsReady || _previewCancellation is not null))
    {
      // A video decoder has no bitmap resolution tier. A compact original may also already be full-size.
      var previousBounds = _previewSurface.CompactImageBounds;
      var increasing = !previousBounds.IsEmpty && bounds.Width >= previousBounds.Width && bounds.Height >= previousBounds.Height;
      var fullImageFits = _previewSurface.DecodedImageSize == _previewSurface.SourcePixelSize && (bounds.IsEmpty || increasing);
      if (previousBounds == bounds || (_previewSurface.IsReady && (_previewSurface.HasVideo || fullImageFits))) return;
    }
    var resumePosition = _requestedPreview is { SharedPlayer: not null } previous && ReferenceEquals(previous.Card, request.Card) &&
      previous.Mode == request.Mode && previous.Revision == request.Revision ? _previewSurface.BorrowedPosition : null;
    _requestedPreview = request;
    _previewSurface.CompactImageBounds = bounds;
    if (shared is not null)
    {
      _previewRequest++;
      _previewCancellation?.Cancel();
      _previewSurface.DisplaySharedVideo(shared);
      PreviewReady = Task.CompletedTask;
      UpdatePreviewPlayback();
      UpdateOfficialPreview();
    }
    else PreviewReady = LoadPreviewAsync(resumePosition);
  }
  private void SetPreviewPresentation()
  {
    try { _previewSurface.SetPresentation(PreviewLook); SchedulePreviewSize(); }
    catch (Exception error) { _viewModel.ReportError(error); }
  }
  private async Task LoadPreviewAsync(TimeSpan? resumePosition)
  {
    _previewCancellation?.Cancel();
    using var cancellation = new CancellationTokenSource();
    _previewCancellation = cancellation;
    var request = ++_previewRequest;
    var card = _previewCard;
    try
    {
      _previewSurface.ShowLoadingCover(card?.Thumbnail);
      ShowPlaybackDetails(null);
      var item = card?.Item;
      if (item is not null && (item.Kind is WallpaperKind.Scene or WallpaperKind.Video || WorkshopProjectedCover.IsProject(item)))
        item = await _viewModel.ResolvePreviewSourceAsync(item, cancellation.Token);
      if (_disposed || request != _previewRequest || cancellation.IsCancellationRequested) return;
      await _previewSurface.SetSourceAsync(item, card?.Thumbnail, cancellation.Token, resumePosition);
      if (_disposed || request != _previewRequest) return;
      UpdatePreviewPlayback();
      UpdateOfficialPreview();
    }
    catch (OperationCanceledException) { }
    catch (Exception error)
    {
      if (!_disposed && request == _previewRequest)
      {
        if (!_previewSurface.HasRestoreStill && !_previewSurface.TrySetStaticPreview(card?.Thumbnail)) _previewSurface.CloseMedia();
        _viewModel.ReportError(error);
      }
    }
    finally { if (ReferenceEquals(_previewCancellation, cancellation)) _previewCancellation = null; }
  }
  private void PreviewCardChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (args.PropertyName != nameof(WallpaperCard.Thumbnail) || _previewHidden || _releasedWhileCovered ||
        _viewModel.IsSettingsPage || _previewCard?.Thumbnail is not { } thumbnail) return;
    if (_previewCancellation != null) _previewSurface.ShowLoadingCover(thumbnail);
    else if (!_previewSurface.IsReady) UpdatePreview();
  }
  private void OnPreviewFailed(object? sender, string error) { if (!_disposed) _viewModel.ReportError(new InvalidOperationException(error)); }

  private void OnToggleAdvanced(object sender, RoutedEventArgs args) => SetAdvancedOpen(!_advancedOpen);
  internal void SetAdvancedOpen(bool open)
  {
    if (_advancedOpen == open || _disposed) return;
    if (!open) SetPlaylistOpen(false);
    _advancedOpen = open;
    AdvancedToggleButton.Content = ExpandedAdvancedButton.Content = open ? "收起高级" : "高级";
    ArrangePlaylistPane();
    UpdateOfficialPreview();
  }
  private void OnResetAdvanced(object? sender, EventArgs args) => _viewModel.ResetAdvancedSettings();
  private void OnSettingsEditStarted(object? sender, EventArgs args) => _viewModel.BeginSettingsEdit();
  private void OnSettingsEditCompleted(object? sender, EventArgs args) => _viewModel.EndSettingsEdit();
  private void TrackHistoryGesture(System.Windows.Controls.Slider slider)
  {
    var active = false;
    void Finish()
    {
      if (!active) return;
      active = false;
      _viewModel.EndSettingsEdit();
    }
    slider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) =>
    {
      if (active) return;
      active = true;
      _viewModel.BeginSettingsEdit();
    }), true);
    slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => Finish()), true);
    slider.AddHandler(System.Windows.Input.Mouse.LostMouseCaptureEvent,
      new System.Windows.Input.MouseEventHandler((_, _) => { if (!slider.IsMouseCaptureWithin) Finish(); }), true);
    slider.Unloaded += (_, _) => Finish();
    slider.IsVisibleChanged += (_, _) => { if (!slider.IsVisible) Finish(); };
  }
  private void OnUndoSettings(object? sender, EventArgs args) => ChangeWallpaperHistory(redo: false);
  private void OnRedoSettings(object? sender, EventArgs args) => ChangeWallpaperHistory(redo: true);
  private void ChangeWallpaperHistory(bool redo)
  {
    FinishSettingsGestures();
    if (!RevealEditor.CommitEdit() || !ExpandedRevealEditor.CommitEdit() || !AdvancedPanel.CommitEdits()) return;
    _viewModel.EndSettingsEdit();
    if (redo) _viewModel.RedoSettings(); else _viewModel.UndoSettings();
  }
  private void OnWallpaperSelectionChanging(object? sender, EventArgs args)
  {
    FinishSettingsGestures();
    if (!RevealEditor.CommitEdit()) RevealEditor.CancelEdit();
    if (!ExpandedRevealEditor.CommitEdit()) ExpandedRevealEditor.CancelEdit();
    if (!AdvancedPanel.CommitEdits()) AdvancedPanel.CancelEdits();
    _viewModel.EndSettingsEdit();
  }
  private void FinishSettingsGestures()
  {
    AdvancedPanel.EndEditingGestures();
    foreach (var slider in new[] { RevealSlider, ExpandedRevealSlider })
      foreach (var thumb in EnumerateVisuals(slider).OfType<Thumb>().Where(thumb => thumb.IsDragging).ToArray())
        thumb.CancelDrag();
  }
  private void OnAdvancedValidationFailed(object? sender, string message) => _viewModel.ReportError(new ArgumentException(message));
  private void OnExpandPreview(object sender, WpfMouseButtonEventArgs args) { SetExpandedPreview(true); args.Handled = true; }
  private void OnCollapsePreview(object sender, RoutedEventArgs args) => SetExpandedPreview(false);
  internal void SetExpandedPreview(bool expanded)
  {
    SetComparingOriginal(false);
    if (_expandedPreview == expanded || _disposed) return;
    ResetCanvasView();
    _expandedPreview = expanded;
    _officialPreviewRequest++;
    SmallPreviewHost.Content = null; ExpandedPreviewHost.Content = null;
    LibraryProgressHost.Content = null; ExpandedProgressHost.Content = null;
    (expanded ? ExpandedPreviewHost : SmallPreviewHost).Content = _previewSurface;
    (expanded ? ExpandedProgressHost : LibraryProgressHost).Content = ApplyProgressArea;
    UpdateContentVisibility();
    UpdatePreview();
    if (expanded)
    {
      UpdateOfficialPreview();
      if (IsVisible) _ = ConnectOfficialPreviewAsync();
    }
    else
    {
      HideOfficialPreview();
      _canvasViewportPixels = System.Drawing.Rectangle.Empty;
      _previewSurface.CanvasRegion = System.Windows.Rect.Empty;
      UpdateCompactViewport();
    }
  }
  private void UpdateContentVisibility()
  {
    var libraryVisible = !_expandedPreview && !_viewModel.IsSettingsPage;
    LibraryPage.Visibility = SmallPreviewPage.Visibility = PreviewSplitter.Visibility = libraryVisible ? Visibility.Visible : Visibility.Collapsed;
    ExpandedPreviewPage.Visibility = _expandedPreview && !_viewModel.IsSettingsPage ? Visibility.Visible : Visibility.Collapsed;
    SettingsPage.Visibility = _viewModel.IsSettingsPage ? Visibility.Visible : Visibility.Collapsed;
    RefreshSidebarSelection();
    ArrangePlaylistPane();
  }
  private async void OnRetryOfficialPreview(object sender, RoutedEventArgs args) => await ConnectOfficialPreviewAsync();
  private async Task ConnectOfficialPreviewAsync()
  {
    var request = ++_officialPreviewRequest;
    OfficialPreviewMessage = "正在连接官方窗口预览…";
    OfficialPreviewNoticePanel.Visibility = Visibility.Visible;
    RetryOfficialPreviewButton.IsEnabled = false;
    try
    {
      var paths = await _viewModel.GetOfficialPreviewExecutablesAsync();
      if (_disposed || request != _officialPreviewRequest || !_expandedPreview || !IsVisible || _viewModel.IsSettingsPage || WindowState == WindowState.Minimized) return;
      _officialPreviewExecutables = paths;
      UpdateOfficialPreview();
      _previewTimer.Start();
    }
    catch (OperationCanceledException) { }
    catch (Exception error) { if (!_disposed && request == _officialPreviewRequest) OfficialPreviewMessage = error.Message; }
    finally { if (!_disposed && request == _officialPreviewRequest) RetryOfficialPreviewButton.IsEnabled = true; }
  }
  private void OnPreviewViewportChanged(object sender, SizeChangedEventArgs args) => UpdateOfficialPreview();
  private void UpdatePreviewVisibility() => SetPreviewVisible(IsVisible && WindowState != WindowState.Minimized);

  internal void SetPreviewVisible(bool managerVisible)
  {
    if (_disposed) return;
    var sessionHidden = _viewModel.DisplaySession.PauseReason != null;
    var hidden = !managerVisible || sessionHidden;
    if (_enableTray && _viewModel.SetLibraryThumbnailVisibility(!hidden && !_startHidden))
      ScheduleThumbnailViewport();
    if (hidden)
    {
      if (!_previewHidden || (sessionHidden && _requestedPreview != null))
        ReleaseManagerPreview(retainStill: !sessionHidden && !_viewModel.IsSettingsPage);
      _previewHidden = true;
      HideOfficialPreview();
      return;
    }
    if (_previewHidden) { _previewHidden = false; UpdatePreview(); }
    if (_viewModel.IsSettingsPage) { HideOfficialPreview(); return; }
    UpdatePreviewPlayback();
    if (_expandedPreview) _ = ConnectOfficialPreviewAsync();
  }
  private void HideOfficialPreview()
  { _previewTimer.Stop(); _officialPreview.Hide(); }
  private void UpdateOfficialPreview()
  {
    if (_disposed || _previewHidden || !_expandedPreview || _viewModel.IsSettingsPage) return;
    var dpi = VisualTreeHelper.GetDpi(ExpandedPreviewStage);
    var stage = ExpandedPreviewStage.RenderSize;
    var pixels = new System.Drawing.Rectangle(0, 0, (int)Math.Round(stage.Width * dpi.DpiScaleX), (int)Math.Round(stage.Height * dpi.DpiScaleY));
    var status = OfficialWindowPreviewStatus.Hidden;
    if (IsVisible && WindowState != WindowState.Minimized &&
        PresentationSource.FromVisual(ExpandedPreviewStage) is HwndSource source && source.Handle != IntPtr.Zero)
    {
      // WindowChrome and per-monitor scaling can put the client origin at a
      // different location from the WPF window bounds. DWM uses client pixels.
      var origin = System.Drawing.Point.Empty;
      if (NativeWallpaperWindows.ClientToScreen(source.Handle, ref origin))
      {
        var topLeft = ExpandedPreviewStage.PointToScreen(new System.Windows.Point());
        var bottomRight = ExpandedPreviewStage.PointToScreen(new System.Windows.Point(stage.Width, stage.Height));
        pixels = System.Drawing.Rectangle.FromLTRB((int)Math.Round(topLeft.X) - origin.X, (int)Math.Round(topLeft.Y) - origin.Y,
          (int)Math.Round(bottomRight.X) - origin.X, (int)Math.Round(bottomRight.Y) - origin.Y);
        status = _officialPreview.Update(source.Handle, pixels, _viewModel.RevealPercent, _officialPreviewExecutables, _previewCanvas);
      }
      else
      {
        _officialPreview.Hide();
        status = status with { Message = "预览区域当前不可见。" };
      }
      OfficialPreviewMessage = status.Message;
      OfficialPreviewNoticePanel.Visibility = status.Available ? Visibility.Collapsed : Visibility.Visible;
    }
    else HideOfficialPreview();
    ArrangeExpandedPreview(status, pixels, dpi);
  }
  internal void ArrangeExpandedPreview(OfficialWindowPreviewStatus status, System.Drawing.Rectangle viewport, DpiScale dpi)
  {
    // Use the same clipped frame for DWM and the wallpaper, including at fractional DPI.
    _canvasViewportPixels = viewport;
    var reference = status.Available ? status.SourceSize :
      ClientViewport.IsEmpty ? _previewSurface.SourcePixelSize : ClientViewport;
    CanvasWorkspace.ReferencePixels = reference;
    var fallback = status.Available ? default : _previewCanvas.Layout(viewport, reference);
    var frame = status.Available ? status.ImageBounds : fallback.ImageBounds;
    var visible = status.Available ? status.DestinationBounds : fallback.VisibleBounds;
    _previewSurface.ReferencePixelSize = reference;
    _previewSurface.CanvasRegion = frame.IsEmpty || visible.IsEmpty || frame == (System.Drawing.RectangleF)visible ? System.Windows.Rect.Empty :
      new System.Windows.Rect((visible.Left - frame.Left) / frame.Width, (visible.Top - frame.Top) / frame.Height,
        visible.Width / frame.Width, visible.Height / frame.Height);
    System.Windows.Controls.Canvas.SetLeft(ExpandedPreviewHost, visible.IsEmpty ? 0 : (visible.Left - viewport.Left) / dpi.DpiScaleX);
    System.Windows.Controls.Canvas.SetTop(ExpandedPreviewHost, visible.IsEmpty ? 0 : (visible.Top - viewport.Top) / dpi.DpiScaleY);
    ExpandedPreviewHost.Width = visible.Width / dpi.DpiScaleX;
    ExpandedPreviewHost.Height = visible.Height / dpi.DpiScaleY;
  }

  internal void RestorePaneLayout()
  {
    var left = double.IsFinite(_viewModel.SidebarFraction) ? Math.Clamp(_viewModel.SidebarFraction, 0.12, 0.40) : 0.18;
    var middle = double.IsFinite(_viewModel.LibraryFraction) ? Math.Clamp(_viewModel.LibraryFraction, 0.30, 0.80) : 54d / 82d;
    SidebarColumn.Width = new GridLength(left, GridUnitType.Star);
    LibraryColumn.Width = new GridLength((1 - left) * middle, GridUnitType.Star);
    PreviewColumn.Width = new GridLength((1 - left) * (1 - middle), GridUnitType.Star);
  }
  private void OnPaneDragCompleted(object sender, DragCompletedEventArgs args)
  {
    var total = SidebarColumn.ActualWidth + LibraryColumn.ActualWidth + PreviewColumn.ActualWidth;
    var rest = LibraryColumn.ActualWidth + PreviewColumn.ActualWidth;
    if (total > 0 && rest > 0) _viewModel.SaveLayout(SidebarColumn.ActualWidth / total, LibraryColumn.ActualWidth / rest);
  }
  private void OnResetLayout(object sender, RoutedEventArgs args) { _viewModel.ResetLayout(); RestorePaneLayout(); }
  private void OnGenerationSettings(object sender, RoutedEventArgs args)
    => OpenSettingsTab(SidebarTab.Settings, section: 0);
  private async void OnToggleGenerationPause(object sender, RoutedEventArgs args) => await _viewModel.ToggleGenerationPauseAsync();
  private void OnOpenGeneratedFolder(object sender, RoutedEventArgs args) => _viewModel.OpenGeneratedFolder();
  private void OnToggleManagerTheme(object sender, RoutedEventArgs args) => _viewModel.IsLightTheme = !_viewModel.IsLightTheme;
  private void OnLibraryTitle(object sender, RoutedEventArgs args)
  {
    var wasSettings = _viewModel.IsSettingsPage;
    if (!TryShowLibrary())
    {
      // The toggle updates its two-way binding before raising Click.
      _viewModel.LibraryExpanded = !_viewModel.LibraryExpanded;
      return;
    }
    if (wasSettings) _viewModel.LibraryExpanded = true;
  }
  private void OnBackToLibrary(object sender, RoutedEventArgs args) => TryShowLibrary();
  private void OnDismissMessage(object sender, RoutedEventArgs args) => _viewModel.ClearMessage();
  private bool CommitWallpaperEdits() =>
    RevealEditor.CommitEdit() && ExpandedRevealEditor.CommitEdit() && AdvancedPanel.CommitEdits();
  private async void OnApply(object sender, RoutedEventArgs args)
  {
    if (!_viewModel.CanApplyPreview || !CommitWallpaperEdits()) return;
    if (_viewModel.UsePreviewGroup && _playlistOpen && !PlaylistPanel.CommitEdits()) return;
    await _viewModel.ApplyPreviewAsync();
  }
  private void OnIncludePreviewInPlayback(object sender, RoutedEventArgs args) => _viewModel.IncludePreviewInPlayback();
  private async void OnTogglePause(object sender, RoutedEventArgs args) => await _viewModel.TogglePauseAsync();
  private void OnQuickStop(object sender, RoutedEventArgs args) => _viewModel.StopPlaylistManually();
  private async void OnRemove(object sender, RoutedEventArgs args) => await _viewModel.RemoveAsync();
  private async void OnRestore(object sender, RoutedEventArgs args)
  { RevealEditor.CancelEdit(); ExpandedRevealEditor.CancelEdit(); AdvancedPanel.CancelEdits(); await _viewModel.RestoreAsync(); }
  private void OnRevealCommitted(object? sender, InlineTextCommittedEventArgs args)
  {
    if (int.TryParse(args.NewText, NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) && value is >= 0 and <= 100)
      _viewModel.RevealPercent = value;
    else
    {
      args.Cancel = true;
      _viewModel.ReportError(new ArgumentException("请输入 0 到 100 之间的整数。"));
    }
  }
  private async void OnGroupNameCommitted(object? sender, InlineTextCommittedEventArgs args)
  {
    if (sender is FrameworkElement { DataContext: LibraryGroup group })
      await _viewModel.RenameGroupAsync(group, args.NewText);
  }
  private void OnGroupMouseDown(object sender, WpfMouseButtonEventArgs args)
  {
    _groupDragOrigin = null; _dragGroupId = null;
    if (FindAncestor<WpfListBoxItem>(args.OriginalSource as DependencyObject) is not { DataContext: LibraryGroup group } row) return;
    if (_viewModel.IsSettingsPage && !TryShowLibrary()) { args.Handled = true; return; }
    var editor = FindDescendant<InlineEditText>(row);
    if (FindAncestor<WpfTextBox>(args.OriginalSource as DependencyObject) is not null || editor?.IsEditing == true) return;
    if (args.ClickCount >= 2)
    {
      GroupsList.SelectedItem = group;
      editor?.BeginEdit();
      args.Handled = true;
      return;
    }
    _groupDragOrigin = args.GetPosition(GroupsList);
    _dragGroupId = group.Id;
  }
  private void OnGroupMouseMove(object sender, WpfMouseEventArgs args)
  {
    if (args.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
    { _groupDragOrigin = null; _dragGroupId = null; return; }
    if (_draggingGroup ||
        _groupDragOrigin is not { } start || _dragGroupId is not { } id) return;
    var position = args.GetPosition(GroupsList);
    if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
        Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
    var group = _viewModel.Groups.FirstOrDefault(item => item.Id == id);
    if (group is null) return;
    if (GroupsList.ItemContainerGenerator.ContainerFromItem(group) is WpfListBoxItem row &&
        FindDescendant<InlineEditText>(row)?.IsEditing == true) return;
    _draggingGroup = true;
    try
    {
      System.Windows.DragDrop.DoDragDrop(GroupsList, new System.Windows.DataObject(GroupDragFormat, id), System.Windows.DragDropEffects.Move);
    }
    finally
    {
      _draggingGroup = false; _groupDragOrigin = null; _dragGroupId = null;
      ClearGroupDropAdorner();
    }
  }
  private void OnGroupMouseUp(object sender, WpfMouseButtonEventArgs args)
  { _groupDragOrigin = null; _dragGroupId = null; }
  private void OnGroupMouseLeave(object sender, WpfMouseEventArgs args)
  {
    if (!_draggingGroup) { _groupDragOrigin = null; _dragGroupId = null; }
  }
  private void OnGroupDragOver(object sender, WpfDragEventArgs args)
  {
    args.Handled = true;
    args.Effects = System.Windows.DragDropEffects.None;
    ClearGroupDropAdorner();
    if (!TryGetGroupDrop(args, out _, out _, out var row, out var after)) return;
    args.Effects = System.Windows.DragDropEffects.Move;
    _groupAdornerLayer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(row);
    if (_groupAdornerLayer is null) return;
    _groupDropAdorner = new GroupDropAdorner(row, after);
    _groupAdornerLayer.Add(_groupDropAdorner);
  }
  private void OnGroupDragLeave(object sender, WpfDragEventArgs args) => ClearGroupDropAdorner();
  private async void OnGroupDrop(object sender, WpfDragEventArgs args)
  {
    args.Handled = true;
    var valid = TryGetGroupDrop(args, out var source, out var target, out _, out var after);
    ClearGroupDropAdorner();
    if (valid) await _viewModel.ReorderGroupAsync(source!, target!, after);
  }
  private bool TryGetGroupDrop(WpfDragEventArgs args, out LibraryGroup? source, out LibraryGroup? target,
    out WpfListBoxItem row, out bool after)
  {
    source = null; target = null; row = null!; after = false;
    if (!args.Data.GetDataPresent(GroupDragFormat) || args.Data.GetData(GroupDragFormat) is not string id) return false;
    source = _viewModel.Groups.FirstOrDefault(group => group.Id == id);
    row = FindAncestor<WpfListBoxItem>(args.OriginalSource as DependencyObject)!;
    if (row is null && _viewModel.Groups.LastOrDefault() is { } last &&
        GroupsList.ItemContainerGenerator.ContainerFromItem(last) is WpfListBoxItem lastRow &&
        args.GetPosition(lastRow).Y >= lastRow.ActualHeight)
      row = lastRow;
    target = row?.DataContext as LibraryGroup;
    if (source is null || target is null || source.Id == target.Id) return false;
    after = args.GetPosition(row!).Y >= row!.ActualHeight / 2;
    return true;
  }
  private void ClearGroupDropAdorner()
  {
    if (_groupDropAdorner is not null) _groupAdornerLayer?.Remove(_groupDropAdorner);
    _groupDropAdorner = null; _groupAdornerLayer = null;
  }
  private void BeginGroupRename(LibraryGroup group)
  {
    var current = _viewModel.Groups.FirstOrDefault(item => item.Id == group.Id);
    if (current is null) return;
    GroupsList.SelectedItem = current;
    GroupsList.ScrollIntoView(current);
    GroupsList.UpdateLayout();
    if (GroupsList.ItemContainerGenerator.ContainerFromItem(current) is WpfListBoxItem row)
      FindDescendant<InlineEditText>(row)?.BeginEdit();
  }
  private async void OnCreateGroup(object sender, RoutedEventArgs args)
  {
    if (!CanLeaveSettings()) return;
    var name = ManagerDialogs.Prompt(this, "新建分组", "分组名称");
    if (name is not null) await _viewModel.CreateGroupAsync(name);
  }
  private void OnGroupContextMenuOpening(object sender, WpfContextMenuEventArgs args)
  {
    var row = FindAncestor<WpfListBoxItem>(args.OriginalSource as DependencyObject);
    var group = row?.DataContext as LibraryGroup ??
      (args.CursorLeft == -1 && args.CursorTop == -1 ? GroupsList.SelectedItem as LibraryGroup : null);
    if (group is null || !CanLeaveSettings()) { args.Handled = true; return; }
    GroupsList.SelectedItem = group;
    BuildGroupContextMenu(group);
  }
  internal WpfContextMenu BuildGroupContextMenu(LibraryGroup group)
  {
    var menu = PrepareContextMenu(GroupsList.ContextMenu);
    AddMenuItem(menu, "重命名", () =>
    {
      Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => BeginGroupRename(group)));
      return Task.CompletedTask;
    }).Name = "RenameGroupMenuItem";
    if (group.IsCustom)
    {
      var remove = AddMenuItem(menu, "删除分组", async () => await _viewModel.DeleteGroupAsync(group));
      remove.Name = "DeleteGroupMenuItem";
      remove.SetResourceReference(WpfMenuItem.ForegroundProperty, "ErrorBrush");
    }
    return menu;
  }
  private void OnWallpaperContextMenuOpening(object sender, WpfContextMenuEventArgs args)
  {
    var row = FindAncestor<WpfListBoxItem>(args.OriginalSource as DependencyObject);
    var card = row?.DataContext as WallpaperCard ??
      (args.CursorLeft == -1 && args.CursorTop == -1 ? WallpaperItems.SelectedItem as WallpaperCard : null);
    if (card is null) { args.Handled = true; return; }
    BuildWallpaperContextMenu(card);
  }
  internal WpfContextMenu BuildWallpaperContextMenu(WallpaperCard card)
  {
    var menu = PrepareContextMenu(WallpaperItems.ContextMenu);
    AddMenuItem(menu, "选择并预览", () => { _viewModel.ReaffirmPlaylistStart(card); _viewModel.SelectedWallpaper = card; return Task.CompletedTask; });
    AddMenuItem(menu, _viewModel.IsFavorite(card) ? "取消收藏" : "收藏壁纸", () => _viewModel.ToggleFavoriteAsync(card));
    AddMenuItem(menu, "复制画面参数", () => { CopyWallpaperLook(card); return Task.CompletedTask; });
    AddMenuItem(menu, "粘贴到预览", () => { PasteWallpaperLook(card); return Task.CompletedTask; }).IsEnabled = _viewModel.HasCopiedLook;
    var groups = new WpfMenuItem { Header = "加入分组" };
    foreach (var group in _viewModel.Groups.Where(group => group.IsCustom))
    {
      var entry = new WpfMenuItem { Header = group.Name };
      entry.Click += async (_, _) => await _viewModel.AddToGroupAsync(card, group);
      groups.Items.Add(entry);
    }
    var create = new WpfMenuItem { Header = "新建分组…" };
    create.Click += async (_, _) =>
    {
      var name = ManagerDialogs.Prompt(this, "新建分组", "分组名称");
      if (name is not null) await _viewModel.CreateGroupAsync(name, card);
    };
    groups.Items.Add(create); menu.Items.Add(groups);
    if (_viewModel.SelectedGroup is { IsCustom: true } current)
    {
      var move = new WpfMenuItem { Header = "移动到分组" };
      foreach (var group in _viewModel.Groups.Where(group => group.IsCustom && group.Id != current.Id))
      {
        var entry = new WpfMenuItem { Header = group.Name };
        entry.Click += async (_, _) => await _viewModel.MoveToGroupAsync(card, group);
        move.Items.Add(entry);
      }
      if (move.Items.Count > 0) menu.Items.Add(move);
      AddMenuItem(menu, "从当前分组移出", async () => await _viewModel.RemoveFromGroupAsync(card, current));
    }
    menu.Items.Add(new System.Windows.Controls.Separator());
    AddMenuItem(menu, "在资源管理器中定位", () => { OpenExplorer(card.Item.Path, select: true); return Task.CompletedTask; });
    if (RenderedSceneFiles.HasReference(card.Item.WallpaperEngineReference))
      AddMenuItem(menu, "定位生成的图片", () =>
      { OpenExplorer(card.Item.WallpaperEngineReference!.RenderedImagePath!, select: true); return Task.CompletedTask; });
    if (card.Item.Kind == WallpaperKind.Scene && card.Item.Source == WallpaperSource.WallpaperEngine && card.Item.WallpaperEngineReference is not null)
      AddMenuItem(menu, "载入已生成的动态视频", () => _viewModel.ImportGeneratedVideoAsync(card)).Name = "AddGeneratedVideoMenuItem";
    var remove = AddMenuItem(menu, "从壁纸库移除", async () => await _viewModel.RemoveLibraryItemAsync(card));
    remove.Name = "RemoveLibraryMenuItem";
    remove.SetResourceReference(WpfMenuItem.ForegroundProperty, "ErrorBrush");
    if (card.Item.Source == WallpaperSource.WallpaperEngine && card.Item.WallpaperEngineReference is not null)
    {
      menu.Items.Add(new System.Windows.Controls.Separator());
      var delete = AddMenuItem(menu, "删除源文件（回收站）", () => ConfirmWallpaperDeletionAsync(card));
      delete.Name = "DeleteWallpaperFilesMenuItem";
      delete.SetResourceReference(WpfMenuItem.ForegroundProperty, "ErrorBrush");
    }
    return menu;
  }
  private WpfContextMenu PrepareContextMenu(WpfContextMenu menu)
  {
    menu.Items.Clear();
    if (menu.Resources.MergedDictionaries.Count == 0)
      menu.Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
    _theme.Register(menu.Resources);
    return menu;
  }
  private async Task ConfirmWallpaperDeletionAsync(WallpaperCard card)
  {
    try
    {
      var plan = _viewModel.GetWallpaperDeletionInfo(card);
      if (_previewExcludedProjects.Contains(plan.ProjectDirectory))
        throw new InvalidOperationException("这个壁纸正在移入回收站。");
      if (!ManagerDialogs.ConfirmWallpaperDeletion(this, plan.Title, plan.ProjectDirectory)) return;
      _previewExcludedProjects.Add(plan.ProjectDirectory);
      try
      {
        if ((_previewSurface.SourcePath is { } preview && IsPathInside(preview, plan.ProjectDirectory)) ||
            ReferenceEquals(_requestedPreview?.Card, card)) ReleaseManagerPreview();
        await _viewModel.DeleteWallpaperFilesAsync(plan);
      }
      finally
      {
        _previewExcludedProjects.Remove(plan.ProjectDirectory);
        if (!_disposed) UpdatePreview();
      }
    }
    catch (Exception error) { _viewModel.ReportError(error); }
  }
  private static bool IsPathInside(string path, string directory) => Path.GetFullPath(path).StartsWith(
    Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
    StringComparison.OrdinalIgnoreCase);
  private static WpfMenuItem AddMenuItem(WpfContextMenu menu, string label, Func<Task> action)
  {
    var entry = new WpfMenuItem { Header = label };
    entry.Click += async (_, _) => await action();
    menu.Items.Add(entry);
    return entry;
  }
  private static T? FindDescendant<T>(DependencyObject source) where T : DependencyObject
  {
    for (var index = 0; index < VisualTreeHelper.GetChildrenCount(source); index++)
    {
      var child = VisualTreeHelper.GetChild(source, index);
      if (child is T result) return result;
      if (FindDescendant<T>(child) is { } descendant) return descendant;
    }
    return null;
  }
  private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
  {
    while (source is not null)
    {
      if (source is T target) return target;
      source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
    }
    return null;
  }

  private async void OnAddLocalFiles(object sender, RoutedEventArgs args)
  {
    var picker = new Microsoft.Win32.OpenFileDialog
    {
      Title = "添加本地壁纸", Multiselect = true, CheckFileExists = true,
      Filter = "壁纸|*.png;*.jpg;*.jpeg;*.webp;*.mp4;*.webm",
    };
    if (ShowNativePicker(picker) == true) await _viewModel.AddLocalFilesAsync(picker.FileNames);
  }
  private async void OnImportWallpaperEngine(object sender, RoutedEventArgs args) =>
    await ManagerDialogs.ImportWallpaperEngineAsync(this, _viewModel);
  private async void OnSavedThemes(object sender, RoutedEventArgs args)
  {
    if (CanLeaveSettings()) await ManagerDialogs.SelectSavedThemeAsync(this, _viewModel);
  }
  private async void OnChooseLibrary(object sender, RoutedEventArgs args)
  {
    var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择壁纸库目录", InitialDirectory = _viewModel.LibraryPath };
    if (ShowNativePicker(picker) == true) await _viewModel.SetLibraryPathAsync(picker.FolderName);
  }
  private void OnOpenLibrary(object sender, RoutedEventArgs args) => OpenExplorer(_viewModel.LibraryPath, select: false);
  private void OpenExplorer(string path, bool select)
  {
    try
    {
      var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
      if (select) start.ArgumentList.Add("/select,");
      start.ArgumentList.Add(path);
      Process.Start(start);
    }
    catch (Exception error) { _viewModel.ReportError(error); }
  }

  private sealed record UiChoice<T>(T Value, string Label);
}
