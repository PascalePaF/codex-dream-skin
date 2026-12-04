using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using WpfButton = System.Windows.Controls.Button;
using WpfImage = System.Windows.Controls.Image;
using WpfWindow = System.Windows.Window;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Control = System.Windows.Controls.Control;
using Panel = System.Windows.Controls.Panel;
using Binding = System.Windows.Data.Binding;

namespace CodexDreamSkin.Manager;

// Shared by manager/dialogs/Setup. Native WindowChrome keeps caption and resize
// behavior; the WPF visual tree supplies all visible framing. No call here
// creates a HWND, requests focus, or touches another application's window.
internal static class ModernWindowChrome
{
  public const double TitleBarHeight = 48;
  private static readonly ConditionalWeakTable<WpfWindow, ChromeState> States = new();

  public static void Configure(WpfWindow window, bool resizable, double captionHeight = TitleBarHeight)
  {
    ArgumentNullException.ThrowIfNull(window);
    window.Dispatcher.VerifyAccess();
    if (!double.IsFinite(captionHeight) || captionHeight is < 32 or > 96)
      throw new ArgumentOutOfRangeException(nameof(captionHeight));
    if (window.AllowsTransparency) throw new InvalidOperationException("Modern windows require native DWM composition.");
    EnsurePalette(window);
    window.WindowStyle = WindowStyle.None;
    window.ResizeMode = resizable ? ResizeMode.CanResize : window.ShowInTaskbar ? ResizeMode.CanMinimize : ResizeMode.NoResize;
    window.Icon ??= BrandResources.WindowIcon;
    WindowChrome.SetWindowChrome(window, new WindowChrome
    {
      CaptionHeight = captionHeight,
      ResizeBorderThickness = new Thickness(resizable ? 8 : 0),
      CornerRadius = new CornerRadius(12),
      GlassFrameThickness = new Thickness(0),
      NonClientFrameEdges = NonClientFrameEdges.None,
      UseAeroCaptionButtons = false,
    });
    if (!States.TryGetValue(window, out _))
    {
      var state = new ChromeState(window);
      States.Add(window, state);
      state.Attach();
    }
  }

  public static Border Attach(WpfWindow window, string title, FrameworkElement content, bool resizable, bool showBrand = true)
  {
    ArgumentNullException.ThrowIfNull(content);
    Configure(window, resizable);
    window.Title = title;
    if (ReferenceEquals(window.Content, content)) window.Content = null;
    else if (content.Parent is not null) throw new InvalidOperationException("Window content already belongs to another visual parent.");
    var layout = new Grid();
    layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TitleBarHeight) });
    layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
    layout.Children.Add(CreateTitleBar(window, title, resizable, window.ShowInTaskbar, showBrand));
    Grid.SetRow(content, 1);
    layout.Children.Add(content);
    var shell = new Border
    {
      Name = "ModernWindowShell", BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
      Child = layout, SnapsToDevicePixels = true, UseLayoutRounding = true,
    };
    shell.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
    shell.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
    shell.Resources.MergedDictionaries.Add(window.Resources);
    window.Content = shell;
    States.GetValue(window, _ => throw new InvalidOperationException()).Shell = shell;
    return shell;
  }

  public static Grid CreateTitleBar(WpfWindow window, string title, bool resizable, bool showMinimize = true, bool showBrand = true)
  {
    ArgumentNullException.ThrowIfNull(window);
    EnsurePalette(window);
    window.Title = title;
    var bar = new Grid { Name = "ModernTitleBar", Height = TitleBarHeight, SnapsToDevicePixels = true };
    bar.SetResourceReference(Panel.BackgroundProperty, "SurfaceBrush");
    bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
    bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
    bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
    var logo = new WpfImage
    {
      Name = "BrandLogo", Width = 26, Height = 26,
      Margin = new Thickness(16, 0, 11, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
    };
    if (showBrand)
    {
      logo.SetResourceReference(WpfImage.SourceProperty, "CaptionLogo");
      bar.Children.Add(logo);
    }
    var label = new TextBlock
    {
      Name = "CaptionText", FontSize = 13, FontWeight = FontWeights.SemiBold,
      VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
      Margin = new Thickness(showBrand ? 0 : 16, 0, 14, 0), IsHitTestVisible = false,
    };
    label.SetBinding(TextBlock.TextProperty, new Binding(nameof(WpfWindow.Title)) { Source = window });
    label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
    Grid.SetColumn(label, 1); bar.Children.Add(label);
    var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
    Grid.SetColumn(actions, 2); bar.Children.Add(actions);
    var minimize = CaptionButton("MinimizeButton", "\uE921", "最小化", false);
    minimize.Visibility = showMinimize ? Visibility.Visible : Visibility.Collapsed;
    minimize.Click += (_, _) => SystemCommands.MinimizeWindow(window);
    var maximize = CaptionButton("MaximizeButton", "\uE922", "最大化", false);
    maximize.Visibility = resizable ? Visibility.Visible : Visibility.Collapsed;
    maximize.Click += (_, _) =>
    {
      if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
      else SystemCommands.MaximizeWindow(window);
    };
    void UpdateState(object? sender, EventArgs args)
    {
      var maximized = window.WindowState == WindowState.Maximized;
      maximize.Content = maximized ? "\uE923" : "\uE922";
      maximize.ToolTip = maximized ? "还原" : "最大化";
      AutomationProperties.SetName(maximize, (string)maximize.ToolTip);
    }
    window.StateChanged += UpdateState;
    window.Closed += (_, _) => window.StateChanged -= UpdateState;
    UpdateState(null, EventArgs.Empty);
    var close = CaptionButton("CloseButton", "\uE8BB", "关闭", true);
    close.Click += (_, _) => SystemCommands.CloseWindow(window);
    actions.Children.Add(minimize); actions.Children.Add(maximize); actions.Children.Add(close);
    return bar;
  }

  private static WpfButton CaptionButton(string name, string glyph, string label, bool close)
  {
    var button = new WpfButton
    {
      Name = name, Content = glyph, ToolTip = label, Width = 46, Height = TitleBarHeight,
      FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
      FontSize = 12, Padding = new Thickness(0), BorderThickness = new Thickness(0),
      Focusable = true, Style = CaptionStyle(close), HorizontalContentAlignment = HorizontalAlignment.Center,
      VerticalContentAlignment = VerticalAlignment.Center,
    };
    WindowChrome.SetIsHitTestVisibleInChrome(button, true);
    AutomationProperties.SetName(button, label);
    return button;
  }

  private static Style CaptionStyle(bool close)
  {
    var template = new ControlTemplate(typeof(WpfButton));
    var border = new FrameworkElementFactory(typeof(Border), "CaptionBackground");
    border.SetBinding(Border.BackgroundProperty, new Binding(nameof(Control.Background)) { RelativeSource = RelativeSource.TemplatedParent });
    var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
    presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
    presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
    border.AppendChild(presenter);
    template.VisualTree = border;
    var style = new Style(typeof(WpfButton));
    style.Setters.Add(new Setter(Control.TemplateProperty, template));
    style.Setters.Add(new Setter(Control.BackgroundProperty, System.Windows.Media.Brushes.Transparent));
    style.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("TextBrush")));
    var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
    hover.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension(close ? "DangerBrush" : "HoverBrush")));
    if (close) hover.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("OnColorBrush")));
    style.Triggers.Add(hover);
    var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
    focus.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension(close ? "DangerBrush" : "HoverBrush")));
    if (close) focus.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("OnColorBrush")));
    style.Triggers.Add(focus);
    var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
    pressed.Setters.Add(new Setter(UIElement.OpacityProperty, .7));
    style.Triggers.Add(pressed);
    return style;
  }

  private static void EnsurePalette(WpfWindow window)
  {
    if (window.TryFindResource("CaptionLogo") is null) window.Resources["CaptionLogo"] = BrandResources.CaptionLogo(isLight: false);
    foreach (var (key, value) in new[]
    {
      ("SurfaceBrush", "#171A20"), ("TextBrush", "#F4F6FA"), ("MutedBrush", "#A5ADBC"),
      ("LineBrush", "#303744"), ("HoverBrush", "#2C3441"), ("DangerBrush", "#C93E4D"), ("OnColorBrush", "#FFFFFF"),
    })
    {
      if (window.TryFindResource(key) is not null) continue;
      var brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(value));
      brush.Freeze();
      window.Resources[key] = brush;
    }
  }

  private sealed class ChromeState
  {
    private readonly WpfWindow _window;
    public Border? Shell { get; set; }
    public ChromeState(WpfWindow window) => _window = window;
    public void Attach()
    {
      _window.SourceInitialized += SourceInitialized;
      _window.StateChanged += StateChanged;
      _window.Closed += Closed;
    }
    private void SourceInitialized(object? sender, EventArgs args)
    {
      var handle = new WindowInteropHelper(_window).Handle;
      if (handle == IntPtr.Zero) return;
      var corner = 2; // DWMWCP_ROUND; unsupported Windows versions ignore it.
      _ = DwmSetWindowAttribute(handle, 33, ref corner, sizeof(int));
      var noNativeBorder = unchecked((int)0xfffffffe); // DWMWA_COLOR_NONE.
      _ = DwmSetWindowAttribute(handle, 34, ref noNativeBorder, sizeof(int));
    }
    private void StateChanged(object? sender, EventArgs args)
    {
      if (Shell is null) return;
      Shell.CornerRadius = new CornerRadius(_window.WindowState == WindowState.Maximized ? 0 : 12);
    }
    private void Closed(object? sender, EventArgs args)
    {
      _window.SourceInitialized -= SourceInitialized;
      _window.StateChanged -= StateChanged;
      _window.Closed -= Closed;
      States.Remove(_window);
    }
  }

  [DllImport("dwmapi.dll")]
  private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
