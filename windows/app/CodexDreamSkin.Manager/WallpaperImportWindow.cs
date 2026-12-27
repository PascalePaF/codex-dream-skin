using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Primitives = System.Windows.Controls.Primitives;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Binding = System.Windows.Data.Binding;

namespace CodexDreamSkin.Manager;

internal sealed class WallpaperImportCard(WallpaperEngineItem item) : INotifyPropertyChanged
{
  private bool selected;
  private WallpaperImportPreviewResult? preview;
  private bool loading = true;
  public WallpaperEngineItem Item { get; } = item;
  public string Name => Item.Name;
  public string MediaLabel => Item.ProjectType is { } type ? WorkshopProjectedCover.Label(type) : Item.Kind == WallpaperKind.Scene ? "场景壁纸" : Item.Kind == WallpaperKind.Video ? "视频壁纸" : "静态壁纸";
  private string Dimensions => preview?.SourceSize is { Width: > 0, Height: > 0 } size ? $" · {size.Width}×{size.Height}" : "";
  private bool CoverOnly => Item.ProjectType == WorkshopProjectType.Application;
  public string Detail => (PreviewKind switch
  {
    WallpaperImportPreviewKind.FullScene => "完整场景",
    WallpaperImportPreviewKind.VideoFrame => "原视频帧",
    WallpaperImportPreviewKind.RecordingFrame => Item.Kind == WallpaperKind.Scene ? "场景录像帧" : "网页录像帧",
    WallpaperImportPreviewKind.OriginalImage => "原始图片",
    WallpaperImportPreviewKind.WorkshopCover => CoverOnly ? "工坊作者封面" : "临时工坊封面",
    WallpaperImportPreviewKind.VideoThumbnail => "视频缩略预览",
    _ => MediaLabel + " · 暂无预览",
  }) + Dimensions;
  public string PreviewLabel => PreviewKind switch
  {
    WallpaperImportPreviewKind.WorkshopCover when !CoverOnly => "工坊作者封面（临时）" + Dimensions,
    WallpaperImportPreviewKind.Unavailable => "暂无可用预览",
    _ => Detail,
  };
  public WallpaperImportPreviewKind PreviewKind => preview?.Kind ?? WallpaperImportPreviewKind.Unavailable;
  public bool HasCompletePreview => preview?.IsComplete == true;
  internal bool CanUpgrade => !HasCompletePreview && (!CoverOnly || Thumbnail is null);
  internal DateTime RetryAfterUtc { get; set; }
  public bool IsSelected { get => selected; set { if (selected == value) return; selected = value; Changed(); } }
  public Imaging.BitmapSource? Thumbnail => preview?.Bitmap;
  internal void SetPreview(WallpaperImportPreviewResult? result)
  {
    preview = result; RetryAfterUtc = default;
    Changed(nameof(Thumbnail)); Changed(nameof(PlaceholderVisibility)); Changed(nameof(PreviewKind));
    Changed(nameof(HasCompletePreview)); Changed(nameof(Detail)); Changed(nameof(PreviewLabel));
  }
  public bool IsLoading { get => loading; set { loading = value; Changed(nameof(Placeholder)); } }
  public string Placeholder => loading ? "正在载入预览…" : "暂无可用预览";
  public Wpf.Visibility PlaceholderVisibility => Thumbnail is null ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
  public event PropertyChangedEventHandler? PropertyChanged;
  private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}

internal sealed class WallpaperImportWindow : Wpf.Window, IAsyncDisposable
{
  internal const int PageSize = 60;
  internal const int FailurePageSize = 20;
  private readonly Func<CancellationToken, Task<IReadOnlyList<WallpaperEngineItem>>> readItems;
  private readonly Func<WallpaperEngineItem, CancellationToken, Task<WallpaperImportPreviewResult>> loadPreview;
  private readonly Func<WallpaperEngineItem, CancellationToken, Task<WallpaperImportPreviewResult?>>? fullPreview;
  private readonly bool upgradeAfterLoading;
  private readonly IWallpaperImportQueue importQueue;
  private readonly CancellationTokenSource lifetime = new();
  private readonly SemaphoreSlim decodeSlots = new(2);
  private readonly List<Task> previewTasks = new();
  private readonly Controls.ItemsControl itemsControl;
  private readonly Controls.TextBox search;
  private readonly Controls.TextBlock status, pageStatus, previewName, previewKind, previewHint, previewEmpty;
  private readonly Controls.Image largePreview;
  private readonly Controls.Button import, importAll, selectPage, clear, previous, next, cancel, cancelQueue, showFailures;
  private readonly Controls.StackPanel heading;
  private readonly Controls.Grid tools;
  private readonly Controls.Grid selectionBody, selectionFooter, outcome;
  private readonly Controls.TextBlock outcomeTitle, outcomeSummary;
  private readonly Controls.TextBlock failureStatus;
  private readonly Controls.Button retryFailures, clearFailures, previousFailures, nextFailures;
  private readonly Controls.ScrollViewer failureScroll;
  private IReadOnlyList<WallpaperImportFailure>? displayedFailures;
  private int failurePage, displayedPage = -1;
  private bool changingFailures;
  private readonly Controls.ItemsControl failureItems;
  private readonly Controls.ProgressBar progress;
  private readonly Controls.ProgressBar queueProgress;
  private readonly Controls.TextBlock queueStatus;
  private readonly Controls.ScrollViewer listScroll;
  private readonly DispatcherTimer previewRefreshTimer;
  private readonly List<WallpaperImportCard> cards = new();
  private WallpaperImportCard[] filtered = Array.Empty<WallpaperImportCard>();
  private WallpaperImportCard[] visible = Array.Empty<WallpaperImportCard>();
  private CancellationTokenSource? pageCancellation;
  private CancellationTokenSource? refreshCancellation;
  private Task refreshPreviews = Task.CompletedTask;
  private Task? initialize, stop;
  private long pageRevision;
  private int page, selectedCount;
  private bool changingSelection;
  private bool closed, catalogReady, importing, showingOutcome, compact;
  private WallpaperImportCard? active;
  private Controls.ControlTemplate? cardTemplate;
  internal Wpf.FrameworkElement RootView { get; }
  internal IReadOnlyList<WallpaperImportCard> Cards => cards;
  internal IReadOnlyList<WallpaperImportCard> VisibleCards => visible;
  internal IReadOnlyList<WallpaperEngineItem> SelectedItems { get; private set; } = Array.Empty<WallpaperEngineItem>();
  internal Task PreviewsReady => Task.WhenAll(previewTasks.Append(refreshPreviews).ToArray());
  internal WallpaperImportCard? ActiveCard => active;
  internal bool IsClosed => closed;
  internal bool IsImporting => importing;
  internal WallpaperImportResult? LastResult { get; private set; }

  internal WallpaperImportWindow(Wpf.Window? owner, ManagerTheme theme,
    Func<CancellationToken, Task<IReadOnlyList<WallpaperEngineItem>>> readItems,
    IWallpaperImportQueue importQueue,
    Func<WallpaperEngineItem, CancellationToken, Task<Imaging.BitmapSource?>>? loadPreview = null,
    Func<WallpaperEngineItem, CancellationToken, Task<WallpaperImportPreviewResult?>>? fullPreview = null)
  {
    this.readItems = readItems; this.importQueue = importQueue; this.fullPreview = fullPreview;
    // Never leave a page blank while the renderer owns the preparation gate.
    // Show inexpensive covers first, then upgrade this same page in place.
    upgradeAfterLoading = loadPreview is null && fullPreview is not null;
    this.loadPreview = loadPreview is null ? (item, cancellation) => WallpaperImportPreview.LoadResultAsync(item, cancellation)
      : async (item, cancellation) =>
      {
        if (await WallpaperImportPreview.TryFullAsync(item, cancellation, fullPreview) is { } full) return full;
        var bitmap = await loadPreview(item, cancellation);
        return new WallpaperImportPreviewResult(bitmap, bitmap is null ? WallpaperImportPreviewKind.Unavailable :
          item.Kind == WallpaperKind.Video ? WallpaperImportPreviewKind.VideoThumbnail :
          item.Kind == WallpaperKind.Image && !WorkshopProjectedCover.IsProject(item) ? WallpaperImportPreviewKind.OriginalImage : WallpaperImportPreviewKind.WorkshopCover);
      };
    previewRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
    previewRefreshTimer.Tick += (_, _) => { if (IsVisible) _ = RefreshCompletedPreviewsAsync(automatic: true); };
    Title = "导入 Wallpaper Engine"; Icon = BrandResources.WindowIcon;
    Width = 1080; Height = 740; MinWidth = 620; MinHeight = 420;
    FontFamily = owner?.FontFamily ?? new Media.FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");
    FontSize = 13; UseLayoutRounding = true; SnapsToDevicePixels = true; ShowInTaskbar = true;
    WindowStartupLocation = Wpf.WindowStartupLocation.CenterScreen;
    // This modeless picker has its own taskbar entry and never disables or
    // inherits minimization from the manager's native window.
    Wpf.NameScope.SetNameScope(this, new Wpf.NameScope());
    Resources.MergedDictionaries.Add(new Wpf.ResourceDictionary { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
    theme.Register(this); SetResourceReference(BackgroundProperty, "SurfaceBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
    var root = new Controls.Grid { Margin = new Wpf.Thickness(24, 18, 24, 22) };
    root.Resources.MergedDictionaries.Add(Resources);
    root.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextBrush");
    root.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, FontFamily);
    foreach (var length in new[] { Wpf.GridLength.Auto, Wpf.GridLength.Auto, new Wpf.GridLength(1, Wpf.GridUnitType.Star), Wpf.GridLength.Auto })
      root.RowDefinitions.Add(new Controls.RowDefinition { Height = length });
    heading = Named(new Controls.StackPanel { Margin = new Wpf.Thickness(0, 0, 0, 16) }, "ImportHeading");
    heading.Children.Add(Text("选择要导入的壁纸", 23));
    heading.Children.Add(Text("预览保留完整比例。勾选喜欢的项目，或一次导入全部。", 13, "MutedBrush", new Wpf.Thickness(0, 6, 0, 0)));
    root.Children.Add(heading);
    tools = Named(new Controls.Grid { Margin = new Wpf.Thickness(0, 0, 0, 14) }, "ImportSelectionTools");
    tools.ColumnDefinitions.Add(new Controls.ColumnDefinition());
    var searchHost = new Controls.Grid();
    search = Named(new Controls.TextBox { MinHeight = 38 }, "ImportSearch");
    var watermark = Text("搜索名称", 13, "MutedBrush", new Wpf.Thickness(12, 0, 12, 0)); watermark.IsHitTestVisible = false;
    searchHost.Children.Add(search); searchHost.Children.Add(watermark); tools.Children.Add(searchHost);
    selectPage = Button("全选本页", "SelectImportPage"); clear = Button("取消所选", "ClearImportSelection");
    Controls.Grid.SetRow(tools, 1); root.Children.Add(tools);
    var body = selectionBody = new Controls.Grid { MinHeight = 0 };
    body.ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = new Wpf.GridLength(3, Wpf.GridUnitType.Star) });
    body.ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = new Wpf.GridLength(16) });
    body.ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = new Wpf.GridLength(2, Wpf.GridUnitType.Star), MinWidth = 180 });
    var library = new Controls.Grid();
    library.RowDefinitions.Add(new Controls.RowDefinition()); library.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    itemsControl = Named(new Controls.ItemsControl(), "ImportCards");
    var panel = new Wpf.FrameworkElementFactory(typeof(ResponsiveWallpaperPanel));
    panel.SetResourceReference(ResponsiveWallpaperPanel.DesiredItemWidthProperty, "ImportCardWidth"); panel.SetValue(ResponsiveWallpaperPanel.GapProperty, 12d);
    itemsControl.ItemsPanel = new Controls.ItemsPanelTemplate(panel);
    listScroll = Named(new Controls.ScrollViewer { Content = itemsControl, HorizontalScrollBarVisibility = Controls.ScrollBarVisibility.Disabled,
      VerticalScrollBarVisibility = Controls.ScrollBarVisibility.Auto, CanContentScroll = false }, "ImportListScroll");
    library.Children.Add(listScroll);
    var paging = new Controls.Grid { Margin = new Wpf.Thickness(0, 12, 0, 0) };
    paging.ColumnDefinitions.Add(new Controls.ColumnDefinition()); paging.ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = Wpf.GridLength.Auto });
    pageStatus = Named(Text("", 12, "MutedBrush"), "ImportPageStatus"); paging.Children.Add(pageStatus);
    var pageActions = new Controls.StackPanel { Orientation = Controls.Orientation.Horizontal };
    previous = Button("‹", "PreviousImportPage"); next = Button("›", "NextImportPage");
    previous.MinWidth = next.MinWidth = 36; previous.Padding = next.Padding = new Wpf.Thickness(10, 3, 10, 3);
    pageActions.Children.Add(previous); pageActions.Children.Add(next);
    Controls.Grid.SetColumn(pageActions, 1); paging.Children.Add(pageActions); Controls.Grid.SetRow(paging, 1); library.Children.Add(paging);
    body.Children.Add(library);
    var detail = new Controls.Grid();
    detail.RowDefinitions.Add(new Controls.RowDefinition());
    detail.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    var picture = new Controls.Grid();
    largePreview = Named(new Controls.Image { Stretch = Media.Stretch.Uniform, Margin = new Wpf.Thickness(12) }, "ImportLargePreview");
    previewEmpty = Text("点击壁纸查看预览", 13, "MutedBrush"); previewEmpty.TextAlignment = Wpf.TextAlignment.Center;
    picture.Children.Add(largePreview); picture.Children.Add(previewEmpty);
    var pictureFrame = Named(new Controls.Border { CornerRadius = new Wpf.CornerRadius(10), Child = picture, MinHeight = 0,
      BorderThickness = new Wpf.Thickness(1) }, "ImportPreviewFrame");
    pictureFrame.SetResourceReference(Controls.Border.BackgroundProperty, "PreviewCanvasBrush");
    pictureFrame.SetResourceReference(Controls.Border.BorderBrushProperty, "LineBrush"); detail.Children.Add(pictureFrame);
    var description = new Controls.StackPanel { Margin = new Wpf.Thickness(0, 13, 0, 0) };
    previewName = Named(Text("尚未选择", 16), "ImportPreviewName"); previewName.MaxHeight = 48;
    previewKind = Named(Text("", 12, "MutedBrush", new Wpf.Thickness(0, 5, 0, 0)), "ImportPreviewKind");
    previewHint = Named(Text("", 12, "MutedBrush", new Wpf.Thickness(0, 5, 0, 0)), "ImportPreviewHint");
    description.Children.Add(previewName); description.Children.Add(previewKind); description.Children.Add(previewHint);
    Controls.Grid.SetRow(description, 1); detail.Children.Add(description); Controls.Grid.SetColumn(detail, 2); body.Children.Add(detail);
    var contentHost = new Controls.Grid(); contentHost.Children.Add(body);
    outcome = Named(new Controls.Grid { Visibility = Wpf.Visibility.Collapsed }, "ImportOutcome");
    outcome.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    outcome.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    outcome.RowDefinitions.Add(new Controls.RowDefinition());
    outcome.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    outcomeTitle = Named(Text("", 22), "ImportOutcomeTitle"); outcome.Children.Add(outcomeTitle);
    var pages = new Controls.StackPanel { HorizontalAlignment = Wpf.HorizontalAlignment.Right, Orientation = Controls.Orientation.Horizontal };
    failureStatus = Named(Text("", 12, "MutedBrush"), "FailurePageStatus");
    failureStatus.VerticalAlignment = Wpf.VerticalAlignment.Center;
    previousFailures = Button("上一页", "PreviousFailurePage");
    nextFailures = Button("下一页", "NextFailurePage");
    pages.Children.Add(failureStatus); pages.Children.Add(previousFailures); pages.Children.Add(nextFailures);
    previousFailures.Click += (_, _) => { failurePage--; FillFailures(importQueue.ImportQueueStatus); };
    nextFailures.Click += (_, _) => { failurePage++; FillFailures(importQueue.ImportQueueStatus); };
    outcome.Children.Add(pages);
    outcomeSummary = Named(Text("", 14, "MutedBrush", new Wpf.Thickness(0, 10, 0, 14)), "ImportOutcomeSummary");
    Controls.Grid.SetRow(outcomeSummary, 1); outcome.Children.Add(outcomeSummary);
    failureItems = Named(new Controls.ItemsControl(), "ImportFailures");
    failureScroll = Named(new Controls.ScrollViewer { Content = failureItems, HorizontalScrollBarVisibility = Controls.ScrollBarVisibility.Disabled,
      VerticalScrollBarVisibility = Controls.ScrollBarVisibility.Auto }, "ImportFailureScroll");
    Controls.Grid.SetRow(failureScroll, 2); outcome.Children.Add(failureScroll);
    var failureActions = new Controls.Grid { Margin = new Wpf.Thickness(0, 14, 0, 0) };
    var back = Button("返回选择", "ReturnToImportSelection"); back.HorizontalAlignment = Wpf.HorizontalAlignment.Left;
    back.Margin = new Wpf.Thickness(0); back.Click += (_, _) => ReturnToSelection();
    var recovery = new Controls.StackPanel { Orientation = Controls.Orientation.Horizontal, HorizontalAlignment = Wpf.HorizontalAlignment.Right };
    clearFailures = Button("清空失败记录", "ClearImportFailures");
    clearFailures.ToolTip = "只清空失败记录，保留壁纸和进行中的任务";
    retryFailures = Button("重试全部失败项", "RetryImportFailures", primary: true);
    retryFailures.ToolTip = "只重试失败的任务，保存到各自原来的分组";
    clearFailures.Click += async (_, _) => await ChangeFailuresAsync(retry: false);
    retryFailures.Click += async (_, _) => await ChangeFailuresAsync(retry: true);
    recovery.Children.Add(clearFailures); recovery.Children.Add(retryFailures);
    failureActions.Children.Add(back); failureActions.Children.Add(recovery);
    Controls.Grid.SetRow(failureActions, 3); outcome.Children.Add(failureActions); contentHost.Children.Add(outcome);
    Controls.Grid.SetRow(contentHost, 2); root.Children.Add(contentHost);
    var footer = Named(new Controls.Grid { Margin = new Wpf.Thickness(0, 16, 0, 0) }, "ImportFooter");
    footer.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    footer.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    footer.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    footer.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    progress = Named(new Controls.ProgressBar { Height = 3, Minimum = 0, Maximum = 100 }, "ImportLoadProgress"); footer.Children.Add(progress);
    queueProgress = Named(new Controls.ProgressBar { Height = 3, Minimum = 0, Maximum = 100, Visibility = Wpf.Visibility.Collapsed }, "ImportQueueProgress");
    Controls.Grid.SetRow(queueProgress, 1); footer.Children.Add(queueProgress);
    var queueLine = new Controls.Grid { Margin = new Wpf.Thickness(0, 8, 0, 2) };
    queueLine.ColumnDefinitions.Add(new Controls.ColumnDefinition());
    queueLine.ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = Wpf.GridLength.Auto });
    queueStatus = Named(Text("", 12, "MutedBrush"), "ImportQueueStatus");
    queueStatus.MaxHeight = 38; queueStatus.TextTrimming = Wpf.TextTrimming.CharacterEllipsis;
    queueStatus.SetBinding(ToolTipProperty, new Binding(nameof(Controls.TextBlock.Text)) { Source = queueStatus }); queueLine.Children.Add(queueStatus);
    var queueActions = new Controls.StackPanel { Orientation = Controls.Orientation.Horizontal };
    showFailures = Button("查看失败", "ImportFailuresButton"); showFailures.Visibility = Wpf.Visibility.Collapsed;
    cancelQueue = Button("停止剩余", "CancelImportQueueButton"); cancelQueue.Visibility = Wpf.Visibility.Collapsed;
    showFailures.MinHeight = cancelQueue.MinHeight = 30;
    showFailures.Padding = cancelQueue.Padding = new Wpf.Thickness(9, 4, 9, 4);
    queueActions.Children.Add(showFailures); queueActions.Children.Add(cancelQueue);
    Controls.Grid.SetColumn(queueActions, 1); queueLine.Children.Add(queueActions); Controls.Grid.SetRow(queueLine, 2); footer.Children.Add(queueLine);
    var bottom = selectionFooter = new Controls.Grid { Margin = new Wpf.Thickness(0, 8, 0, 0) };
    bottom.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    bottom.RowDefinitions.Add(new Controls.RowDefinition { Height = Wpf.GridLength.Auto });
    status = Named(Text("正在读取已下载的壁纸…", 12, "MutedBrush"), "ImportStatus");
    status.MaxHeight = 20; status.TextTrimming = Wpf.TextTrimming.CharacterEllipsis;
    status.SetBinding(ToolTipProperty, new Binding(nameof(Controls.TextBlock.Text)) { Source = status });
    bottom.Children.Add(status);
    var actions = new Controls.WrapPanel { HorizontalAlignment = Wpf.HorizontalAlignment.Right, Margin = new Wpf.Thickness(0, 8, 0, 0) };
    importAll = Button("导入全部", "ImportAllButton"); cancel = Button("关闭", "CancelImportButton");
    import = Button("导入所选", "ImportSelectedButton", primary: true);
    actions.Children.Add(selectPage); actions.Children.Add(clear); actions.Children.Add(importAll); actions.Children.Add(cancel); actions.Children.Add(import);
    Controls.Grid.SetRow(actions, 1); bottom.Children.Add(actions); Controls.Grid.SetRow(bottom, 3); footer.Children.Add(bottom);
    Controls.Grid.SetRow(footer, 3); root.Children.Add(footer);
    RootView = ModernWindowChrome.Attach(this, Title, root, resizable: true, showBrand: false);
    RootView.SizeChanged += (_, args) => UpdateCompactLayout(args.NewSize.Height);
    search.TextChanged += (_, _) => { watermark.Visibility = search.Text.Length == 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed; RefreshFilter(); };
    selectPage.Click += (_, _) => ChangeSelection(visible, true);
    clear.Click += (_, _) => ChangeSelection(cards, false);
    previous.Click += (_, _) => ChangePage(page - 1); next.Click += (_, _) => ChangePage(page + 1);
    import.Click += async (_, _) => await BeginImportAsync(all: false); importAll.Click += async (_, _) => await BeginImportAsync(all: true);
    cancel.Click += (_, _) => Close();
    cancelQueue.Click += async (_, _) => await CancelImportAsync();
    showFailures.Click += (_, _) => ShowFailures();
    PreviewKeyDown += (_, args) =>
    {
      if (args.Key != System.Windows.Input.Key.Escape) return;
      Close(); args.Handled = true;
    };
    Loaded += async (_, _) => { await InitializeAsync(); UpdateRefreshTimer(); };
    IsVisibleChanged += (_, _) => UpdateRefreshTimer();
    StateChanged += (_, _) => UpdateRefreshTimer();
    Closed += (_, _) => { _ = StopAsync(); };
    SourceInitialized += (_, _) => ConstrainToMonitor();
    importQueue.ImportQueueChanged += QueueChanged;
    if (importQueue is INotifyPropertyChanged observable) observable.PropertyChanged += QueuePropertiesChanged;
    UpdateQueue(importQueue.ImportQueueStatus);
    UpdateCompactLayout(Height);
    RefreshStatus();
  }
  internal Task InitializeAsync() => initialize ??= InitializeCoreAsync();
  private async Task InitializeCoreAsync()
  {
    try
    {
      var discovered = await readItems(lifetime.Token);
      if (closed) return;
      var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var item in discovered)
      {
        lifetime.Token.ThrowIfCancellationRequested();
        if (unique.Add(item.WorkshopRoot + "\n" + item.WorkshopId))
        {
          var card = new WallpaperImportCard(item); card.PropertyChanged += CardChanged; cards.Add(card);
        }
        if (cards.Count % 128 == 0) await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
      }
      if (closed) return;
      catalogReady = true; RefreshFilter();
    }
    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    catch (Exception error)
    {
      if (!closed) { status.Text = error.Message; status.SetResourceReference(Controls.TextBlock.ForegroundProperty, "ErrorBrush"); progress.Visibility = Wpf.Visibility.Collapsed; }
    }
  }
  private void ChangeSelection(IEnumerable<WallpaperImportCard> targets, bool selected)
  {
    changingSelection = true;
    try { foreach (var card in targets) card.IsSelected = selected; }
    finally { changingSelection = false; RefreshStatus(); }
  }
  private void CardChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (closed || sender is not WallpaperImportCard card) return;
    if (args.PropertyName == nameof(WallpaperImportCard.IsSelected))
    {
      selectedCount += card.IsSelected ? 1 : -1;
      if (!changingSelection) { ShowPreview(card); RefreshStatus(); }
    }
    if (ReferenceEquals(card, active) && args.PropertyName is nameof(WallpaperImportCard.Thumbnail) or nameof(WallpaperImportCard.Placeholder)) ShowPreview(card);
  }
  internal void ShowPreview(WallpaperImportCard card)
  {
    if (closed || !visible.Contains(card)) return;
    active = card; largePreview.Source = card.Thumbnail;
    previewName.Text = card.Name; previewKind.Text = card.Item.ProjectType is null ? card.MediaLabel + " · " + card.Item.SizeLabel : card.MediaLabel;
    previewHint.Text = card.PreviewLabel;
    previewEmpty.Text = card.Placeholder; previewEmpty.Visibility = card.PlaceholderVisibility;
  }
  internal void RefreshFilter()
  {
    if (closed) return;
    var query = search.Text.Trim();
    filtered = cards.Where(card => card.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray(); page = 0; RefreshPage();
  }
  internal void ChangePage(int requested)
  {
    if (closed) return;
    page = Math.Clamp(requested, 0, Math.Max(0, (filtered.Length - 1) / PageSize)); RefreshPage();
  }
  private void RefreshPage()
  {
    Cancel(pageCancellation);
    Cancel(refreshCancellation); pageRevision++;
    var previousPage = visible;
    visible = filtered.Skip(page * PageSize).Take(PageSize).ToArray();
    if (active is not null && !visible.Contains(active))
    {
      active = null; largePreview.Source = null; previewName.Text = "尚未选择"; previewKind.Text = previewHint.Text = "";
      previewEmpty.Text = visible.Length == 0 ? "没有匹配项目" : "点击壁纸查看预览"; previewEmpty.Visibility = Wpf.Visibility.Visible;
    }
    foreach (var card in previousPage) if (!visible.Contains(card)) card.SetPreview(null);
    itemsControl.Items.Clear();
    foreach (var card in visible) itemsControl.Items.Add(CreateCard(card));
    listScroll.ScrollToTop(); RefreshStatus();
    if (visible.Length == 0) { progress.Visibility = Wpf.Visibility.Collapsed; return; }
    if (active is null) ShowPreview(visible[0]);
    var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); pageCancellation = cancellation;
    previewTasks.RemoveAll(task => task.IsCompleted);
    var task = LoadPageAsync(visible, cancellation); previewTasks.Add(task);
  }
  private async Task LoadPageAsync(WallpaperImportCard[] requested, CancellationTokenSource cancellation)
  {
    var index = 0; var loaded = 0;
    try
    {
      await Task.WhenAll(Worker(), Worker());
      async Task Worker()
      {
        while (index < requested.Length)
        {
          cancellation.Token.ThrowIfCancellationRequested();
          var card = requested[index++];
          if (card.Thumbnail is null)
          {
            card.IsLoading = true;
            await decodeSlots.WaitAsync(cancellation.Token);
            try
            {
              var result = await loadPreview(card.Item, cancellation.Token);
              cancellation.Token.ThrowIfCancellationRequested();
              if (!closed) card.SetPreview(result);
            }
            finally { decodeSlots.Release(); }
          }
          if (closed || cancellation.IsCancellationRequested) return;
          card.IsLoading = false; loaded++;
          if (ReferenceEquals(pageCancellation, cancellation)) { progress.Value = loaded * 100d / requested.Length; progress.Visibility = Wpf.Visibility.Visible; }
        }
      }
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    catch (Exception)
    {
      if (!closed && ReferenceEquals(pageCancellation, cancellation)) foreach (var card in requested) card.IsLoading = false;
    }
    finally
    {
      if (ReferenceEquals(pageCancellation, cancellation)) { pageCancellation = null; if (!closed) progress.Visibility = Wpf.Visibility.Collapsed; }
      cancellation.Dispose();
    }
    if (upgradeAfterLoading && !closed && ReferenceEquals(requested, visible)) await RefreshCompletedPreviewsAsync();
  }
  private void UpdateRefreshTimer()
  {
    if (!closed && IsLoaded && IsVisible && WindowState != Wpf.WindowState.Minimized && fullPreview is not null) previewRefreshTimer.Start();
    else { previewRefreshTimer.Stop(); Cancel(refreshCancellation); }
  }
  internal Task RefreshCompletedPreviewsAsync(bool automatic = false)
  {
    if (closed || showingOutcome || !catalogReady || fullPreview is null || pageCancellation is not null || WindowState == Wpf.WindowState.Minimized)
      return Task.CompletedTask;
    if (!refreshPreviews.IsCompleted) return refreshPreviews;
    var now = DateTime.UtcNow;
    var pending = visible.Where(card => card.CanUpgrade && (!automatic || card.RetryAfterUtc <= now)).ToArray();
    if (pending.Length == 0) return Task.CompletedTask;
    var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); refreshCancellation = cancellation;
    return refreshPreviews = RefreshCompletedPreviewsCoreAsync(pending, pageRevision, cancellation, automatic);
  }
  private async Task RefreshCompletedPreviewsCoreAsync(WallpaperImportCard[] requested, long revision,
    CancellationTokenSource cancellation, bool automatic)
  {
    var index = 0;
    try
    {
      await Task.WhenAll(Worker(), Worker());
      async Task Worker()
      {
        while (index < requested.Length)
        {
          cancellation.Token.ThrowIfCancellationRequested();
          var card = requested[index++];
          await decodeSlots.WaitAsync(cancellation.Token);
          try
          {
            var started = DateTime.UtcNow;
            var result = await WallpaperImportPreview.TryFullAsync(card.Item, cancellation.Token, fullPreview);
            if (result is null && automatic && upgradeAfterLoading && card.Thumbnail is null)
            {
              // A late or restored author cover is useful even when recording
              // is disabled or this project has no supported motion source.
              var restored = await loadPreview(card.Item, cancellation.Token);
              if (restored.Bitmap is not null) result = restored;
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (!closed && revision == pageRevision && visible.Contains(card))
            {
              if (result is not null) card.SetPreview(result);
              // A missing manifest is cheap. Do not repeatedly open a failed
              // codec or hash a large, stale project at the same frequency.
              else if (card.Item.Kind == WallpaperKind.Video || automatic && DateTime.UtcNow - started > TimeSpan.FromMilliseconds(250))
                card.RetryAfterUtc = DateTime.UtcNow.AddSeconds(30);
            }
          }
          finally { decodeSlots.Release(); }
        }
      }
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    catch (Exception) { /* Keep the existing labelled cover if a cache is temporarily unavailable. */ }
    finally
    {
      if (ReferenceEquals(refreshCancellation, cancellation)) refreshCancellation = null;
      cancellation.Dispose();
    }
  }
  private Primitives.ToggleButton CreateCard(WallpaperImportCard card)
  {
    var button = new Primitives.ToggleButton { DataContext = card, HorizontalContentAlignment = Wpf.HorizontalAlignment.Stretch,
      VerticalContentAlignment = Wpf.VerticalAlignment.Stretch, Padding = new Wpf.Thickness(0), ToolTip = card.Name };
    button.Template = cardTemplate ??= (Controls.ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
      <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="ToggleButton">
        <Border x:Name="Card" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" CornerRadius="10" BorderThickness="1"
                Background="{DynamicResource RaisedBrush}" BorderBrush="{DynamicResource CardBorderBrush}" Padding="8">
          <ContentPresenter/>
        </Border><ControlTemplate.Triggers>
          <Trigger Property="IsChecked" Value="True"><Setter TargetName="Card" Property="BorderBrush" Value="{DynamicResource AccentBrush}"/>
            <Setter TargetName="Card" Property="Background" Value="{DynamicResource SelectionBrush}"/></Trigger>
          <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="Card" Property="BorderBrush" Value="{DynamicResource AccentBrush}"/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
      """);
    button.SetBinding(Primitives.ToggleButton.IsCheckedProperty, new Binding(nameof(WallpaperImportCard.IsSelected)) { Mode = System.Windows.Data.BindingMode.TwoWay });
    var content = new Controls.StackPanel();
    var frame = new ImportCardPreviewFrame();
    frame.SetResourceReference(MaxHeightProperty, "ImportCardPreviewMaxHeight");
    var picture = new Controls.Grid();
    var image = new Controls.Image { Stretch = Media.Stretch.Uniform, Margin = new Wpf.Thickness(4) };
    image.SetBinding(Controls.Image.SourceProperty, new Binding(nameof(WallpaperImportCard.Thumbnail))); picture.Children.Add(image);
    var placeholder = Text("", 12, "MutedBrush"); placeholder.TextAlignment = Wpf.TextAlignment.Center;
    placeholder.SetBinding(Controls.TextBlock.TextProperty, new Binding(nameof(WallpaperImportCard.Placeholder)));
    placeholder.SetBinding(VisibilityProperty, new Binding(nameof(WallpaperImportCard.PlaceholderVisibility))); picture.Children.Add(placeholder);
    var mark = new Controls.Border { CornerRadius = new Wpf.CornerRadius(10), Width = 22, Height = 22,
      HorizontalAlignment = Wpf.HorizontalAlignment.Right, VerticalAlignment = Wpf.VerticalAlignment.Top, Margin = new Wpf.Thickness(5),
      Child = new Controls.TextBlock { Text = "✓", HorizontalAlignment = Wpf.HorizontalAlignment.Center, VerticalAlignment = Wpf.VerticalAlignment.Center } };
    mark.SetResourceReference(Controls.Border.BackgroundProperty, "AccentBrush"); mark.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "OnAccentBrush");
    mark.SetBinding(VisibilityProperty, new Binding(nameof(WallpaperImportCard.IsSelected)) { Converter = new Controls.BooleanToVisibilityConverter() }); picture.Children.Add(mark);
    var background = new Controls.Border { CornerRadius = new Wpf.CornerRadius(6), Child = picture };
    background.SetResourceReference(Controls.Border.BackgroundProperty, "PreviewCanvasBrush"); frame.Child = background; content.Children.Add(frame);
    var title = Text(card.Name, 13, "TextBrush", new Wpf.Thickness(2, 9, 2, 3)); title.MaxHeight = 40; title.TextTrimming = Wpf.TextTrimming.CharacterEllipsis;
    content.Children.Add(title);
    var detail = Text("", 11, "MutedBrush", new Wpf.Thickness(2, 0, 2, 2));
    detail.SetBinding(Controls.TextBlock.TextProperty, new Binding(nameof(WallpaperImportCard.Detail))); content.Children.Add(detail);
    button.Content = content; button.Click += (_, _) => ShowPreview(card); return button;
  }
  private void RefreshStatus()
  {
    if (closed) return;
    UpdateSectionVisibility();
    var count = selectedCount;
    status.Text = !catalogReady ? "正在读取已下载的壁纸…" : cards.Count == 0 ? "没有找到可导入的壁纸" :
      $"共 {cards.Count} 个 · 已选 {count} 个";
    pageStatus.Text = filtered.Length == 0 ? "没有匹配项目" : $"{page + 1} / {(filtered.Length + PageSize - 1) / PageSize} 页 · {filtered.Length} 个";
    import.Content = count == 0 ? "导入所选" : $"导入所选 ({count})";
    var accepting = importQueue.CanEnqueueImports && !importQueue.ImportQueueStatus.IsStopping && !importQueue.ImportQueueStatus.IsStopped;
    retryFailures.IsEnabled = clearFailures.IsEnabled = accepting && !changingFailures && importQueue.ImportQueueStatus.FailedCount > 0;
    import.IsEnabled = accepting && catalogReady && count > 0; importAll.IsEnabled = accepting && catalogReady && cards.Count > 0;
    selectPage.IsEnabled = visible.Length > 0; clear.IsEnabled = count > 0;
    previous.IsEnabled = page > 0; next.IsEnabled = (page + 1) * PageSize < filtered.Length;
    search.IsEnabled = catalogReady; selectionBody.IsEnabled = true;
  }
  internal IReadOnlyList<WallpaperEngineItem> CaptureSelection(bool all) => (all ? cards : cards.Where(card => card.IsSelected)).Select(card => card.Item).ToArray();
  internal async Task BeginImportAsync(bool all)
  {
    if (closed || !catalogReady || !importQueue.CanEnqueueImports) return;
    var selected = CaptureSelection(all); if (selected.Count == 0) return;
    SelectedItems = selected;
    try
    {
      // Once clicked, the request belongs to the application queue. Closing
      // this window only cancels its catalog/preview reads.
      var result = await importQueue.EnqueueWallpaperEngineAsync(selected);
      if (closed) return;
      status.Text = result.AddedCount > 0 ? $"已加入队列 {result.AddedCount} 个" : "所选项目已经在队列中";
      if (result.DuplicateCount > 0) status.Text += $" · {result.DuplicateCount} 个重复任务已跳过";
      status.SetResourceReference(Controls.TextBlock.ForegroundProperty, "MutedBrush");
    }
    catch (Exception error)
    {
      if (!closed) { status.Text = error.Message; status.SetResourceReference(Controls.TextBlock.ForegroundProperty, "ErrorBrush"); }
    }
  }
  private void QueueChanged(object? sender, WallpaperImportQueueSnapshot snapshot)
  {
    if (closed) return;
    if (Dispatcher.CheckAccess()) UpdateQueue(snapshot);
    else Dispatcher.BeginInvoke(new Action(() => { if (!closed) UpdateQueue(snapshot); }));
  }
  private void QueuePropertiesChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (closed || args.PropertyName is not ("IsUpdateReserved" or nameof(IWallpaperImportQueue.CanEnqueueImports))) return;
    if (Dispatcher.CheckAccess()) RefreshStatus();
    else Dispatcher.BeginInvoke(new Action(() => { if (!closed) RefreshStatus(); }));
  }
  private void UpdateQueue(WallpaperImportQueueSnapshot snapshot)
  {
    if (closed) return;
    importing = snapshot.IsBusy;
    LastResult = new(snapshot.CompletedCount, snapshot.Failures, snapshot.CancelledCount > 0);
    queueStatus.Text = snapshot.IsStopping ? "正在停止导入，未完成任务下次继续…" : snapshot.IsProcessing
      ? $"{snapshot.Stage} · {snapshot.CurrentName} · 待处理 {snapshot.PendingCount}"
      : snapshot.IsStopped ? snapshot.Stage.Length > 0 ? snapshot.Stage : "导入队列已停止"
      : snapshot.PendingCount > 0 ? $"等待导入 {snapshot.PendingCount} 个项目"
      : snapshot.CompletedCount + snapshot.FailedCount + snapshot.CancelledCount > 0
        ? $"已导入 {snapshot.CompletedCount} · 失败 {snapshot.FailedCount}" + (snapshot.CancelledCount > 0 ? $" · 已停止 {snapshot.CancelledCount}" : "") +
          (snapshot.CompletedTargets.Count > 0 ? $" · 本次已保存到 {string.Join("、", snapshot.CompletedTargets)}" : "")
        : "导入任务在后台完成，关闭此窗口仍会继续";
    var total = snapshot.BatchTotalCount;
    var processed = Math.Clamp(snapshot.BatchCompletedCount, 0, Math.Max(0, total));
    if (total > 0) queueStatus.Text = $"已处理 {processed}/{total} · {queueStatus.Text}";
    queueProgress.Visibility = snapshot.IsBusy || total > 0 || snapshot.CompletedCount > 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
    queueProgress.IsIndeterminate = snapshot.IsBusy && total <= 0;
    queueProgress.Value = total > 0 ? processed * 100d / total : snapshot.CompletedCount > 0 && !snapshot.IsBusy ? 100 : 0;
    queueProgress.SetResourceReference(Controls.ProgressBar.ForegroundProperty, snapshot.IsBusy || snapshot.CancelledCount > 0 ||
      snapshot.PendingCount > 0 ? "ProgressBrush" : snapshot.FailedCount > 0 ? "ErrorBrush" : "SuccessBrush");
    cancelQueue.Visibility = snapshot.IsBusy ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
    cancelQueue.IsEnabled = snapshot.IsBusy && !snapshot.IsStopping;
    showFailures.Visibility = snapshot.FailedCount > 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
    showFailures.Content = $"查看失败 ({snapshot.FailedCount})";
    if (showingOutcome) FillFailures(snapshot);
    RefreshStatus();
  }
  private void ShowFailures()
  {
    if (closed) return;
    Cancel(refreshCancellation);
    displayedFailures = null; displayedPage = -1; failurePage = 0;
    showingOutcome = true; outcome.Visibility = Wpf.Visibility.Visible; selectionBody.Visibility = Wpf.Visibility.Collapsed;
    FillFailures(importQueue.ImportQueueStatus); RefreshStatus();
  }
  private void FillFailures(WallpaperImportQueueSnapshot snapshot)
  {
    outcomeTitle.Text = "未完成的导入";
    outcomeSummary.Text = $"已导入 {snapshot.CompletedCount} 个，失败 {snapshot.FailedCount} 个。重试时会保留原目标分组。";
    int count = Math.Max(1, (snapshot.Failures.Count + FailurePageSize - 1) / FailurePageSize);
    failurePage = Math.Clamp(failurePage, 0, count - 1);
    failureStatus.Text = $"{failurePage + 1} / {count} 页";
    failureStatus.Visibility = previousFailures.Visibility = nextFailures.Visibility = count > 1 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
    previousFailures.IsEnabled = failurePage > 0; nextFailures.IsEnabled = failurePage + 1 < count;
    if (displayedPage == failurePage && ReferenceEquals(snapshot.Failures, displayedFailures)) return;
    if (displayedPage != failurePage) failureScroll.ScrollToTop();
    displayedPage = failurePage; displayedFailures = snapshot.Failures;
    failureItems.Items.Clear();
    foreach (var failure in snapshot.Failures.Skip(failurePage * FailurePageSize).Take(FailurePageSize))
    {
      var panel = new Controls.StackPanel { Margin = new Wpf.Thickness(12, 10, 12, 10) };
      panel.Children.Add(Text($"{failure.Name}  ·  {importQueue.DescribeImportTarget(failure.TargetGroupId)}", 14));
      panel.Children.Add(Text(failure.Message, 12, "ErrorBrush", new Wpf.Thickness(0, 6, 0, 0)));
      var border = new Controls.Border { Child = panel, CornerRadius = new Wpf.CornerRadius(8), Margin = new Wpf.Thickness(0, 0, 0, 8) };
      border.SetResourceReference(Controls.Border.BackgroundProperty, "RaisedBrush"); failureItems.Items.Add(border);
    }
  }
  private async Task ChangeFailuresAsync(bool retry)
  {
    if (closed || changingFailures || !importQueue.CanEnqueueImports) return;
    changingFailures = true; RefreshStatus();
    try
    {
      if (retry) await importQueue.RetryFailedImportsAsync();
      else await importQueue.ClearFailedImportsAsync();
      if (!closed) ReturnToSelection();
    }
    catch (Exception error) { if (!closed) outcomeSummary.Text = error.Message; }
    finally { changingFailures = false; if (!closed) RefreshStatus(); }
  }
  internal Task CancelImportAsync() => CancelQueueCoreAsync();
  private async Task CancelQueueCoreAsync()
  {
    if (closed) return;
    cancelQueue.IsEnabled = false;
    try { await importQueue.CancelWallpaperImportsAsync(); }
    catch (Exception error)
    { if (!closed) { status.Text = error.Message; status.SetResourceReference(Controls.TextBlock.ForegroundProperty, "ErrorBrush"); } }
    finally { if (!closed) UpdateQueue(importQueue.ImportQueueStatus); }
  }
  internal void ReturnToSelection()
  {
    if (closed) return;
    showingOutcome = false; outcome.Visibility = Wpf.Visibility.Collapsed; selectionBody.Visibility = Wpf.Visibility.Visible;
    RefreshStatus(); _ = RefreshCompletedPreviewsAsync();
  }
  internal Task StopAsync()
  {
    if (stop is not null) return stop;
    closed = true; lifetime.Cancel(); Cancel(pageCancellation);
    importQueue.ImportQueueChanged -= QueueChanged;
    if (importQueue is INotifyPropertyChanged observable) observable.PropertyChanged -= QueuePropertiesChanged;
    previewRefreshTimer.Stop(); Cancel(refreshCancellation);
    return stop = StopCoreAsync();
  }
  private async Task StopCoreAsync()
  {
    try
    {
      var tasks = previewTasks.ToList();
      tasks.Add(refreshPreviews);
      if (initialize is not null) tasks.Add(initialize);
      await Task.WhenAll(tasks);
    }
    finally
    {
      foreach (var card in cards) { card.PropertyChanged -= CardChanged; card.SetPreview(null); }
      largePreview.Source = null; itemsControl.Items.Clear(); previewTasks.Clear();
      lifetime.Dispose(); decodeSlots.Dispose();
    }
  }
  public ValueTask DisposeAsync() => new(StopAsync());
  private static void Cancel(CancellationTokenSource? source) { try { source?.Cancel(); } catch (ObjectDisposedException) { } }
  internal void ConstrainToWorkArea(double width, double height)
  {
    if (!double.IsFinite(width) || !double.IsFinite(height) || width < 100 || height < 100) return;
    MaxWidth = Math.Max(100, width - 24); MaxHeight = Math.Max(100, height - 24);
    MinWidth = Math.Min(620, MaxWidth); MinHeight = Math.Min(420, MaxHeight);
    Width = Math.Min(1080, MaxWidth); Height = Math.Min(740, MaxHeight);
    UpdateCompactLayout(Height);
  }
  private void UpdateCompactLayout(double height)
  {
    if (!double.IsFinite(height) || height <= 0) return;
    compact = height < 580;
    Resources["ImportCardWidth"] = compact ? 180d : 210d;
    Resources["ImportCardPreviewMaxHeight"] = compact ? 112d : double.PositiveInfinity;
    UpdateSectionVisibility();
  }
  private void UpdateSectionVisibility()
  {
    heading.Visibility = compact || showingOutcome ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
    tools.Visibility = showingOutcome ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
    selectionFooter.Visibility = showingOutcome ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
  }
  private sealed class ImportCardPreviewFrame : Controls.Decorator
  {
    protected override Wpf.Size MeasureOverride(Wpf.Size available)
    {
      var width = double.IsFinite(available.Width) ? Math.Max(1, available.Width) : 226;
      // Respect the compact-height budget while measuring the child, so Uniform
      // fits the entire image instead of clipping an already-arranged tall frame.
      var size = new Wpf.Size(width, Math.Min(width * 9 / 16, MaxHeight));
      Child?.Measure(size);
      return size;
    }
    protected override Wpf.Size ArrangeOverride(Wpf.Size finalSize)
    {
      Child?.Arrange(new Wpf.Rect(new Wpf.Point(), finalSize));
      return finalSize;
    }
  }
  protected override void OnDpiChanged(Wpf.DpiScale oldDpi, Wpf.DpiScale newDpi) { base.OnDpiChanged(oldDpi, newDpi); ConstrainToMonitor(); }
  private void ConstrainToMonitor()
  {
    var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle; if (handle == IntPtr.Zero) return;
    var info = new MonitorInformation { Size = Marshal.SizeOf<MonitorInformation>() };
    if (GetMonitorInfo(MonitorFromWindow(handle, 2), ref info))
    { var dpi = Media.VisualTreeHelper.GetDpi(this); ConstrainToWorkArea((info.Work.Right - info.Work.Left) / dpi.DpiScaleX, (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY); }
  }
  [StructLayout(LayoutKind.Sequential)] private struct Rectangle { public int Left, Top, Right, Bottom; }
  [StructLayout(LayoutKind.Sequential)] private struct MonitorInformation { public int Size; public Rectangle Monitor, Work; public uint Flags; }
  [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInformation info);
  private T Named<T>(T element, string name) where T : Wpf.FrameworkElement { element.Name = name; RegisterName(name, element); return element; }
  private Controls.Button Button(string label, string name, bool primary = false)
  {
    var button = Named(new Controls.Button { Content = label, MinHeight = 34, MinWidth = 76, Padding = new Wpf.Thickness(12, 6, 12, 6),
      Margin = new Wpf.Thickness(8, 0, 0, 0) }, name);
    if (primary) button.SetResourceReference(StyleProperty, "PrimaryButton"); return button;
  }
  private static Controls.TextBlock Text(string value, double size, string resource = "TextBrush", Wpf.Thickness? margin = null)
  {
    var text = new Controls.TextBlock { Text = value, FontSize = size, TextWrapping = Wpf.TextWrapping.Wrap, Margin = margin ?? new Wpf.Thickness(0) };
    text.SetResourceReference(Controls.TextBlock.ForegroundProperty, resource); return text;
  }
}
