using System.Windows.Interop;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

// One optional, non-activating strip. It mirrors just the wallpaper's own visual
// in the track area, never a screenshot or the official window's content.
internal sealed class ConversationScrollIndicator : IDisposable
{
  private readonly ConversationScrollProbe _probe = new();
  private Task<ConversationScrollLayout?>? _pending;
  private Rectangle _client;
  private IntPtr _target;
  private long _next, _lastSample, _requested;
  private HwndSource? _source;
  private ConversationScrollVisual? _visual;
  private ConversationScrollLayout? _last;
  private byte _shade;
  private bool _light;
  internal string Status { get; private set; } = "应用壁纸后，在前台展开左侧会话列表。";

  internal void Tick(IntPtr target, Rectangle client, WallpaperPreviewSurface surface, byte shade)
  {
    try
    {
      var now = Environment.TickCount64;
      if (SystemInformation.HighContrast) { Hide(); Status = "高对比度模式下保留系统滚动条。"; return; }
      if (_target != target || _client != client || _shade != shade)
      {
        Hide(); _client = client; _target = target; _shade = shade; _next = 0;
      }
      if (NativeWallpaperWindows.GetForegroundWindow() != target || client.IsEmpty || !surface.IsVisible)
      {
        Hide(); return;
      }
      if (_pending is { IsCompleted: true } task)
      {
        _pending = null;
        if (_requested > 0 && now - _requested < 750 && task.Status == TaskStatus.RanToCompletion &&
            task.Result is { } sample)
        {
          RecordPlacement(TryShow(sample, surface), now);
        }
        else if (_requested > 0)
        {
          Status = now - _requested >= 750 ? "上次检测超时，已保留原滚动条。" : "上次未检测到可滚动的会话列表，已保留原样。";
          Hide(); _next = now + 1800;
        }
      }
      if (_source != null && now - _lastSample > 750) Hide();
      if (_pending != null || now < _next) return;
      var scale = NativeWallpaperWindows.GetDpiForWindow(target) / 96d;
      _requested = now;
      _pending = Task.Run(() =>
      {
        try { return _probe.Read(target, client, scale); }
        catch (Exception) { return null; } // This optional layer must never take down the player.
      });
    }
    catch (Exception) { Hide(); _next = Environment.TickCount64 + 5000; Status = "暂时无法显示会话滚动条，已保留原样。"; }
  }

  // Keep the last result when the user returns to Settings to read it.
  // Detecting a list alone does not establish that the overlay was placed.
  internal void RecordPlacement(bool placed, long now)
  {
    if (placed)
    {
      _lastSample = now;
      Status = "上次已定位会话列表并显示主题色滑块。";
      return;
    }
    Hide();
    _next = now + 1800;
    Status = "上次未能显示主题色滑块，已保留原滚动条。";
  }

  private bool TryShow(ConversationScrollLayout value, WallpaperPreviewSurface wallpaper)
  {
    var light = StatusbarPalette.ForWindow(_target) == StatusbarPalette.Light;
    if (_source != null && _light != light) Hide();
    if (NativeWallpaperWindows.GetForegroundWindow() != _target) return false;
    if (_source != null && _last == value) return true;
    var track = value.Track;
    if (_source == null)
    {
      var options = new HwndSourceParameters("codex dream skin · 会话滚动条")
      {
        WindowStyle = unchecked((int)0x88000000), // WS_POPUP | WS_DISABLED
        ExtendedWindowStyle = 0x08000000 | 0x80 | 0x20, // NOACTIVATE | TOOLWINDOW | TRANSPARENT
        UsesPerPixelOpacity = true, PositionX = track.X, PositionY = track.Y,
        Width = track.Width, Height = track.Height
      };
      _source = new HwndSource(options) { SizeToContent = Wpf.SizeToContent.Manual };
      _light = light;
      _visual = new ConversationScrollVisual(wallpaper, ConversationScrollVisual.AccentFor(wallpaper), _shade, light);
      _source.RootVisual = _visual;
    }
    _visual!.Update(_client, value);
    if (_last?.Track != track && (NativeWallpaperWindows.GetForegroundWindow() != _target ||
        !NativeWallpaperWindows.SetWindowPos(_source.Handle, IntPtr.Zero, track.X, track.Y, track.Width,
          track.Height, 0x0010 | 0x0040 | 0x0200))) return false;
    _last = value;
    return true;
  }

  private void Hide()
  {
    _requested = 0; _last = null;
    var source = _source; _source = null; _visual = null;
    if (source != null) { source.RootVisual = null; source.Dispose(); }
  }

  public void Dispose() => Hide();
}

internal sealed class ConversationScrollVisual : Wpf.FrameworkElement
{
  private readonly Media.VisualBrush _wallpaper;
  private readonly Media.SolidColorBrush _color, _tint;
  private ConversationScrollLayout _layout;

  internal ConversationScrollVisual(Media.Visual source, Media.Color accent, byte shade = 0, bool light = false)
  {
    IsHitTestVisible = false; Focusable = false;
    _wallpaper = new Media.VisualBrush(source) { ViewboxUnits = Media.BrushMappingMode.RelativeToBoundingBox,
      Stretch = Media.Stretch.Fill, AutoLayoutContent = false };
    // Approximate the client's base color at the same opacity as the leased
    // window. Avoid sampling pixels from other applications.
    byte channel = light ? (byte)249 : (byte)34;
    _tint = new Media.SolidColorBrush(Media.Color.FromArgb(shade, channel, channel, channel));
    _tint.Freeze();
    if (light) accent = Media.Color.FromRgb((byte)(accent.R * .55), (byte)(accent.G * .55), (byte)(accent.B * .55));
    _color = new Media.SolidColorBrush(accent); _color.Freeze();
  }

  internal void Update(Rectangle client, ConversationScrollLayout layout)
  {
    _layout = layout;
    var track = layout.Track;
    _wallpaper.Viewbox = new Wpf.Rect((track.X - client.X) / (double)client.Width, (track.Y - client.Y) / (double)client.Height,
      track.Width / (double)client.Width, track.Height / (double)client.Height);
    InvalidateVisual();
  }

  protected override void OnRender(Media.DrawingContext dc)
  {
    if (_layout.Track.Height == 0) return;
    dc.DrawRectangle(_wallpaper, null, new Wpf.Rect(RenderSize));
    dc.DrawRectangle(_tint, null, new Wpf.Rect(RenderSize));
    var scale = ActualHeight / _layout.Track.Height;
    var width = ActualWidth * .66;
    var thumb = new Wpf.Rect((ActualWidth - width) / 2, _layout.Start * scale, width, _layout.Length * scale);
    dc.DrawRoundedRectangle(_color, null, thumb, width / 2, width / 2);
  }

  // A tiny color swatch from our own ready media, once per attachment. No
  // second player, full-frame bitmap, desktop capture, history or file writes.
  internal static Media.Color AccentFor(Media.Visual media)
  {
    const int edge = 16;
    var drawing = new Media.DrawingVisual();
    using (var dc = drawing.RenderOpen())
      dc.DrawRectangle(new Media.VisualBrush(media) { AutoLayoutContent = false, Stretch = Media.Stretch.Fill }, null,
        new Wpf.Rect(0, 0, edge, edge));
    var bitmap = new Imaging.RenderTargetBitmap(edge, edge, 96, 96, Media.PixelFormats.Pbgra32);
    bitmap.Render(drawing);
    var pixels = new byte[edge * edge * 4];
    bitmap.CopyPixels(pixels, edge * 4, 0);
    return Swatch(pixels);
  }

  internal static Media.Color Swatch(ReadOnlySpan<byte> pixels)
  {
    Span<double> weight = stackalloc double[12];
    Span<double> red = stackalloc double[12], green = stackalloc double[12], blue = stackalloc double[12];
    weight.Clear(); red.Clear(); green.Clear(); blue.Clear();
    var best = 0;
    for (int i = 0; i + 3 < pixels.Length; i += 4)
    {
      if (pixels[i + 3] < 200) continue;
      var c = Color.FromArgb(pixels[i + 2], pixels[i + 1], pixels[i]);
      double brightness = c.GetBrightness(), saturation = c.GetSaturation();
      if (brightness is < .08 or > .93 || saturation < .14) continue;
      var bin = (int)((c.GetHue() + 15) / 30) % 12;
      var score = saturation * (.5 + Math.Min(brightness, 1 - brightness));
      weight[bin] += score;
      red[bin] += score * c.R; green[bin] += score * c.G; blue[bin] += score * c.B;
      if (weight[bin] > weight[best]) best = bin;
    }
    if (weight[best] <= 0) return Media.Color.FromRgb(102, 202, 190);
    var low = Math.Min(red[best], Math.Min(green[best], blue[best]));
    var high = Math.Max(red[best], Math.Max(green[best], blue[best]));
    byte Channel(double sum) => (byte)Math.Clamp(Math.Round(84 + 154 * (sum - low) / Math.Max(.001, high - low)), 0, 255);
    return Media.Color.FromRgb(Channel(red[best]), Channel(green[best]), Channel(blue[best]));
  }
}
