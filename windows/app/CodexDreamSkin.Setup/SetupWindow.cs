using CodexDreamSkin.Manager;
using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace CodexDreamSkin.Setup;

internal sealed class SetupWindow : Window
{
  private readonly SetupPayload? payload;
  private readonly InstallEngine? engine;
  private readonly bool uninstall;
  private readonly TextBox directory;
  private readonly Button browse, action, cancel;
  private readonly TextBlock status;
  private readonly ProgressBar progress;
  private bool busy;
  private long operationRevision;
  public bool Completed { get; private set; }

  public SetupWindow(SetupPayload? payload, string root, bool uninstall, InstallEngine? engine)
  {
    this.payload = payload; this.engine = engine; this.uninstall = uninstall;
    Width = 760; Height = 590; MinWidth = 680; MinHeight = 520; WindowStartupLocation = WindowStartupLocation.CenterScreen;
    Background = Brush("#101416"); Foreground = Brush("#F0F5F3"); FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
    FontSize = 14;
    foreach (var (name, color) in new[] { ("CanvasBrush", "#101416"), ("SurfaceBrush", "#191E20"), ("TextBrush", "#F0F5F3"),
      ("MutedBrush", "#A2B2AD"), ("LineBrush", "#303B3D"), ("HoverBrush", "#232B2D"), ("DangerBrush", "#A93446"),
      ("OnColorBrush", "#FFFFFF"), ("AccentBrush", "#16816F") }) Resources[name] = Brush(color);
    var buttonStyle = (Style)XamlReader.Parse("""
      <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
        <Setter Property="Foreground" Value="#F0F5F3"/><Setter Property="Background" Value="#232B2D"/>
        <Setter Property="Padding" Value="20,10"/><Setter Property="MinHeight" Value="42"/>
        <Setter Property="Cursor" Value="Hand"/><Setter Property="BorderThickness" Value="0"/>
        <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="Button">
          <Border Background="{TemplateBinding Background}" CornerRadius="9" Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
          </Border><ControlTemplate.Triggers><Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.5"/></Trigger>
          <Trigger Property="IsMouseOver" Value="True"><Setter Property="Opacity" Value="0.85"/></Trigger></ControlTemplate.Triggers>
        </ControlTemplate></Setter.Value></Setter>
      </Style>
      """);
    Resources[typeof(Button)] = buttonStyle;
    var body = new Grid { Margin = new Thickness(32, 20, 32, 28) };
    body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
    body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    var heading = new Grid { Margin = new Thickness(0, 0, 0, 26) };
    heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); heading.ColumnDefinitions.Add(new ColumnDefinition());
    heading.Children.Add(new Image { Source = BrandResources.Logo, Width = 66, Height = 66, Margin = new Thickness(0, 0, 18, 0) });
    var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(titles, 1);
    titles.Children.Add(Text(uninstall ? "卸载 codex dream skin" : "codex dream skin", 25, "#F0F5F3"));
    titles.Children.Add(Text(uninstall ? "保留你的壁纸、图库与设置。" : "为你的工作空间添一点色彩。", 14, "#A2B2AD", new Thickness(0, 6, 0, 0)));
    heading.Children.Add(titles); body.Children.Add(heading);
    var middle = new StackPanel();
    middle.Children.Add(Text(uninstall ? "程序位置" : "安装位置", 15, "#F0F5F3"));
    var pathRow = new Grid { Margin = new Thickness(0, 10, 0, 0) }; pathRow.ColumnDefinitions.Add(new ColumnDefinition());
    pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
    directory = new TextBox { Text = root, MinHeight = 44, Padding = new Thickness(12, 10, 12, 10),
      Background = Brush("#191E20"), Foreground = Brush("#F0F5F3"), BorderBrush = Brush("#303B3D"),
      VerticalContentAlignment = VerticalAlignment.Center, IsReadOnly = uninstall, Name = "InstallDirectory" };
    pathRow.Children.Add(directory);
    browse = new Button { Content = "更改", Margin = new Thickness(10, 0, 0, 0), Visibility = uninstall ? Visibility.Collapsed : Visibility.Visible };
    browse.Click += (_, _) => Browse(); Grid.SetColumn(browse, 1); pathRow.Children.Add(browse); middle.Children.Add(pathRow);
    middle.Children.Add(Text(uninstall ? "只移除本程序安装的文件和入口。你的源媒体、已导入壁纸及个人设置会留在原处。" :
      "仅为当前 Windows 用户安装。已有安装会在原位置更新，你的壁纸与设置会保留。", 13, "#A2B2AD", new Thickness(0, 12, 0, 0)));
    if (!uninstall && payload is not null)
    {
      using var license = new StreamReader(payload.Open(InstallFiles.License));
      var licenseText = Text(license.ReadToEnd(), 12, "#A2B2AD"); licenseText.MaxWidth = 610;
      middle.Children.Add(new Expander { Header = "开源许可", Margin = new Thickness(0, 18, 0, 0), Foreground = Brush("#A2B2AD"),
        Content = new ScrollViewer { Height = 105, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = licenseText } });
    }
    var middleScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = middle }; Grid.SetRow(middleScroll, 1); body.Children.Add(middleScroll);
    var footer = new StackPanel { Margin = new Thickness(0, 20, 0, 0) };
    status = Text(payload?.Metadata.Version ?? "", 13, "#A2B2AD"); status.Name = "SetupStatus"; footer.Children.Add(status);
    progress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5, Margin = new Thickness(0, 12, 0, 18),
      Background = Brush("#232B2D"), Foreground = Brush("#4799F6"), Visibility = Visibility.Collapsed }; footer.Children.Add(progress);
    var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
    cancel = new Button { Content = "取消", Margin = new Thickness(0, 0, 10, 0) }; cancel.Click += (_, _) => Close(); buttons.Children.Add(cancel);
    action = new Button { Content = uninstall ? "卸载" : "安装", Name = "SetupAction", Background = Brush(uninstall ? "#A93446" : "#16816F"),
      Foreground = Brush("#FFFFFF"), MinWidth = 115 };
    action.Click += async (_, _) => await ExecuteAsync(); buttons.Children.Add(action); footer.Children.Add(buttons);
    Grid.SetRow(footer, 2); body.Children.Add(footer);
    ModernWindowChrome.Attach(this, BrandResources.Title(uninstall ? "卸载" : "安装"), body, resizable: false);
    SourceInitialized += (_, _) => ConstrainToMonitor();
    Closing += (_, args) => { if (busy) args.Cancel = true; };
  }
  internal void ConstrainToWorkArea(double logicalWidth, double logicalHeight)
  {
    if (!double.IsFinite(logicalWidth) || !double.IsFinite(logicalHeight) || logicalWidth < 100 || logicalHeight < 100) return;
    var availableWidth = Math.Max(100, logicalWidth - 24); var availableHeight = Math.Max(100, logicalHeight - 24);
    MinWidth = Math.Min(680, availableWidth); MinHeight = Math.Min(520, availableHeight);
    MaxWidth = availableWidth; MaxHeight = availableHeight;
    Width = Math.Min(760, availableWidth); Height = Math.Min(590, availableHeight);
  }
  protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
  { base.OnDpiChanged(oldDpi, newDpi); ConstrainToMonitor(); }
  private void ConstrainToMonitor()
  {
    var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
    if (handle == IntPtr.Zero) return;
    var monitor = MonitorFromWindow(handle, 2); var info = new MonitorInformation { Size = Marshal.SizeOf<MonitorInformation>() };
    if (!GetMonitorInfo(monitor, ref info)) return;
    var dpi = VisualTreeHelper.GetDpi(this);
    ConstrainToWorkArea((info.Work.Right - info.Work.Left) / dpi.DpiScaleX, (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY);
  }
  [StructLayout(LayoutKind.Sequential)] private struct NativeRectangle { public int Left, Top, Right, Bottom; }
  [StructLayout(LayoutKind.Sequential)] private struct MonitorInformation { public int Size; public NativeRectangle Monitor, Work; public uint Flags; }
  [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInformation information);
  internal static SetupWindow Error(string message)
  { var result = new SetupWindow(null, InstallFiles.DefaultRoot, false, null); result.SetBlocked(message); return result; }
  internal void SetBlocked(string message)
  { status.Text = message; action.IsEnabled = browse.IsEnabled = directory.IsEnabled = false; cancel.Content = "关闭"; }
  private void Browse()
  {
    var picker = new OpenFolderDialog { Title = "选择 codex dream skin 的独立安装文件夹", Multiselect = false };
    if (Directory.Exists(directory.Text)) picker.InitialDirectory = directory.Text;
    if (picker.ShowDialog(this) == true) directory.Text = picker.FolderName;
  }
  private async Task ExecuteAsync()
  {
    if (Completed)
    {
      if (uninstall) { Close(); return; }
      try
      {
        var root = InstallFiles.Root(directory.Text); var manifest = InstallFiles.ReadManifest(root) ?? throw new IOException("安装记录缺失。");
        var path = InstallFiles.At(root, InstallFiles.Manager); InstallFiles.Verify(path, manifest.Files[InstallFiles.Manager]);
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! });
        Close();
      }
      catch (Exception exception) { status.Text = "无法启动：" + exception.Message; }
      return;
    }
    if (engine is null || payload is null) return;
    busy = true; var revision = ++operationRevision;
    action.IsEnabled = browse.IsEnabled = directory.IsEnabled = cancel.IsEnabled = false;
    progress.Visibility = Visibility.Visible; progress.Value = 0; progress.Foreground = Brush("#4799F6"); status.Text = "正在准备…";
    try
    {
      var reporter = new Progress<SetupProgress>(update =>
      { if (busy && operationRevision == revision) { progress.Value = update.Percent; status.Text = update.Message; } });
      if (uninstall) await engine.UninstallAsync(directory.Text, reporter); else await engine.InstallAsync(directory.Text, payload, reporter);
      Completed = true; progress.Value = 100; progress.Foreground = Brush("#278458");
      status.Text = uninstall ? "卸载完成。壁纸素材和个人设置仍保留在原位置。" : "安装完成，随时开始设置你的壁纸。";
      action.Content = uninstall ? "完成" : "启动"; action.Background = Brush("#16816F"); action.Foreground = Brush("#FFFFFF"); cancel.Content = "关闭";
    }
    catch (Exception exception) { status.Text = exception.Message; progress.Foreground = Brush("#E3A65B"); action.Content = "重试"; }
    finally
    {
      busy = false; action.IsEnabled = cancel.IsEnabled = true;
      browse.IsEnabled = directory.IsEnabled = !Completed && !uninstall;
    }
  }
  private static SolidColorBrush Brush(string value) => new((Color)ColorConverter.ConvertFromString(value));
  private static TextBlock Text(string value, double size, string color, Thickness? margin = null) =>
    new() { Text = value, FontSize = size, Foreground = Brush(color), TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0) };
}
