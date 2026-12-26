using System.Windows.Interop;
using System.Windows.Media.Animation;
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
  private readonly System.Windows.Forms.Timer _pulse = new();
  private Rectangle _client;
  private IntPtr _target;
  private long _next, _lastSample, _requested, _activeUntil;
  private HwndSource? _source;
  private WallpaperPreviewSurface? _surface;
  private ConversationScrollVisual? _visual;
  private ConversationScrollLayout? _last;
  private byte _shade;
  private Media.Color? _accent;
  private bool _light, _pending, _disposed;
  internal string Status { get; private set; } = "应用壁纸后，在前台展开左侧会话列表。";

  internal ConversationScrollIndicator() => _pulse.Tick += (_, _) => Pump();

  internal void Tick(IntPtr target, Rectangle client, WallpaperPreviewSurface surface, byte shade, Media.Color? accent)
  {
    if (_disposed) return;
    if (_target != target || _client != client || _shade != shade || _accent != accent || !ReferenceEquals(_surface, surface))
    {
      Hide(); _client = client; _target = target; _surface = surface; _shade = shade; _accent = accent; _next = 0;
    }
    Pump();
  }

  // The host's visibility check stays at 150 ms. Only the narrow decoration
  // can request faster samples. Idle outside the sidebar needs no extra timer.
  internal static int Interval(Rectangle client, Rectangle track, Point pointer, bool moving, bool down)
  {
    var overList = pointer.X >= client.Left && pointer.X < track.Right && pointer.Y >= track.Top && pointer.Y < track.Bottom;
    if (moving || (overList && down)) return 16;
    return overList ? 50 : 0;
  }

  private bool Visible()
  {
    if (SystemInformation.HighContrast) { Status = "高对比度模式下保留系统滚动条。"; return false; }
    return _surface?.IsVisible == true && !_client.IsEmpty && NativeWallpaperWindows.GetForegroundWindow() == _target;
  }

  private void Pump()
  {
    if (_disposed) return;
    try
    {
      var now = Environment.TickCount64;
      if (!Visible()) { Hide(); return; }
      if (_source != null && now - _lastSample > 750) Hide();
      if (_pending || now < _next) return;
      _pulse.Stop();
      var dispatcher = _surface!.Dispatcher;
      var target = _target;
      var client = _client;
      var scale = NativeWallpaperWindows.GetDpiForWindow(target) / 96d;
      _requested = now;
      _pending = true;
      // Never queue another UIA read while this one is in flight. Deliver
      // immediately on the owner thread instead of waiting one more host tick.
      _ = Task.Run(() =>
      {
        ConversationScrollLayout? sample;
        try { sample = _probe.Read(target, client, scale); }
        catch (Exception) { sample = null; }
        if (!dispatcher.HasShutdownStarted) dispatcher.InvokeAsync(() => Complete(sample));
      });
    }
    catch (Exception) { _pending = false; Failed(); }
  }

  private void Complete(ConversationScrollLayout? result)
  {
    _pending = false;
    if (_disposed || _requested == 0) return;
    try
    {
      if (!Visible()) { Hide(); return; }
      var now = Environment.TickCount64;
      if (now - _requested >= 750 || result is not { } sample)
      {
        Status = now - _requested >= 750 ? "上次检测超时，已保留原滚动条。" : "上次未检测到可滚动的会话列表，已保留原样。";
        Hide(); _next = now + 1800;
        return;
      }
      bool down = (Control.MouseButtons & MouseButtons.Left) != 0;
      if (_last is { } last && last.Track == sample.Track && last.Start != sample.Start)
        _activeUntil = now + 260;
      bool placed = TryShow(sample, _surface!, !down);
      RecordPlacement(placed, now);
      if (!placed) return;
      var interval = Interval(_client, sample.Track, Cursor.Position, now < _activeUntil, down);
      if (interval == 0) return;
      _next = Math.Max(now + 1, _requested + interval);
      _pulse.Interval = (int)(_next - now);
      _pulse.Start();
    }
    catch (Exception) { Failed(); }
  }

  private void Failed()
  {
    Hide(); _next = Environment.TickCount64 + 5000; Status = "暂时无法显示会话滚动条，已保留原样。";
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

  private bool TryShow(ConversationScrollLayout value, WallpaperPreviewSurface wallpaper, bool smooth)
  {
    var light = StatusbarPalette.ForWindow(_target) == StatusbarPalette.Light;
    if (_source != null && _light != light) Detach();
    if (NativeWallpaperWindows.GetForegroundWindow() != _target) return false;
    if (_source != null && _last == value && smooth) return true;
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
      _visual = new ConversationScrollVisual(wallpaper, _accent ?? ConversationScrollVisual.AccentFor(wallpaper), _shade, light);
      _source.RootVisual = _visual;
    }
    _visual!.Update(_client, value, smooth);
    if (_last?.Track != track && (NativeWallpaperWindows.GetForegroundWindow() != _target ||
        !NativeWallpaperWindows.SetWindowPos(_source.Handle, IntPtr.Zero, track.X, track.Y, track.Width,
          track.Height, 0x0010 | 0x0040 | 0x0200))) return false;
    _last = value;
    return true;
  }

  private void Hide()
  {
    _pulse.Stop();
    _requested = 0; _activeUntil = 0;
    Detach();
  }

  private void Detach()
  {
    _last = null;
    var source = _source; _source = null; _visual = null;
    if (source != null) { source.RootVisual = null; source.Dispose(); }
  }

  public void Dispose()
  {
    if (_disposed) return;
    _disposed = true;
    Hide(); _pulse.Dispose(); _surface = null;
  }
}

internal sealed class ConversationScrollVisual : Wpf.FrameworkElement
{
  private readonly Media.VisualBrush _wallpaper;
  private readonly Media.SolidColorBrush _color, _tint;
  private ConversationScrollLayout _layout;
  private readonly Media.TranslateTransform _thumb = new();
  private double _renderScale;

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

  // Interpolate only small wheel/key steps. A thumb drag, list resize,
  // page jump or disabled system animations always use the measured point.
  internal static int Tween(ConversationScrollLayout before, ConversationScrollLayout after, bool enabled)
  {
    int delta = Math.Abs(after.Start - before.Start);
    return enabled && before.Track == after.Track && before.Length == after.Length &&
      delta > 1 && delta <= after.Track.Height / 4 ? 32 : 0;
  }

  internal void Update(Rectangle client, ConversationScrollLayout layout, bool smooth = false)
  {
    var before = _layout;
    _layout = layout;
    var track = layout.Track;
    if (before.Track != track)
    {
      _wallpaper.Viewbox = new Wpf.Rect((track.X - client.X) / (double)client.Width, (track.Y - client.Y) / (double)client.Height,
        track.Width / (double)client.Width, track.Height / (double)client.Height);
    }
    if (before.Track != track || before.Length != layout.Length) InvalidateVisual();
    var duration = Tween(before, layout, smooth && Wpf.SystemParameters.ClientAreaAnimation);
    // Retarget from the displayed position. Only the retained thumb transform
    // changes during scrolling, not the wallpaper brush or window bounds.
    var from = _thumb.Y;
    _thumb.BeginAnimation(Media.TranslateTransform.YProperty, null);
    _thumb.Y = layout.Start * _renderScale;
    if (duration != 0 && _renderScale > 0)
      _thumb.BeginAnimation(Media.TranslateTransform.YProperty,
        new DoubleAnimation(from, _thumb.Y, TimeSpan.FromMilliseconds(duration)) { FillBehavior = FillBehavior.Stop });
  }

  protected override void OnRender(Media.DrawingContext dc)
  {
    if (_layout.Track.Height == 0) return;
    dc.DrawRectangle(_wallpaper, null, new Wpf.Rect(RenderSize));
    dc.DrawRectangle(_tint, null, new Wpf.Rect(RenderSize));
    _renderScale = ActualHeight / _layout.Track.Height;
    _thumb.Y = _layout.Start * _renderScale;
    var width = ActualWidth * .66;
    var thumb = new Wpf.Rect((ActualWidth - width) / 2, 0, width, _layout.Length * _renderScale);
    dc.PushTransform(_thumb);
    dc.DrawRoundedRectangle(_color, null, thumb, width / 2, width / 2);
    dc.Pop();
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
