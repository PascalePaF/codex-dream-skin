using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Imaging = System.Windows.Media.Imaging;
using Media = System.Windows.Media;

namespace CodexDreamSkin.Manager;

internal static class ManagerA14LibrarySelfTest
{
  internal static void Run(RuntimeProvisioner runtime)
  {
    var folder = "codex-a14-library-" + Guid.NewGuid().ToString("N");
    var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), folder));
    Directory.CreateDirectory(root);
    var context = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
    var report = new List<string>();
    try
    {
      var media = Path.Combine(root, "media");
      Directory.CreateDirectory(media);
      const string activeTitle = "北境 · 冬日  [4K]";
      foreach (var name in new[] { "forest", activeTitle, "river" })
      {
        using var image = new System.Drawing.Bitmap(320, 180);
        using var canvas = System.Drawing.Graphics.FromImage(image);
        var sky = name == "forest" ? System.Drawing.Color.DarkSlateGray : System.Drawing.Color.SteelBlue;
        using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(new System.Drawing.Rectangle(0, 0, 320, 180),
          System.Drawing.Color.MistyRose, sky, 90f);
        canvas.FillRectangle(brush, 0, 0, 320, 180);
        canvas.FillEllipse(System.Drawing.Brushes.OldLace, 48, 30, 36, 36);
        canvas.FillPolygon(System.Drawing.Brushes.SlateGray, new System.Drawing.Point[] { new(0, 146), new(100, 77), new(178, 126), new(251, 62), new(320, 103), new(320, 180), new(0, 180) });
        image.Save(Path.Combine(media, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
      }
      var store = new SettingsStore(Path.Combine(root, "settings.json"));
      var legacy = new AppSettings { LibraryPath = media, LibrarySchemaVersion = 1, AutoCheckUpdates = false };
      legacy.LibraryGroups.Add(new WallpaperLibraryGroup
        { Id = "favorites", Name = "收藏", WallpaperKeys = new() { Path.Combine(media, "river.png") } });
      legacy.LibraryGroupOrder = new() { "ungrouped", "all", "favorites" };
      legacy.FavoriteWallpaperKeys.Add(Path.Combine(media, "forest.png"));
      File.WriteAllText(store.SettingsPath, JsonSerializer.Serialize(legacy));
      var host = new TestHost();
      Task<ProcessResult> Execute(string script, IReadOnlyList<string> args, CancellationToken token)
      {
        token.ThrowIfCancellationRequested();
        object value = args[1] switch
        {
          "NativeClientInfo" => new { codexRunning = true, executables = new[] { Path.Combine(root, "ChatGPT.exe") } },
          "SetWallpaper" => new { themeId = "fixture", name = activeTitle, mediaType = "image", mediaPath = args[3] },
          "Pause" => new { paused = true },
          _ => throw new InvalidOperationException("Unexpected fixture command " + args[1]),
        };
        return Task.FromResult(new ProcessResult(0, JsonSerializer.Serialize(value), ""));
      }
      using var service = new DreamSkinService(runtime, Execute, host, Path.Combine(root, "native"), () => true);
      using var model = new ManagerViewModel(service, store, enableStartupIntegration: false);
      Pump(model.InitializeAsync());
      var writes = new List<string>(); var clipboardBusy = false;
      using var window = new ManagerWindow(model, enableTray: false, previewCacheRoot: Path.Combine(root, "preview"),
        clipboardWriter: value => { if (clipboardBusy) throw new COMException("Private clipboard busy"); writes.Add(value); });
      var view = window.RootView;
      window.Content = null;
      var size = new Wpf.Size(1370, 840);
      Layout(view, size);
      var favorites = model.Groups.Single(group => group.Id == WallpaperLibraryState.FavoritesGroupId);
      var old = model.Groups.Single(group => group.Id == "favorites");
      Require(!favorites.IsCustom && old.Name == "收藏" && favorites.Name != old.Name &&
        model.Groups.Select(group => group.Id).Where(id => id != favorites.Id).SequenceEqual(legacy.LibraryGroupOrder),
        "Adding the built-in favorites view changed a pre-existing name, ID or order.");
      Require(!window.BuildGroupContextMenu(favorites).Items.OfType<Controls.MenuItem>().Any(x => x.Name == "DeleteGroupMenuItem"),
        "The built-in favorites group offered a delete action.");
      model.SelectedGroup = favorites;
      Pump(model.ReloadLibraryAsync());
      Require(model.Wallpapers.Single().Name == "forest", "An existing favorite was not in the favorites view.");
      Pump(model.ToggleFavoriteAsync(model.Wallpapers.Single()));
      Require(model.Wallpapers.Count == 0 && store.Load().FavoriteWallpaperKeys.Count == 0, "Unfavoriting left a stale card.");
      model.SelectedGroup = model.Groups.Single(group => group.Id == WallpaperLibraryState.AllGroupId);
      Pump(model.ReloadLibraryAsync()); Pump(model.ThumbnailsReady);
      model.SelectVisibleForBatch(); Pump(model.AddBatchToGroupAsync(favorites));
      model.SelectedGroup = model.Groups.Single(group => group.Id == favorites.Id);
      model.FavoritesOnly = true; Pump(model.ReloadLibraryAsync());
      Require(model.Wallpapers.Count == 3, "Batch membership or combined favorite filters dropped entries.");
      model.MarkWallpaper(model.Wallpapers.Single(card => card.Name == "river"), true);
      Require(model.BatchCanRemoveFromGroup, "Bulk remove from favorites is inaccessible.");
      Pump(model.RemoveBatchFromGroupAsync());
      Require(model.Wallpapers.Count == 2 && store.Load().FavoriteWallpaperKeys.Count == 2 &&
        store.Load().LibraryGroups.Single(group => group.Id == "favorites").WallpaperKeys.SequenceEqual(legacy.LibraryGroups[0].WallpaperKeys),
        "Unfavoriting changed a custom group's membership.");
      Pump(model.AddLocalFilesAsync(new[] { Path.Combine(media, "river.png") }));
      Require(model.SelectedGroup?.Id == favorites.Id && model.Wallpapers.Count == 3 && store.Load().FavoriteWallpaperKeys.Count == 3,
        "A file added from the favorites group was not visible in that group.");
      report.Add("PASS built-in favorites migration including legacy name and ID collision / persistent membership / right-click and bulk edits / combined filters / deletion protection");

      Controls.Button copy = (Controls.Button)window.FindName("CopyWallpaperNameButton");
      Controls.Border notice = (Controls.Border)window.FindName("CopyNotice");
      Controls.TextBlock noticeText = (Controls.TextBlock)window.FindName("CopyNoticeLabel");
      void Click() => copy.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
      model.RefreshStatus(); Layout(view, size);
      Require(!copy.IsEnabled && model.ActiveWallpaperName == "未设置", "An empty status enabled copying.");
      Click(); Require(writes.Count == 0, "Empty placeholder was copied.");
      model.IsBatchMode = false; model.SelectedWallpaper = model.Wallpapers.Single(card => card.Name == activeTitle);
      Pump(model.ApplyAsync()); model.SelectedWallpaper = model.Wallpapers.Single(card => card.Name == "forest");
      Layout(view, size);
      Require(model.ActiveWallpaperName == activeTitle && copy.IsEnabled, "The status did not retain the actual applied name.");
      var activeDot = (System.Windows.Shapes.Ellipse)window.FindName("WallpaperStatusDot");
      var nameDot = (System.Windows.Shapes.Ellipse)window.FindName("WallpaperNameDot");
      var activeCard = (Controls.Border)window.FindName("WallpaperStatusCard");
      var nameCard = (Controls.Border)window.FindName("WallpaperNameCard");
      void CheckColors(string brush)
      {
        model.RefreshStatus(); Layout(view, size);
        Require(Equals(activeDot.Fill, nameDot.Fill) && Equals(activeCard.Background, nameCard.Background) &&
          Equals(nameDot.Fill, view.FindResource(brush)), "Name chip and runtime status diverged for " + brush);
      }
      CheckColors("StatusSuccessDotBrush"); host.Pause(); CheckColors("StatusPausedDotBrush");
      host.Resume(); host.LastError = "private failure"; CheckColors("StatusErrorDotBrush");
      host.LastError = null;
      model.SelectedWallpaper = model.Wallpapers.Single(card => card.Name == activeTitle);
      Pump(model.ApplyAsync());
      model.SelectedWallpaper = model.Wallpapers.Single(card => card.Name == "forest");
      CheckColors("StatusSuccessDotBrush"); model.ClearMessage();
      Click(); Layout(view, size);
      var center = notice.TranslatePoint(new Wpf.Point(notice.ActualWidth / 2, notice.ActualHeight / 2), view);
      Require(writes.SequenceEqual(new[] { activeTitle }) && !notice.IsHitTestVisible && notice.Visibility == Wpf.Visibility.Visible &&
        noticeText.Text.Contains("已复制") && !model.HasMessage && Math.Abs(center.X - size.Width / 2) <= 1 &&
        Math.Abs(center.Y - size.Height / 2) <= 1, "Copy omitted the real title, misplaced feedback or used a second notice.");
      var selected = model.SelectedWallpaper;
      var list = (Controls.ListBox)window.FindName("WallpaperItems");
      var other = model.Wallpapers.Single(card => card.Name == "river");
      var tile = (Controls.ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(other);
      var footer = Descendants(tile).OfType<Controls.Button>().Single(button => button.Name == "CopyCardNameButton");
      Render(view, size, "codex-a14-name-copy.png");
      var picture = Descendants(tile).OfType<WallpaperAspectFrame>().Single();
      Wpf.DependencyObject? TargetAt(Wpf.Point point)
      {
        // This visual is deliberately detached from a desktop window. Test its rendered
        // geometry directly and skip decorative overlays just like WPF input routing.
        Wpf.DependencyObject? target = null;
        Media.VisualTreeHelper.HitTest(tile,
          node => node is Wpf.UIElement { IsHitTestVisible: false } or Wpf.UIElement { Visibility: not Wpf.Visibility.Visible }
            ? Media.HitTestFilterBehavior.ContinueSkipSelfAndChildren : Media.HitTestFilterBehavior.Continue,
          result => { target = result.VisualHit; return Media.HitTestResultBehavior.Stop; },
          new Media.PointHitTestParameters(point));
        return target;
      }
      bool CopiesAt(Wpf.Point point) => TargetAt(point) is { } target && (target == footer || footer.IsAncestorOf(target));
      Require(TargetAt(picture.TranslatePoint(new Wpf.Point(12, 12), tile)) is { } imageTarget && picture.IsAncestorOf(imageTarget) &&
        CopiesAt(footer.TranslatePoint(new Wpf.Point(16, 15), tile)) &&
        CopiesAt(footer.TranslatePoint(new Wpf.Point(16, footer.ActualHeight - 13), tile)) &&
        CopiesAt(footer.TranslatePoint(new Wpf.Point(footer.ActualWidth - 15, footer.ActualHeight / 2), tile)),
        "The thumbnail, caption, metadata and copy icon have incorrect hit targets.");
      void ClickFooter() => footer.RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
      ClickFooter();
      model.IsBatchMode = true;
      model.MarkWallpaper(selected!, true);
      ClickFooter();
      Require(writes.SequenceEqual(new[] { activeTitle, other.Name, other.Name }) &&
        selected == model.SelectedWallpaper && selected!.IsMarked && !other.IsMarked &&
        model.ActiveWallpaperName == activeTitle && host.Applies == 2, "Copy selected, marked or applied a different wallpaper.");
      model.IsBatchMode = false;
      clipboardBusy = true; ClickFooter();
      Require(noticeText.Text.Contains("重试") && writes.Count == 3, "Clipboard failure was presented as a success.");
      Click();
      Require(noticeText.Text.Contains("重试") && writes.Count == 3, "Active wallpaper copy failure was hidden.");
      report.Add("PASS independent picture selection and caption copy target / batch and clipboard failure");
      Pump(Task.Delay(1900)); Drain();
      Require(notice.Visibility == Wpf.Visibility.Collapsed, "Copy feedback did not dismiss.");
      report.Add("PASS active, empty, paused and failed status chips / exact applied clipboard title independent of selection / centered transient feedback / clipboard-busy handling");

      var logo = Descendants(view).OfType<Controls.Image>().Single(image => image.Name == "BrandLogo");
      foreach (var light in new[] { false, true })
      {
        model.IsLightTheme = light; Layout(view, size);
        var source = (Imaging.BitmapSource)logo.Source;
        var pixels = new byte[source.PixelWidth * source.PixelHeight];
        source.CopyPixels(pixels, source.PixelWidth, 0);
        var background = (byte)(light ? 255 : 0);
        Require(source.IsFrozen && source.Format == Media.PixelFormats.Gray8 && pixels[0] == background &&
          pixels[^1] == background && pixels.Count(p => p == background) > pixels.Length / 4 &&
          pixels.Count(p => p == 255 - background) > pixels.Length / 60 && ReferenceEquals(source, BrandResources.CaptionLogo(light)),
          "The actual caption did not display contrasting suit and background in " + (light ? "light" : "dark"));
        Render(view, size, $"codex-a14-library-{(light ? "light" : "dark")}.png");
      }
      var compact = new Wpf.Size(1040, 700);
      Layout(view, compact);
      Render(view, compact, "codex-a14-library-light-compact.png");
      foreach (var width in new double[] { 700, 450, 205, 126 })
      {
        var toolbar = (Controls.Panel)window.FindName("FilterBar");
        toolbar.Measure(new Wpf.Size(width, 500)); toolbar.Arrange(new Wpf.Rect(0, 0, width, toolbar.DesiredSize.Height));
        var rectangles = toolbar.Children.Cast<Wpf.FrameworkElement>().Select(item =>
          item.TransformToAncestor(toolbar).TransformBounds(new Wpf.Rect(item.RenderSize))).ToArray();
        Require(rectangles.All(rect => rect.Left >= -.5 && rect.Right <= width + .5 && rect.Height >= 29) &&
          Math.Abs(rectangles[^1].Right - width) <= 1 && rectangles[^1].Top >= rectangles[^2].Top &&
          rectangles.Skip(1).Select((rect, i) => !rect.IntersectsWith(rectangles[i])).All(value => value),
          "The search filters and right-hand actions overlap or clip at width " + width);
      }
      Require(new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero && !window.IsVisible && host.Applies == 2,
        "A test created a desktop window or applied unexpected media.");
      report.Add("PASS palette-driven light and dark suit art / right-edge actions across four widths / offscreen WPF rendering and private fake clipboard only");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a14-library-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(context);
      if (Path.GetFileName(root) != folder || !Path.GetDirectoryName(root)!.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase))
        throw new IOException("Unexpected A14 library fixture path.");
      SettingsStore.EnsureNoReparsePoints(root);
      Directory.Delete(root, recursive: true);
    }
  }

  private static IEnumerable<Wpf.DependencyObject> Descendants(Wpf.DependencyObject root)
  {
    for (int i = 0; i < Media.VisualTreeHelper.GetChildrenCount(root); i++)
    {
      var child = Media.VisualTreeHelper.GetChild(root, i);
      yield return child;
      foreach (var descendant in Descendants(child)) yield return descendant;
    }
  }

  private static void Layout(Wpf.FrameworkElement view, Wpf.Size size)
  {
    view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); view.UpdateLayout();
  }
  private static void Drain()
  {
    var frame = new DispatcherFrame();
    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
    Dispatcher.PushFrame(frame);
  }
  private static void Pump(Task task)
  {
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (!task.IsCompleted && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(2); }
    Require(task.IsCompleted, "Timed out waiting for a private operation.");
    task.GetAwaiter().GetResult(); Drain();
  }
  private static void Render(Wpf.FrameworkElement view, Wpf.Size size, string file)
  {
    var bitmap = new Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, Media.PixelFormats.Pbgra32);
    bitmap.Render(view);
    var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
    using var stream = File.Create(Path.Combine(Path.GetTempPath(), file)); encoder.Save(stream);
  }
  private static void Require(bool success, string message) { if (!success) throw new InvalidOperationException("A14 library: " + message); }
  private sealed class TestHost : IWallpaperHost
  {
    public int Applies { get; private set; }
    public bool IsActive { get; private set; }
    public bool IsPaused { get; private set; }
    public string? LastError { get; set; }
    public int RevealPercent => 25;
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> executables, CancellationToken token, WallpaperPresentation? presentation = null)
    { Applies++; IsActive = true; IsPaused = false; return Task.CompletedTask; }
    public void SetReveal(int value) { }
    public void Pause() => IsPaused = true;
    public void Resume() => IsPaused = false;
    public void Remove() => IsActive = false;
    public void Dispose() { }
  }
}
