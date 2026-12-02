using System.Windows;
using System.Windows.Controls;
using WpfButton = System.Windows.Controls.Button;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfListBox = System.Windows.Controls.ListBox;
using WpfSelectionMode = System.Windows.Controls.SelectionMode;
using WpfOrientation = System.Windows.Controls.Orientation;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace CodexDreamSkin.Manager;

// Dialogs only collect choices and display operation results. Library updates
// and wallpaper transactions remain in the view model.
internal static class ManagerDialogs
{
  internal static System.Windows.Window CreateMessageDialog(System.Windows.Window? owner,
    string title, string message, bool isError = false)
  {
    var window = Create(owner, title, 560, null);
    if (owner is null) window.ShowInTaskbar = true;
    var panel = AutoRows(3, new Thickness(26, 18, 26, 24));
    var heading = Named(window, new TextBlock
    {
      Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold,
      TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16),
    }, "MessageHeading");
    if (isError) heading.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
    panel.Children.Add(heading);
    var text = Named(window, new WpfTextBox
    {
      Text = message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
      BorderThickness = new Thickness(0), Padding = new Thickness(0),
      MaxHeight = Math.Max(120, Math.Min(400, SystemParameters.WorkArea.Height - 220)),
      VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
      HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    }, "MessageBody");
    text.SetResourceReference(WpfTextBox.BackgroundProperty, "SurfaceBrush");
    Grid.SetRow(text, 1); panel.Children.Add(text);
    var actions = Actions();
    var close = Named(window, Button("知道了", primary: true), "MessageConfirmButton");
    close.IsDefault = true; close.IsCancel = true;
    close.Click += (_, _) => window.DialogResult = true;
    actions.Children.Add(close); Grid.SetRow(actions, 2); panel.Children.Add(actions);
    SetContent(window, panel);
    return window;
  }

  // A shutdown dispatcher cannot safely display another WPF window. Report
  // that fact to the caller for logging; never fall back to a stale WinForms
  // MessageBox that would keep the already-closed manager process alive.
  internal static bool TryShowMessage(string title, string message, bool isError, out Exception? displayError)
  {
    displayError = null;
    if (System.Windows.Application.Current?.Dispatcher.HasShutdownStarted == true ||
        System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread)?.HasShutdownStarted == true)
      return false;
    if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
    {
      Exception? workerError = null;
      var displayed = false;
      var thread = new Thread(() => displayed = TryShowMessage(title, message, isError, out workerError))
        { IsBackground = true, Name = "codex dream skin message" };
      thread.SetApartmentState(ApartmentState.STA);
      thread.Start();
      thread.Join();
      displayError = workerError;
      return displayed;
    }
    try
    {
      var window = CreateMessageDialog(null, title, message, isError);
      window.ShowDialog();
      return true;
    }
    catch (Exception error) { displayError = error; return false; }
  }

  internal static string? Prompt(System.Windows.Window owner, string title, string label)
  {
    var window = CreateGroupPrompt(owner, title, label);
    var input = (WpfTextBox)window.FindName("GroupNameInput");
    return window.ShowDialog() == true ? input.Text.Trim() : null;
  }

  internal static System.Windows.Window CreateGroupPrompt(System.Windows.Window? owner,
    string title = "新建分组", string label = "分组名称")
  {
    var window = Create(owner, title, 400, null);
    var panel = AutoRows(3, new Thickness(22));
    panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
    var input = Named(window, new WpfTextBox { MaxLength = WallpaperLibraryState.MaximumGroupNameLength, MinHeight = 36 }, "GroupNameInput");
    Grid.SetRow(input, 1); panel.Children.Add(input);
    var actions = Actions();
    var cancel = Named(window, Button("取消"), "PromptCancelButton"); cancel.IsCancel = true;
    var save = Named(window, Button("创建", primary: true), "PromptConfirmButton"); save.IsDefault = true;
    save.Click += (_, _) => window.DialogResult = true;
    actions.Children.Add(cancel); actions.Children.Add(save); Grid.SetRow(actions, 2); panel.Children.Add(actions);
    SetContent(window, panel);
    window.Loaded += (_, _) => input.Focus();
    return window;
  }

  internal static bool ConfirmWallpaperDeletion(System.Windows.Window owner, string title, string directory) =>
    CreateWallpaperDeletionDialog(owner, title, directory).ShowDialog() == true;

  internal static System.Windows.Window CreateWallpaperDeletionDialog(System.Windows.Window? owner, string title, string directory)
  {
    var window = Create(owner, "删除源文件（回收站）", 580, null);
    var panel = AutoRows(5, new Thickness(24));
    var name = Named(window, new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap,
      FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) }, "DeletionProjectName");
    panel.Children.Add(name);
    var explanation = new TextBlock
    {
      Text = "整个工坊项目将移入回收站，包括该项目目录中的全部文件。此操作不自动取消 Steam 订阅。",
      TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16),
    };
    Grid.SetRow(explanation, 1); panel.Children.Add(explanation);
    var label = new TextBlock { Text = "项目目录", Margin = new Thickness(0, 0, 0, 8) };
    label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
    Grid.SetRow(label, 2); panel.Children.Add(label);
    var path = Named(window, new WpfTextBox
    {
      Text = directory, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
      VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
      MinHeight = 48, MaxHeight = 180, Padding = new Thickness(12),
    }, "DeletionDirectoryText");
    Grid.SetRow(path, 3); panel.Children.Add(path);
    var actions = Actions();
    var cancel = Named(window, Button("取消"), "DeletionCancelButton");
    cancel.IsCancel = true; cancel.IsDefault = true;
    var delete = Named(window, Button("移入回收站"), "DeleteSourceConfirmButton");
    delete.SetResourceReference(FrameworkElement.StyleProperty, "DangerButton");
    delete.Click += (_, _) => window.DialogResult = true;
    actions.Children.Add(cancel); actions.Children.Add(delete);
    Grid.SetRow(actions, 4); panel.Children.Add(actions);
    SetContent(window, panel);
    return window;
  }

  internal static async Task ImportWallpaperEngineAsync(System.Windows.Window owner, ManagerViewModel model)
  {
    var window = Create(owner, "Wallpaper Engine", 720, 580);
    var root = new Grid { Margin = new Thickness(24) };
    root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
    root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    var search = new WpfTextBox { Margin = new Thickness(0, 0, 0, 14) };
    root.Children.Add(search);
    var list = new WpfListBox { SelectionMode = WpfSelectionMode.Extended, DisplayMemberPath = nameof(WallpaperEngineItem.Name) };
    Grid.SetRow(list, 1); root.Children.Add(list);
    var status = Status(); status.Text = "正在读取已下载的壁纸…";
    Grid.SetRow(status, 2); root.Children.Add(status);
    var actions = Actions();
    var all = Button("导入全部"); all.IsEnabled = false;
    all.Click += (_, _) => { list.SelectAll(); window.DialogResult = true; };
    var cancel = Button("关闭"); cancel.IsCancel = true;
    var import = Button("导入所选", primary: true); import.IsEnabled = false;
    actions.Children.Add(all); actions.Children.Add(cancel); actions.Children.Add(import);
    Grid.SetRow(actions, 3); root.Children.Add(actions);
    SetContent(window, root);
    IReadOnlyList<WallpaperEngineItem> items = Array.Empty<WallpaperEngineItem>();
    var closed = false;
    window.Closed += (_, _) => closed = true;
    search.TextChanged += (_, _) =>
    {
      list.ItemsSource = items.Where(item => item.Name.Contains(search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToArray();
      all.IsEnabled = list.Items.Count > 0;
    };
    list.SelectionChanged += (_, _) => import.IsEnabled = list.SelectedItems.Count > 0;
    import.Click += (_, _) => window.DialogResult = true;
    window.Loaded += async (_, _) =>
    {
      try
      {
        items = await model.GetWallpaperEngineAsync();
        if (closed) return;
        list.ItemsSource = items;
        all.IsEnabled = items.Count > 0;
        status.Text = $"{items.Count} 个壁纸";
      }
      catch (Exception error) { if (!closed) ShowError(status, error); }
    };
    if (window.ShowDialog() == true)
      await model.ImportWallpaperEngineAsync(list.SelectedItems.Cast<WallpaperEngineItem>().ToArray());
  }

  internal static async Task SelectSavedThemeAsync(System.Windows.Window owner, ManagerViewModel model)
  {
    var window = Create(owner, "已保存主题", 650, 520);
    var root = new Grid { Margin = new Thickness(24) };
    root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
    root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    var list = new WpfListBox { DisplayMemberPath = nameof(SavedTheme.Name), MinHeight = 140 };
    root.Children.Add(list);
    var status = Status(); status.Text = "正在读取主题…"; Grid.SetRow(status, 1); root.Children.Add(status);
    var saveRow = new Grid { Margin = new Thickness(0, 12, 0, 0) };
    saveRow.ColumnDefinitions.Add(new ColumnDefinition()); saveRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
    var name = new WpfTextBox { MaxLength = 80, ToolTip = "主题名称", Margin = new Thickness(0, 0, 10, 0) };
    saveRow.Children.Add(name);
    var save = Button("保存当前壁纸"); Grid.SetColumn(save, 1); saveRow.Children.Add(save);
    Grid.SetRow(saveRow, 2); root.Children.Add(saveRow);
    var actions = Actions();
    var cancel = Button("关闭"); cancel.IsCancel = true;
    var select = Button("选择并预览", primary: true); select.IsEnabled = false;
    actions.Children.Add(cancel); actions.Children.Add(select); Grid.SetRow(actions, 3); root.Children.Add(actions);
    SetContent(window, root);
    var closed = false;
    window.Closed += (_, _) => closed = true;
    list.SelectionChanged += (_, _) => select.IsEnabled = list.SelectedItem is SavedTheme;
    select.Click += (_, _) => window.DialogResult = true;
    async Task Reload(string? selectedId = null)
    {
      try
      {
        var themes = await model.GetSavedThemesAsync();
        if (closed) return;
        list.ItemsSource = themes;
        list.SelectedItem = themes.FirstOrDefault(theme => theme.Id == selectedId);
        status.Text = $"{themes.Count} 个主题";
        status.ClearValue(TextBlock.ForegroundProperty);
      }
      catch (Exception error) { if (!closed) ShowError(status, error); }
    }
    window.Loaded += async (_, _) => await Reload();
    save.Click += async (_, _) =>
    {
      if (string.IsNullOrWhiteSpace(name.Text)) { name.Focus(); return; }
      save.IsEnabled = false;
      try
      {
        var saved = await model.SaveCurrentThemeAsync(name.Text.Trim());
        await Reload(saved.Id);
        if (!closed) { name.Clear(); status.Text = $"已保存：{saved.Name}"; }
      }
      catch (Exception error) { if (!closed) ShowError(status, error); }
      finally { if (!closed) save.IsEnabled = true; }
    };
    if (window.ShowDialog() == true && list.SelectedItem is SavedTheme selected)
      await model.SelectSavedThemeAsync(selected);
  }

  private static System.Windows.Window Create(System.Windows.Window? owner, string title, double width, double? height)
  {
    var window = new System.Windows.Window
    {
      Title = BrandResources.Title(title), Width = width, MinWidth = height.HasValue ? 340 : width,
      WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowInTaskbar = false,
      FontFamily = owner?.FontFamily ?? new System.Windows.Media.FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"),
      FontSize = 13, UseLayoutRounding = true, SnapsToDevicePixels = true,
      Icon = BrandResources.WindowIcon,
    };
    NameScope.SetNameScope(window, new NameScope());
    if (height.HasValue)
    { window.Height = height.Value; window.MinHeight = Math.Min(height.Value, 300); window.ResizeMode = ResizeMode.CanResize; }
    else
    { window.MaxWidth = width; window.SizeToContent = SizeToContent.Height; window.ResizeMode = ResizeMode.NoResize; }
    // Assigning an unshown owner can create its HWND. Layout-only fixtures and
    // build-only factories must not create, show or activate native windows.
    if (owner?.IsVisible == true) { window.Owner = owner; window.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
    window.Resources.MergedDictionaries.Add(new ResourceDictionary
      { Source = new Uri("/CodexDreamSkinManager;component/ManagerStyles.xaml", UriKind.Relative) });
    var theme = owner is ManagerWindow manager ? manager.Theme : new ManagerTheme(isLight: false);
    theme.Register(window);
    window.SetResourceReference(System.Windows.Window.BackgroundProperty, "SurfaceBrush");
    window.SetResourceReference(System.Windows.Window.ForegroundProperty, "TextBrush");
    return window;
  }
  private static void SetContent(System.Windows.Window window, FrameworkElement content)
  {
    // Keep resources with the content as well, so a preview can measure and
    // render a dialog without showing its native window.
    content.Resources.MergedDictionaries.Add(window.Resources);
    content.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextBrush");
    content.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, window.FontFamily);
    if (!double.IsNaN(window.Height))
    {
      window.Height += ModernWindowChrome.TitleBarHeight;
      window.MinHeight += ModernWindowChrome.TitleBarHeight;
    }
    ModernWindowChrome.Attach(window, window.Title, content, window.ResizeMode == ResizeMode.CanResize);
  }
  private static Grid AutoRows(int count, Thickness margin)
  {
    var grid = new Grid { Margin = margin };
    for (var index = 0; index < count; index++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    return grid;
  }
  private static T Named<T>(System.Windows.Window window, T element, string name) where T : FrameworkElement
  { element.Name = name; window.RegisterName(name, element); return element; }
  private static TextBlock Status() => new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
  private static StackPanel Actions() => new() { Orientation = WpfOrientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
  private static WpfButton Button(string label, bool primary = false)
  {
    var button = new WpfButton { Content = label, MinWidth = 88, MinHeight = 36, Margin = new Thickness(8, 0, 0, 0) };
    if (primary) button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
    return button;
  }
  private static void ShowError(TextBlock status, Exception error)
  {
    status.Text = error.Message;
    status.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
  }
}
