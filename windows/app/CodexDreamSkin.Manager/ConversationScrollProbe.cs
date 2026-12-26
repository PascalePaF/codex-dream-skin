using System.Runtime.InteropServices;
using System.Windows.Automation;
using Wpf = System.Windows;

namespace CodexDreamSkin.Manager;

// The visual strip belongs to the wallpaper. Nothing here sets a scroll position,
// reads a title, walks the conversation tree or sends input to the client.
internal readonly record struct ConversationScrollLayout(Rectangle Track, int Start, int Length)
{
  public static ConversationScrollLayout? Measure(Rectangle client, Rectangle list, double dpi,
    double viewPercent, double positionPercent)
  {
    if (!double.IsFinite(dpi) || dpi is < .75 or > 5 || !double.IsFinite(viewPercent) ||
        !double.IsFinite(positionPercent) || viewPercent is <= 0 or >= 100 || positionPercent is < 0 or > 100 ||
        !client.Contains(list) || list.Left - client.Left > 110 * dpi || list.Width < 110 * dpi ||
        list.Right - client.Left > Math.Min(client.Width * .57, 620 * dpi) ||
        list.Height < Math.Max(140 * dpi, client.Height * .33)) return null;
    var width = (int)Math.Round(8 * dpi);
    var height = Math.Clamp((int)Math.Round(list.Height * viewPercent / 100), (int)Math.Round(22 * dpi), list.Height - 1);
    var position = (int)Math.Round((list.Height - height) * positionPercent / 100);
    return new(new Rectangle(list.Right - width, list.Top, width, list.Height), position, height);
  }
}

internal sealed class ConversationScrollProbe
{
  private AutomationElement? _last;
  private CacheRequest? _position;
  private IntPtr _owner;
  private Rectangle _bounds;
  private long _expires;
  private int _probeIndex;

  // Try another row only on a later retry. Keep the same probe budget even
  // when the centre happens to land on a divider, a menu or an empty gap.
  internal static Point ProbePoint(Rectangle client, double scale, int index)
  {
    var fraction = index switch { 1 => .32, 2 => .68, _ => .50 };
    return new Point(client.Left + (int)(120 * scale), client.Top + (int)(client.Height * fraction));
  }

  // Called serially on a pool thread. Probe a single exposed sidebar branch,
  // then reuse its ScrollPattern for a short time. Never infer scroll from the
  // number or names of visible chats.
  internal ConversationScrollLayout? Read(IntPtr owner, Rectangle client, double scale)
  {
    try
    {
      var index = _probeIndex;
      var point = ProbePoint(client, scale, index);
      _probeIndex = (index + 1) % 3;
      if (!client.Contains(point) || NativeWallpaperWindows.GetForegroundWindow() != owner ||
          GetAncestor(WindowFromPoint(point), 2) != owner) return null;
      var now = Environment.TickCount64;
      if (_last is not null && owner == _owner && client == _bounds && now < _expires)
      {
        var value = ReadPosition(_last, client, scale);
        if (value != null) { _probeIndex = index; return value; }
      }
      _last = null;
      var request = new CacheRequest { TreeScope = TreeScope.Element };
      request.Add(AutomationElement.ClassNameProperty);
      request.Add(AutomationElement.IsOffscreenProperty);
      request.Add(AutomationElement.ControlTypeProperty);
      request.Add(AutomationElement.IsScrollPatternAvailableProperty);
      AutomationElement? node;
      using (request.Activate()) node = AutomationElement.FromPoint(new Wpf.Point(point.X, point.Y));
      AutomationElement? candidate = null;
      ConversationScrollLayout? layout = null;
      var sidebar = false;
      for (var depth = 0; node != null && depth < 16; depth++)
      {
        var info = node.Cached;
        if (info.IsOffscreen || info.ControlType == ControlType.Document) break;
        string css = info.ClassName ?? "";
        if (css.Contains("thread-scroll-container", StringComparison.Ordinal) ||
            css.Contains("app-shell-main-content", StringComparison.Ordinal)) return null;
        sidebar |= IsSidebar(css);
        if (candidate == null && node.GetCachedPropertyValue(AutomationElement.IsScrollPatternAvailableProperty) is true)
        {
          layout = ReadPosition(node, client, scale);
          if (layout.HasValue) candidate = node;
        }
        if (sidebar && candidate != null)
        {
          _probeIndex = index;
          _owner = owner; _bounds = client; _last = candidate; _expires = now + 1500;
          return layout;
        }
        node = TreeWalker.RawViewWalker.GetParent(node, request);
      }
    }
    catch (Exception e) when (e is COMException or ElementNotAvailableException or InvalidOperationException or ArgumentException)
    { _last = null; }
    return null;
  }

  internal static bool IsSidebar(string classes) =>
    classes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(c => c is "sidebar" or "group/sidebar" ||
      c.StartsWith("sidebar-item", StringComparison.Ordinal) || c.StartsWith("sidebar-scroll", StringComparison.Ordinal) ||
      c.StartsWith("app-shell-sidebar", StringComparison.Ordinal) || c == "group/sidebar-item");

  // A single element-only refresh per sample, rather than five separate
  // cross-process property reads. Missing properties must never imply 0%.
  private static CacheRequest PositionRequest()
  {
    var request = new CacheRequest { TreeScope = TreeScope.Element };
    request.Add(AutomationElement.IsOffscreenProperty);
    request.Add(AutomationElement.BoundingRectangleProperty);
    request.Add(ScrollPattern.VerticalViewSizeProperty);
    request.Add(ScrollPattern.VerticalScrollPercentProperty);
    return request;
  }

  private ConversationScrollLayout? ReadPosition(AutomationElement element, Rectangle client, double scale)
  {
    var current = element.GetUpdatedCache(_position ??= PositionRequest());
    if (current.Cached.IsOffscreen) return null;
    var rect = current.Cached.BoundingRectangle;
    if (rect.IsEmpty || !double.IsFinite(rect.Width + rect.Height + rect.X + rect.Y)) return null;
    var list = Rectangle.FromLTRB((int)Math.Round(rect.Left), (int)Math.Round(rect.Top),
      (int)Math.Round(rect.Right), (int)Math.Round(rect.Bottom));
    if (current.GetCachedPropertyValue(ScrollPattern.VerticalViewSizeProperty, true) is double view &&
        current.GetCachedPropertyValue(ScrollPattern.VerticalScrollPercentProperty, true) is double position)
      return ConversationScrollLayout.Measure(client, list, scale, view, position);
    // Some providers expose ScrollPattern but not its individual cached properties.
    if (!element.TryGetCurrentPattern(ScrollPattern.Pattern, out var raw) || raw is not ScrollPattern scroll) return null;
    return ConversationScrollLayout.Measure(client, list, scale, scroll.Current.VerticalViewSize,
      scroll.Current.VerticalScrollPercent);
  }

  [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
  [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
}
