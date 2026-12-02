using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using WpfButton = System.Windows.Controls.Button;
using WpfWindow = System.Windows.Window;

namespace CodexDreamSkin.Manager;

// Builds and renders only detached WPF content. No Show/ShowDialog, no HWND,
// mouse or keyboard input, no live IPC request, and no official window access.
internal static class ManagerA8ChromeSelfTest
{
  public static void Run()
  {
    if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
      throw new InvalidOperationException("A8 chrome checks require an STA thread.");
    BrandResources.ValidateEmbeddedAssets();
    Require(BrandResources.Name == "codex dream skin" && BrandResources.Logo is BitmapSource &&
      BrandResources.Logo.IsFrozen && BrandResources.WindowIcon.IsFrozen, "The real frozen brand images are missing.");
    using (var first = BrandResources.CreateTrayIcon())
    using (var second = BrandResources.CreateTrayIcon())
      Require(first.Handle != second.Handle && first.Width >= 16 && second.Width >= 16, "Tray icons do not have independent ownership.");
    foreach (var light in new[] { false, true })
    {
      Chrome(light);
      Dialogs(light);
    }
    var executable = Path.Combine(AppContext.BaseDirectory, "CodexDreamSkinManager.exe");
    var key = ManagerShutdownIpc.MakePipeName(executable, "S-1-5-21-fixture", 2);
    Require(key == ManagerShutdownIpc.MakePipeName(executable.ToUpperInvariant(), "S-1-5-21-fixture", 2) &&
      key != ManagerShutdownIpc.MakePipeName(executable, "S-1-5-21-other", 2) &&
      key != ManagerShutdownIpc.MakePipeName(executable, "S-1-5-21-fixture", 3) &&
      key != ManagerShutdownIpc.MakePipeName(Path.Combine(AppContext.BaseDirectory, "another", "CodexDreamSkinManager.exe"),
        "S-1-5-21-fixture", 2), "Exit IPC is not separated by user, session and installation.");
    Require(ManagerShutdownIpc.SameExecutable(executable, executable.ToUpperInvariant()) &&
      !ManagerShutdownIpc.SameExecutable(executable, Path.Combine(AppContext.BaseDirectory, "ChatGPT.exe")),
      "Exit identity comparison accepts another executable.");
    var known = ExceptionDispatchInfo.SetRemoteStackTrace(new NullReferenceException("private fixture"),
      "   at System.Windows.Input.StylusWisp.WispLogic.DisposeTablets()\r\n");
    Require(Program.IsKnownStylusShutdownFailure(known) &&
      !Program.IsKnownStylusShutdownFailure(new NullReferenceException("ordinary error")) &&
      !Program.IsKnownStylusShutdownFailure(new InvalidOperationException("DisposeTablets")),
      "Shutdown handling suppresses ordinary failures or misses the precise framework failure.");
  }

  private static void Chrome(bool light)
  {
    var window = new WpfWindow { Width = 760, Height = 480, Title = BrandResources.Name };
    try
    {
      var theme = new ManagerTheme(light);
      theme.Register(window);
      var original = new Grid { Name = "RootGrid" };
      NameScope.SetNameScope(window, new NameScope());
      window.RegisterName(original.Name, original);
      window.Content = original;
      var shell = ModernWindowChrome.Attach(window, BrandResources.Name, original, resizable: true);
      Require(ReferenceEquals(window.FindName("RootGrid"), original) && ReferenceEquals(window.Content, shell),
        "Chrome wrapping changed the original content or name scope.");
      Require(new WindowInteropHelper(window).Handle == IntPtr.Zero && !window.IsVisible &&
        window.WindowStyle == WindowStyle.None && !window.AllowsTransparency, "Constructing chrome created a native or layered window.");
      var native = WindowChrome.GetWindowChrome(window);
      Require(native is not null && native.CaptionHeight == 48 && native.ResizeBorderThickness.Left == 8 &&
        native.GlassFrameThickness == new Thickness(0) && !native.UseAeroCaptionButtons,
        "Native caption/resize settings were not retained without the old frame.");
      var controls = Descendants(shell).OfType<WpfButton>().ToArray();
      foreach (var name in new[] { "MinimizeButton", "MaximizeButton", "CloseButton" })
      {
        var button = controls.Single(control => control.Name == name);
        Require(button.Visibility == Visibility.Visible && WindowChrome.GetIsHitTestVisibleInChrome(button) &&
          button.Width == 46 && button.Height == 48, "Caption button hit testing or layout is invalid: " + name);
      }
      Require(Descendants(shell).OfType<Grid>().Single(item => item.Name == "ModernTitleBar").Height == 48 &&
        Contrast((SolidColorBrush)window.FindResource("TextBrush"), (SolidColorBrush)window.FindResource("SurfaceBrush")) > 4.5,
        "Title bar height or theme contrast is invalid.");
      window.Content = null;
      Render(shell, 760, 480, 144);
      Require(new WindowInteropHelper(window).Handle == IntPtr.Zero, "Off-screen chrome rendering created a native window.");
    }
    finally { window.Close(); }
  }

  private static void Dialogs(bool light)
  {
    var dialogs = new[]
    {
      ManagerDialogs.CreateGroupPrompt(null),
      ManagerDialogs.CreateWallpaperDeletionDialog(null, "Exact project title", @"D:\Steam\steamapps\workshop\content\431960\123456"),
      ManagerDialogs.CreateMessageDialog(null, "启动失败", "Original error detail\r\n日志：D:\\fixture\\manager-error.log", true),
    };
    foreach (var window in dialogs)
    {
      try
      {
        new ManagerTheme(light).Register(window);
        Require(window.Title.StartsWith(BrandResources.Name, StringComparison.Ordinal) &&
          window.WindowStyle == WindowStyle.None && !window.AllowsTransparency &&
          new WindowInteropHelper(window).Handle == IntPtr.Zero, "A dialog retained the old frame or created a HWND early.");
        var root = window.Content as FrameworkElement ?? throw new InvalidOperationException("Dialog content is missing.");
        window.Content = null;
        root.Measure(new System.Windows.Size(window.Width, double.PositiveInfinity));
        var height = root.DesiredSize.Height;
        Require(height >= ModernWindowChrome.TitleBarHeight + 80, "Dialog content or its title bar was clipped out of auto size.");
        Render(root, window.Width, height, 192);
        foreach (var button in Descendants(root).OfType<WpfButton>().Where(button => button.IsDefault || button.IsCancel))
        {
          var rect = button.TransformToAncestor(root).TransformBounds(new Rect(new System.Windows.Size(button.ActualWidth, button.ActualHeight)));
          Require(rect.Top >= 0 && rect.Bottom <= height + 1 && rect.Right <= window.Width + 1,
            "A dialog action was clipped by the new title bar.");
        }
        if (window.FindName("MessageBody") is System.Windows.Controls.TextBox body)
          Require(body.Text == "Original error detail\r\n日志：D:\\fixture\\manager-error.log" && body.IsReadOnly,
            "Modern error dialog changed the original error text or log location.");
        Require(new WindowInteropHelper(window).Handle == IntPtr.Zero, "Rendering a dialog created a native window.");
      }
      finally { window.Close(); }
    }
  }

  private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
  {
    yield return root;
    foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
      foreach (var item in Descendants(child)) yield return item;
  }
  private static void Render(FrameworkElement element, double width, double height, double dpi)
  {
    element.Measure(new System.Windows.Size(width, height));
    element.Arrange(new Rect(0, 0, width, height));
    element.UpdateLayout();
    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * dpi / 96), (int)Math.Ceiling(height * dpi / 96),
      dpi, dpi, PixelFormats.Pbgra32);
    bitmap.Render(element);
  }
  private static double Contrast(SolidColorBrush foreground, SolidColorBrush background)
  {
    static double Luminance(System.Windows.Media.Color color)
    {
      static double Channel(byte channel) { var value = channel / 255d; return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4); }
      return .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
    }
    var a = Luminance(foreground.Color); var b = Luminance(background.Color);
    return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException(message); }
}
