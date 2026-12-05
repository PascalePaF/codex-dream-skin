using System.Runtime.InteropServices;
using System.Windows.Automation;
using UiPoint = System.Windows.Point;
using UiRect = System.Windows.Rect;

namespace CodexDreamSkin.Manager;

/// <summary>Locates the first empty space to the right of the composer's permissions control.</summary>
internal sealed class StatusbarComposerLocator : IDisposable
{
  private static readonly SemaphoreSlim Provider = new(1, 1);
  private static readonly string[] PermissionLabels =
  [
    "权限", "權限", "完全访问", "完全存取", "permission", "full access", "approval mode",
    "autorisations", "accès complet", "berechtigung", "vollzugriff", "permisos", "acceso completo",
    "permissão", "permissões", "acesso total", "autorizzazioni", "accesso completo",
    "権限", "フルアクセス", "권한", "전체 액세스"
  ];
  private sealed record Layout(Rectangle Slot, Rectangle Permission)
  {
    // A cheap native visibility check covers the permission control and the beginning of
    // the slot. The presentation layer separately verifies both actual button bounds.
    public Rectangle ProbeArea => Rectangle.FromLTRB(Permission.Left, Permission.Top,
      Math.Min(Slot.Right, Slot.Left + Math.Max(32, Permission.Height * 2)), Permission.Bottom);
  }

  private static readonly SemaphoreSlim HeaderProvider = new(1, 1);
  private readonly Func<AutomationElement, string?>? _readHeader;
  private readonly CancellationTokenSource _lifetime = new();
  private readonly object _sync = new();
  private StatusbarWindowTarget? _target;
  private long _lastAttempt, _generation;
  private int _misses;
  private bool _busy, _covered, _disposed, _wasForeground;
  private Layout? _layout, _visibilityHint;
  private long _layoutAt, _headerAttempt, _headerAt;
  private AutomationElement? _headerElement;
  private string? _title;
  private bool _headerBusy;

  // Only the geometry worker owns these provider references.
  private StatusbarWindowTarget? _lastProbe;
  private AutomationElement? _composer;

  public StatusbarComposerLocator(Func<AutomationElement, string?>? readHeader = null) => _readHeader = readHeader;
  public string? VisibleConversationTitle { get; private set; }

  public Rectangle? Find(StatusbarWindowTarget target)
  {
    lock (_sync)
    {
      VisibleConversationTitle = null;
      if (_disposed) return null;
      if (_target != target)
      {
        Invalidate();
        _target = target;
      }
      bool foreground = NativeWallpaperWindows.GetForegroundWindow() == target.Handle;
      if (foreground && !_wasForeground && _layout == null) _lastAttempt = 0;
      _wasForeground = foreground;
      // A hint only controls when to probe the official window again. It never
      // authorizes display, even if another application has just uncovered the slot.
      if (_visibilityHint != null && !StatusbarForeground.CanPresent(target, _visibilityHint.ProbeArea))
      {
        if (!_covered)
        {
          _covered = true;
          _generation++;
          ClearCurrent();
          _lastAttempt = 0;
        }
        if (!foreground) return null;
      }
      else _covered = false;
      var now = Environment.TickCount64;
      bool coldBackground = !foreground && _visibilityHint == null;
      int interval = coldBackground ? 5000 : _layout != null ? (foreground ? 650 : 1100) : _misses < 2 ? 650 : 2400;
      if (!_busy && (_lastAttempt == 0 || now - _lastAttempt >= interval))
      {
        _lastAttempt = now;
        if (coldBackground && !StatusbarForeground.HasExposedContent(target)) return null;
        _busy = true;
        var generation = _generation;
        var token = _lifetime.Token;
        _ = Task.Run(() => Refresh(target, generation, token));
      }
      // Only verified geometry can be shown. A log read or a slow title provider is
      // independent of it; neither can expire an otherwise freshly measured toolbar.
      if (_covered || _layout == null || now - _layoutAt > 3000) return null;
      if (_headerAt != 0 && now - _headerAt <= 4000) VisibleConversationTitle = _title;
      return _layout.Slot;
    }
  }

  public void Reset()
  {
    lock (_sync)
    {
      if (!_target.HasValue) return;
      Invalidate();
      _target = null;
    }
  }

  private void Invalidate()
  {
    _generation++;
    _lastAttempt = 0;
    _misses = 0;
    _covered = false;
    _wasForeground = false;
    _visibilityHint = null;
    ClearCurrent();
  }

  private void ClearCurrent()
  {
    _layout = null;
    _headerElement = null;
    _title = null;
    _headerAttempt = _headerAt = 0;
    VisibleConversationTitle = null;
  }

  private void Refresh(StatusbarWindowTarget target, long generation, CancellationToken token)
  {
    Layout? measured = null;
    Layout? hint = null;
    AutomationElement? element = null;
    bool acquired = false;
    long measuredAt = 0;
    try
    {
      token.ThrowIfCancellationRequested();
      acquired = Provider.Wait(0);
      if (!acquired) return;
      if (_lastProbe != target) _composer = null;
      _lastProbe = target;
      element = _composer;
      if (element != null)
      {
        measuredAt = Environment.TickCount64;
        try { measured = ReadSlot(element, target, token, out hint); }
        catch (Exception error) when (AutomationUnavailable(error)) { }
      }
      if (measured == null && hint == null)
      {
        // A React re-render can replace the editor node during a reply. Recover within
        // this refresh instead of flashing a missing frame before a later rediscovery.
        element = LocateComposer(target, token);
        if (element != null)
        {
          measuredAt = Environment.TickCount64;
          measured = ReadSlot(element, target, token, out hint);
        }
      }
      if (Environment.TickCount64 - measuredAt > 1700) measured = null;
      _composer = measured == null ? null : element;
    }
    catch (Exception ex) when (ex is OperationCanceledException || AutomationUnavailable(ex))
    {
      _composer = null;
    }
    finally
    {
      if (acquired) Provider.Release();
      lock (_sync)
      {
        _busy = false;
        if (!_disposed && generation == _generation && acquired)
        {
          if (measured == null || element == null)
          {
            _misses = Math.Min(_misses + 1, 2);
            ClearCurrent();
            // If the known physical spot is covered, remember where to check again when
            // revealed. An exposed window that lost its actual editor has no usable route.
            if (hint != null) _visibilityHint = hint;
            else if (_visibilityHint != null && StatusbarForeground.CanPresent(target, _visibilityHint.ProbeArea))
              _visibilityHint = null;
          }
          else
          {
            _misses = 0;
            _layoutAt = measuredAt;
            _layout = _visibilityHint = measured;
            _covered = false;
            ScheduleHeader(element, generation, token);
          }
        }
      }
    }
  }

  private void ScheduleHeader(AutomationElement element, long generation, CancellationToken token)
  {
    if (_readHeader == null) return;
    if (!ReferenceEquals(_headerElement, element))
    {
      _headerElement = element;
      _title = null;
      _headerAttempt = _headerAt = 0;
    }
    var now = Environment.TickCount64;
    if (_headerBusy || (_headerAttempt != 0 && now - _headerAttempt < 650)) return;
    _headerBusy = true;
    _headerAttempt = now;
    _ = Task.Run(() =>
    {
      string? title = null;
      bool acquired = false;
      try
      {
        token.ThrowIfCancellationRequested();
        acquired = HeaderProvider.Wait(0);
        if (acquired) title = _readHeader(element);
      }
      catch (Exception ex) when (ex is OperationCanceledException || AutomationUnavailable(ex)) { }
      finally
      {
        if (acquired) HeaderProvider.Release();
        lock (_sync)
        {
          _headerBusy = false;
          if (!_disposed && acquired && generation == _generation && ReferenceEquals(_headerElement, element) &&
              Environment.TickCount64 - now < 3500)
          {
            _title = title;
            _headerAt = now;
          }
        }
      }
    });
  }

  private static bool AutomationUnavailable(Exception ex) => ex is ElementNotAvailableException or
    ElementNotEnabledException or COMException or InvalidComObjectException or InvalidOperationException or
    ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception or TimeoutException or
    UnauthorizedAccessException or System.Security.SecurityException;

  private static CacheRequest Properties(TreeScope scope)
  {
    var request = new CacheRequest { TreeScope = scope, TreeFilter = Automation.RawViewCondition };
    request.Add(AutomationElement.ControlTypeProperty);
    request.Add(AutomationElement.BoundingRectangleProperty);
    request.Add(AutomationElement.ClassNameProperty);
    request.Add(AutomationElement.IsOffscreenProperty);
    return request;
  }

  private static bool IsComposer(string name) =>
    name.Contains("ComposerLayoutBody", StringComparison.OrdinalIgnoreCase) ||
    name.Contains("ComposerLayoutRoot", StringComparison.OrdinalIgnoreCase);

  private static AutomationElement? LocateComposer(StatusbarWindowTarget target, CancellationToken token)
  {
    var single = Properties(TreeScope.Element);
    var walker = TreeWalker.RawViewWalker;
    var scale = Math.Max(96u, target.Dpi) / 96d;
    // Hit-test only points owned by the official window. These are search seeds; no pixel
    // coordinate ever becomes a placement until the actual permission and toolbar are measured.
    if (NativeWallpaperWindows.GetForegroundWindow() == target.Handle)
    {
      foreach (var xPart in new[] { 0.62, 0.40, 0.79 })
      foreach (var yPart in new[] { target.Bounds.Bottom - 75 * scale, target.Bounds.Bottom - 38 * scale,
                                    target.Bounds.Top + target.Bounds.Height * 0.55 })
      {
        token.ThrowIfCancellationRequested();
        var point = new Point(target.Bounds.Left + (int)(target.Bounds.Width * xPart), (int)yPart);
        if (GetAncestor(WindowFromPoint(point), 2) != target.Handle) continue;
        AutomationElement? node;
        using (single.Activate()) node = AutomationElement.FromPoint(new UiPoint(point.X, point.Y));
        for (int depth = 0; node != null && depth < 7; depth++)
        {
          if (IsComposer(node.Cached.ClassName)) return node;
          if (node.Cached.ControlType == ControlType.Document) break;
          node = walker.GetParent(node, single);
        }
      }
    }

    // Chromium also exposes the editor under its render child. Walk only a bounded number
    // of layout containers from the end of each branch. Never descend into a transcript.
    var render = FindWindowEx(target.Handle, IntPtr.Zero, "Chrome_RenderWidgetHostHWND", null);
    if (render == IntPtr.Zero) return null;
    var root = AutomationElement.FromHandle(render);
    if (root == null) return null;
    int remaining = 120;
    return SearchContainers(root, target.Bounds, single, 0, ref remaining, token);
  }

  private static AutomationElement? SearchContainers(AutomationElement parent, Rectangle client, CacheRequest request,
      int depth, ref int remaining, CancellationToken token)
  {
    if (remaining <= 0 || depth > 32) return null;
    var walker = TreeWalker.RawViewWalker;
    var node = walker.GetLastChild(parent, request);
    while (node != null && remaining-- > 0)
    {
      token.ThrowIfCancellationRequested();
      var data = node.Cached;
      var type = data.ControlType;
      var rect = ToRect(data.BoundingRectangle);
      var css = data.ClassName;
      if (IsComposer(css) && !data.IsOffscreen && rect.IntersectsWith(client)) return node;
      if ((type == ControlType.Group || type == ControlType.Pane || type == ControlType.Document) &&
          !data.IsOffscreen && rect.Width >= 160 && rect.Height >= 32 && rect.IntersectsWith(client) &&
          !css.Contains("sidebar-item", StringComparison.OrdinalIgnoreCase) &&
          !css.StartsWith("group/sidebar ", StringComparison.OrdinalIgnoreCase) &&
          !css.Contains("markdown", StringComparison.OrdinalIgnoreCase))
      {
        if (css.Contains("thread-scroll-container", StringComparison.Ordinal))
        {
          // Direct children include a potentially unbounded number of messages. Inspect
          // only the last few structural siblings and enter only the verified footer.
          var tail = walker.GetLastChild(node, request);
          for (int i = 0; i < 5 && tail != null && remaining-- > 0; i++, tail = walker.GetPreviousSibling(tail, request))
          {
            token.ThrowIfCancellationRequested();
            var childCss = tail.Cached.ClassName;
            if (IsComposer(childCss)) return tail;
            if (!childCss.StartsWith("footer-", StringComparison.OrdinalIgnoreCase) &&
                !childCss.Contains("--thread-composer-bottom-inset", StringComparison.Ordinal)) continue;
            var nested = SearchContainers(tail, client, request, depth + 1, ref remaining, token);
            if (nested != null) return nested;
          }
        }
        else
        {
          var nested = SearchContainers(node, client, request, depth + 1, ref remaining, token);
          if (nested != null) return nested;
        }
      }
      node = walker.GetPreviousSibling(node, request);
    }
    return null;
  }

  private static Layout? ReadSlot(AutomationElement composer, StatusbarWindowTarget target, CancellationToken token, out Layout? hint)
  {
    hint = null;
    var cache = Properties(TreeScope.Element | TreeScope.Children);
    var container = composer.GetUpdatedCache(cache);
    var body = ToRect(container.Cached.BoundingRectangle);
    if (container.Cached.IsOffscreen || !body.IntersectsWith(target.Bounds)) return null;
    if (container.CachedChildren.Count > 40) return null;
    var observed = new List<(AutomationElement Element, ControlType Type, Rectangle Bounds)>();
    var editor = Rectangle.Empty;
    int visited = 0;
    if (!Collect(container, 0)) return null;
    if (editor.IsEmpty) return null;
    foreach (var item in observed)
    {
      if (item.Type != ControlType.Button && item.Type != ControlType.ComboBox) continue;
      if (item.Bounds.Top < editor.Bottom - 3 || item.Bounds.Left > body.Left + 0.65 * body.Width) continue;
      // Query only actual toolbar button names, never the edit value, message text or document.
      if (!IsPermissionLabel(item.Element.Current.Name)) continue;
      // A decorative glyph or the editor scrollbar cannot by itself certify the far edge.
      if (!observed.Any(o => (o.Type == ControlType.Button || o.Type == ControlType.ComboBox) &&
          o.Bounds.Left >= item.Bounds.Right && o.Bounds.Bottom > item.Bounds.Top && o.Bounds.Top < item.Bounds.Bottom))
        return null;
      var slot = AvailableSpace(target.Bounds, editor, body, item.Bounds, observed.Select(o => o.Bounds), target.Dpi);
      if (slot == null) return null;
      var layout = new Layout(slot.Value, item.Bounds);
      hint = layout;
      return StatusbarForeground.CanPresent(target, layout.ProbeArea) &&
        PermissionIsExposed(item.Element, item.Bounds, target.Handle, token) ? layout : null;
    }
    return null;

    bool Collect(AutomationElement group, int depth)
    {
      foreach (AutomationElement child in group.CachedChildren)
      {
        token.ThrowIfCancellationRequested();
        if (++visited > 64) return false;
        var data = child.Cached;
        var bounds = ToRect(data.BoundingRectangle);
        if (data.IsOffscreen || bounds.IsEmpty || !bounds.IntersectsWith(body)) continue;
        var type = data.ControlType;
        if (type == ControlType.Edit)
        {
          if (data.ClassName.Contains("ProseMirror", StringComparison.Ordinal)) editor = bounds;
          continue;
        }
        if (type == ControlType.Group || type == ControlType.Pane || type == ControlType.ToolBar)
        {
          // The tiny scrollbar lives in the same composer, but can itself cover a slot.
          if (depth == 2 || bounds.Width < 18) observed.Add((child, type, bounds));
          else if (!Collect(child.GetUpdatedCache(cache), depth + 1)) return false;
        }
        else observed.Add((child, type, bounds));
      }
      return true;
    }
  }

  internal enum PermissionHit { Confirmed, Container, Other }

  private static bool PermissionIsExposed(AutomationElement permission, Rectangle rect, IntPtr hwnd, CancellationToken token)
  {
    var point = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
    var foreground = NativeWallpaperWindows.GetForegroundWindow();
    if (foreground == IntPtr.Zero) return false;
    return ConfirmPermissionHit(
      () => NativeWallpaperWindows.GetForegroundWindow() == foreground && GetAncestor(WindowFromPoint(point), 2) == hwnd,
      () => HitAtPermission(point, rect, permission), token,
      static cancellation => cancellation.WaitHandle.WaitOne(40));
  }

  private static PermissionHit HitAtPermission(Point point, Rectangle button, AutomationElement permission)
  {
    var hit = AutomationElement.FromPoint(new UiPoint(point.X, point.Y));
    if (hit == null) return PermissionHit.Other;
    var current = hit.Current;
    var type = current.ControlType;
    if (type == ControlType.Group || type == ControlType.Document || type == ControlType.Pane)
    {
      var bounds = ToRect(current.BoundingRectangle);
      if (bounds.Contains(button) && bounds.Width >= button.Width * 2 && bounds.Height >= button.Height * 1.5)
        return PermissionHit.Container;
    }
    var walker = TreeWalker.RawViewWalker;
    for (int i = 0; hit != null && i < 6; i++, hit = walker.GetParent(hit))
      if (Automation.Compare(hit, permission)) return PermissionHit.Confirmed;
    return PermissionHit.Other;
  }

  internal static bool ConfirmPermissionHit(Func<bool> ownsForegroundPoint, Func<PermissionHit> hitTest,
      CancellationToken token, Action<CancellationToken> waitForRenderer)
  {
    // Chromium can answer a new point synchronously with its document root while its
    // renderer resolves the actual child. Retry the *same* point only for that coarse
    // answer. An unrelated control, a window switch, or a persistent root cannot qualify.
    for (int attempt = 0; attempt < 4; attempt++)
    {
      token.ThrowIfCancellationRequested();
      if (!ownsForegroundPoint()) return false;
      var hit = hitTest();
      token.ThrowIfCancellationRequested();
      if (hit == PermissionHit.Confirmed) return ownsForegroundPoint();
      if (hit != PermissionHit.Container || attempt == 3) return false;
      waitForRenderer(token);
    }
    return false;
  }

  internal static bool IsPermissionLabel(string? name)
  {
    if (string.IsNullOrWhiteSpace(name) || name.Length > 150) return false;
    return PermissionLabels.Any(label => name.Contains(label, StringComparison.OrdinalIgnoreCase));
  }

  internal static Rectangle? AvailableSpace(Rectangle client, Rectangle editor, Rectangle body, Rectangle permission,
      IEnumerable<Rectangle> occupied, uint dpi)
  {
    double scale = Math.Max(96u, dpi) / 96d;
    int gap = (int)Math.Ceiling(6 * scale);
    if (permission.Width <= 0 || permission.Height < 16 * scale || permission.Height > 60 * scale ||
        !client.Contains(permission) || !body.Contains(permission) || editor.Width <= 0 ||
        permission.Top < editor.Bottom - Math.Ceiling(3 * scale)) return null;
    int left = permission.Right + gap;
    int right = Math.Min(client.Right, body.Right) - gap;
    bool hasRightControl = false;
    foreach (var other in occupied)
    {
      if (other.Right <= permission.Right || other.Bottom <= permission.Top || other.Top >= permission.Bottom) continue;
      right = Math.Min(right, other.Left - gap);
      hasRightControl = true;
    }
    if (!hasRightControl || right - left < 32 * scale) return null;
    return Rectangle.FromLTRB(left, permission.Top, right, permission.Bottom);
  }

  private static Rectangle ToRect(UiRect rect)
  {
    if (rect.IsEmpty || !double.IsFinite(rect.X) || !double.IsFinite(rect.Y) ||
        !double.IsFinite(rect.Right) || !double.IsFinite(rect.Bottom)) return Rectangle.Empty;
    return Rectangle.FromLTRB((int)Math.Floor(rect.X), (int)Math.Floor(rect.Y),
      (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom));
  }

  public void Dispose()
  {
    lock (_sync)
    {
      if (_disposed) return;
      _disposed = true;
      Invalidate();
      _lifetime.Cancel();
      _lifetime.Dispose();
    }
  }

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);
  [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
  [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flag);
}
