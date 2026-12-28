using System.Runtime.InteropServices;
using System.Windows.Automation;
using UiPoint = System.Windows.Point;
using UiRect = System.Windows.Rect;

namespace CodexDreamSkin.Manager;

/// <summary>Measures the free space between verified controls in the visible conversation's composer.</summary>
internal sealed partial class StatusbarComposerLocator : IDisposable
{
  private static readonly SemaphoreSlim Provider = new(1, 1);
  private static readonly string[] PermissionLabels =
  [
    "权限", "權限", "完全访问", "完全存取", "permission", "full access", "approval mode",
    "autorisations", "accès complet", "berechtigung", "vollzugriff", "permisos", "acceso completo",
    "permissão", "permissões", "acesso total", "autorizzazioni", "accesso completo",
    "権限", "フルアクセス", "권한", "전체 액세스"
  ];
  internal enum ToolbarAction { Other, Permission, Add, Model, VoiceOrSubmit }
  internal readonly record struct ToolbarButton(Rectangle Bounds, ToolbarAction Action);
  internal sealed record RowControls(AutomationElement Composer, AutomationElement Editor, AutomationElement Left, AutomationElement Right,
    AutomationElement? Trailing);
  internal sealed record Layout(Rectangle Slot, Rectangle Anchor, Rectangle Model = default, Rectangle Trailing = default,
    Rectangle PermissionRight = default)
  {
    public Rectangle RightControl => RequiresConversation ? Model : PermissionRight;
    public bool RequiresConversation => !Model.IsEmpty;
    internal RowControls? Controls { get; init; }
    internal bool MenuOpen { get; init; }
    // A cheap native visibility check covers the left anchor and the beginning of
    // the slot. The presentation layer separately verifies both actual button bounds.
    public Rectangle ProbeArea => Rectangle.FromLTRB(Anchor.Left, Anchor.Top,
      Math.Min(Slot.Right, Slot.Left + Math.Max(32, Anchor.Height * 2)), Anchor.Bottom);

    internal Layout Move(int dx, int dy)
    {
      Rectangle Shift(Rectangle r) { if (!r.IsEmpty) r.Offset(dx, dy); return r; }
      return this with { Slot = Shift(Slot), Anchor = Shift(Anchor), Model = Shift(Model),
        Trailing = Shift(Trailing), PermissionRight = Shift(PermissionRight) };
    }
  }

  // Geometry belongs to a verified owner and composer. A short provider interruption may
  // bridge a typing update. A verified departure always revokes the attachment immediately.
  internal enum RowState { Unavailable, Verified, Menu, Departed }
  internal readonly record struct Observation(RowState State, Layout? Row = null, string? Title = null,
    bool ReplacedEditor = false);
  internal sealed class Attachment
  {
    internal Layout? Row { get; private set; }
    internal string? Title { get; private set; }
    internal bool Menu { get; private set; }
    internal bool HeaderConfirmed { get; private set; }
    internal long Revision { get; private set; }
    private long _verifiedAt;
    // Keep a short grace period for a busy UIA provider while a user composes a character.
    internal const int EvidenceLifetimeMs = 3200;
    internal Rectangle? Slot => Menu ? null : Row?.Slot;

    internal void Move(int dx, int dy) => Row = Row?.Move(dx, dy);

    internal void Expire(long now)
    {
      if (Row != null && now - _verifiedAt >= EvidenceLifetimeMs) Observe(new(RowState.Departed), now);
    }

    internal void Observe(Observation result) => Observe(result, Environment.TickCount64);

    internal void Observe(Observation result, long now)
    {
      HeaderConfirmed = result.State is RowState.Verified or RowState.Menu && result.Row != null &&
        IsNamedConversation(result.Title);
      if (result.State == RowState.Unavailable) return;
      if (result.State == RowState.Departed)
      {
        if (Row != null) Revision++;
        Row = null;
        Title = null;
        Menu = false;
        return;
      }
      if (result.Row == null || (result.Row.RequiresConversation && !IsNamedConversation(result.Title))) return;
      _verifiedAt = now;
      if (Row == null || Title != result.Title || result.ReplacedEditor) Revision++;
      Row = result.Row;
      Title = result.Title;
      Menu = result.State == RowState.Menu;
    }
  }

  private readonly Attachment _attachment = new();
  private readonly CancellationTokenSource _lifetime = new();
  private readonly object _sync = new();
  private StatusbarWindowTarget? _target;
  private long _lastAttempt, _generation;
  private bool _busy, _disposed, _wasForeground;
  private int _misses;
  // Only the single accessibility worker accesses these provider references.
  private IntPtr _lastHandle;
  private uint _lastPid;
  private AutomationElement? _composer;

  public string? VisibleConversationTitle { get; private set; }
  internal bool HeaderConfirmed { get; private set; }
  public Rectangle? Find(StatusbarWindowTarget target) => Find(target, out _, out _);
  public Rectangle? Find(StatusbarWindowTarget target, out string? title) => Find(target, out title, out _);

  public Rectangle? Find(StatusbarWindowTarget target, out string? title, out long revision)
  {
    lock (_sync)
    {
      HeaderConfirmed = false;
      title = null;
      VisibleConversationTitle = null;
      revision = _attachment.Revision;
      if (_disposed) return null;
      if (_target != target)
      {
        if (_target is { } old && _attachment.Row != null && old.Handle == target.Handle &&
            old.ProcessId == target.ProcessId && old.Dpi == target.Dpi && old.Bounds.Size == target.Bounds.Size)
        {
          // Moving a window on the same monitor preserves its verified client-relative controls.
          _generation++;
          _lastAttempt = 0;
          _attachment.Move(target.Bounds.X - old.Bounds.X, target.Bounds.Y - old.Bounds.Y);
        }
        else Invalidate();
        _target = target;
      }
      bool foreground = NativeWallpaperWindows.GetForegroundWindow() == target.Handle;
      if (foreground && !_wasForeground && _attachment.Row == null) _lastAttempt = 0;
      _wasForeground = foreground;
      var now = Environment.TickCount64;
      _attachment.Expire(now);
      var previous = _attachment.Row;
      int interval = previous != null ? (foreground ? 380 : 1400) :
        !foreground ? 5000 : _misses < 2 ? 380 : 900;
      if (!_busy && (_lastAttempt == 0 || now - _lastAttempt >= interval))
      {
        _lastAttempt = now;
        _busy = true;
        var generation = _generation;
        var previousTitle = _attachment.Title;
        var token = _lifetime.Token;
        _ = Task.Run(() => Refresh(target, generation, previous, previousTitle, token));
      }
      revision = _attachment.Revision;
      title = VisibleConversationTitle = _attachment.Title;
      HeaderConfirmed = _attachment.HeaderConfirmed;
      if (_attachment.Slot.HasValue && StatusbarForeground.OwnerMenuOpen(target)) return null;
      return _attachment.Slot;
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
    _wasForeground = false;
    VisibleConversationTitle = null;
    _attachment.Observe(new(RowState.Departed));
  }

  private void Refresh(StatusbarWindowTarget target, long generation, Layout? previous, string? previousTitle,
    CancellationToken token)
  {
    bool acquired = false;
    Observation result = default;
    var started = Environment.TickCount64;
    try
    {
      token.ThrowIfCancellationRequested();
      acquired = Provider.Wait(0);
      if (!acquired) return;
      if (_lastHandle != target.Handle || _lastPid != target.ProcessId)
      {
        _composer = null;
        _lastHandle = target.Handle;
        _lastPid = target.ProcessId;
      }
      // Opening the manager over a known conversation must not keep querying
      // Chromium's provider through the covering window. Recheck after queuing.
      if (NativeWallpaperWindows.GetForegroundWindow() != target.Handle &&
          !(previous == null ? StatusbarForeground.HasExposedContent(target)
                             : StatusbarForeground.CanPresent(target, previous.ProbeArea))) return;
      result = Measure(target, previous, previousTitle, token);
    }
    catch (Exception ex) when (ex is OperationCanceledException || AutomationUnavailable(ex)) { }
    finally
    {
      if (acquired) Provider.Release();
      lock (_sync)
      {
        _busy = false;
        if (!_disposed && generation == _generation && acquired)
        {
          if (result.State == RowState.Departed || Environment.TickCount64 - started < Attachment.EvidenceLifetimeMs)
            _attachment.Observe(result, started);
          _misses = _attachment.Row == null ? Math.Min(_misses + 1, 2) : 0;
        }
      }
    }
  }

  private Observation Measure(StatusbarWindowTarget target, Layout? previous, string? previousTitle, CancellationToken token)
  {
    var composer = _composer;
    Layout? row = null;
    bool definitive = false;
    if (composer != null)
    {
      try { row = ReadRow(composer, target, previous, token, out definitive); }
      catch (Exception ex) when (ElementDetached(ex)) { _composer = composer = null; definitive = true; }
    }
    if (row == null)
    {
      var candidate = LocateComposer(target, token, out bool inspectedPage);
      if (candidate == null)
      {
        if (inspectedPage || definitive) { _composer = null; return new(RowState.Departed); }
        return default;
      }
      composer = candidate;
      row = ReadRow(composer, target, previous, token, out definitive);
      if (row == null)
      {
        _composer = composer;
        if (definitive) return new(RowState.Departed);
        if (previous != null)
        {
          var page = StatusbarVisibleConversation.InspectHeader(composer);
          if (page.NoConversation || (page.Untitled && previousTitle != null) || (page.Title != null && page.Title != previousTitle) ||
              previous.Controls is { } prior && !SameElement(prior.Composer, composer)) return new(RowState.Departed);
        }
        return default;
      }
    }
    _composer = composer;
    var controls = row.Controls!;
    var surface = InspectInputSurface(controls, target, token);
    if (surface != InputSurface.Chat)
      return surface == InputSurface.Blocked ? new(RowState.Departed) : default;
    bool sameEditor = previous?.Controls is { } old &&
      SameElement(old.Composer, controls.Composer) && SameElement(old.Editor, controls.Editor);
    bool continuing = previous != null && CanFollowMeasuredRow(previous, row, sameEditor &&
      SameElement(previous.Controls!.Left, controls.Left));

    StatusbarVisibleConversation.HeaderReading header = default;
    try { header = StatusbarVisibleConversation.InspectHeader(controls.Composer); }
    catch (Exception ex) when (AutomationUnavailable(ex)) { }
    if (header.NoConversation) return new(RowState.Departed);
    // A transient miss may keep the layout for its normal grace period. Never
    // refresh its lifetime or bind a different thread using an inherited title.
    if (!header.Untitled && header.Title == null && sameEditor && previousTitle != null) return default;
    var title = header.Untitled ? null : header.Title;
    if (row.RequiresConversation && !IsNamedConversation(title)) return new(RowState.Departed);

    bool menu;
    try { menu = row.MenuOpen || HasComposerMenu(target, row); }
    catch (Exception ex) when (AutomationUnavailable(ex))
    {
      // A late popup-provider error cannot preserve the previous chat's readings after navigation.
      return title != previousTitle ? new(RowState.Departed) : default;
    }
    if (continuing) return new(menu ? RowState.Menu : RowState.Verified, row, title, !sameEditor);
    if (menu || !StatusbarForeground.CanPresent(target, row.ProbeArea) ||
        !VerifiedAtPoint(controls.Left, row.Anchor) ||
        (row.RequiresConversation && (!VerifiedAtPoint(controls.Right, row.Model) ||
          controls.Trailing == null || !VerifiedAtPoint(controls.Trailing, row.Trailing))))
      return new(RowState.Departed);
    return new(RowState.Verified, row, title, previous != null && !sameEditor);

    bool VerifiedAtPoint(AutomationElement button, Rectangle rect) =>
      PointVerdict(button, rect, target.Handle, token, controls.Composer) == PermissionHit.Confirmed;
  }

  private static bool SameElement(AutomationElement first, AutomationElement second)
  {
    try { return ReferenceEquals(first, second) || Automation.Compare(first, second); }
    catch (Exception ex) when (ElementDetached(ex)) { return false; }
  }

  internal static bool SameToolbar(Layout previous, Layout observed) => previous.Slot == observed.Slot &&
    previous.Anchor == observed.Anchor && previous.RightControl == observed.RightControl &&
    previous.RequiresConversation == observed.RequiresConversation;

  // The A11y tree has freshly measured all real controls and excluded intervening commands.
  // Moving the model or swapping Voice for Send can change the far boundary without
  // moving the left anchor. A genuine reflow can also move the very same editor and action.
  internal static bool CanFollowMeasuredRow(Layout previous, Layout observed, bool sameEditorAndAction) =>
    previous.RequiresConversation == observed.RequiresConversation && (sameEditorAndAction ||
      (previous.Anchor == observed.Anchor && previous.Slot.Location == observed.Slot.Location &&
        previous.Slot.Height == observed.Slot.Height));

  private static bool HasComposerMenu(StatusbarWindowTarget target, Layout row)
  {
    // Chromium menus can share the app's render HWND. Only a real semantic popup
    // on the official surface can suspend the strip. An IME or another application
    // is already above our non-activating strip and must never be inspected.
    if (NativeWallpaperWindows.GetForegroundWindow() != target.Handle) return false;
    var point = new Point(row.Anchor.Left + row.Anchor.Width / 2, row.Anchor.Top + row.Anchor.Height / 2);
    if (GetAncestor(WindowFromPoint(point), 2) != target.Handle) return false;
    var popup = AutomationElement.FromPoint(new UiPoint(point.X, point.Y));
    var walker = TreeWalker.RawViewWalker;
    for (int i = 0; popup != null && i < 5; i++, popup = walker.GetParent(popup))
    {
      var type = popup.Current.ControlType;
      if (type == ControlType.Menu || type == ControlType.MenuItem) return true;
      if (type == ControlType.Window || type == ControlType.Document || IsComposer(popup.Current.ClassName)) break;
    }
    return false;
  }

  private static bool AutomationUnavailable(Exception ex) => ex is ElementNotAvailableException or
    ElementNotEnabledException or COMException or InvalidComObjectException or InvalidOperationException or
    ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception or TimeoutException or
    UnauthorizedAccessException or System.Security.SecurityException;

  internal static bool ElementDetached(Exception error) => error is ElementNotAvailableException ||
    error is COMException { HResult: unchecked((int)0x80040201) }; // UIA_E_ELEMENTNOTAVAILABLE

  private static CacheRequest Properties(TreeScope scope)
  {
    var request = new CacheRequest { TreeScope = scope, TreeFilter = Automation.RawViewCondition };
    request.Add(AutomationElement.ControlTypeProperty);
    request.Add(AutomationElement.BoundingRectangleProperty);
    request.Add(AutomationElement.ClassNameProperty);
    request.Add(AutomationElement.IsOffscreenProperty);
    request.Add(AutomationElement.IsEnabledProperty);
    return request;
  }

  private static bool IsComposer(string name) =>
    name.Contains("ComposerLayoutBody", StringComparison.OrdinalIgnoreCase) ||
    name.Contains("ComposerLayoutRoot", StringComparison.OrdinalIgnoreCase);

  private static AutomationElement? LocateComposer(StatusbarWindowTarget target, CancellationToken token, out bool inspectedPage)
  {
    inspectedPage = false;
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
    bool sawPage = false;
    var located = SearchContainers(root, target.Bounds, single, 0, ref remaining, ref sawPage, token);
    inspectedPage = sawPage && remaining > 0;
    return located;
  }

  private static AutomationElement? SearchContainers(AutomationElement parent, Rectangle client, CacheRequest request,
      int depth, ref int remaining, ref bool sawPage, CancellationToken token)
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
      if (!data.IsOffscreen && rect.IntersectsWith(client) && css.Contains("app-shell-main-content", StringComparison.Ordinal))
        sawPage = true;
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
            if (IsComposer(childCss) && !tail.Cached.IsOffscreen && ToRect(tail.Cached.BoundingRectangle).IntersectsWith(client)) return tail;
            if (!childCss.StartsWith("footer-", StringComparison.OrdinalIgnoreCase) &&
                !childCss.Contains("--thread-composer-bottom-inset", StringComparison.Ordinal)) continue;
            var nested = SearchContainers(tail, client, request, depth + 1, ref remaining, ref sawPage, token);
            if (nested != null) return nested;
          }
        }
        else
        {
          var nested = SearchContainers(node, client, request, depth + 1, ref remaining, ref sawPage, token);
          if (nested != null) return nested;
        }
      }
      node = walker.GetPreviousSibling(node, request);
    }
    return null;
  }

  private static Layout? ReadRow(AutomationElement composer, StatusbarWindowTarget target, Layout? previous,
    CancellationToken token, out bool definitive)
  {
    definitive = false;
    var cache = Properties(TreeScope.Element | TreeScope.Children);
    var container = composer.GetUpdatedCache(cache);
    var body = ToRect(container.Cached.BoundingRectangle);
    if (!IsComposer(container.Cached.ClassName) || container.Cached.IsOffscreen || !container.Cached.IsEnabled || !body.IntersectsWith(target.Bounds))
    {
      definitive = true;
      return null;
    }
    if (container.CachedChildren.Count > 40) return null;
    var observed = new List<(AutomationElement Element, ControlType Type, Rectangle Bounds)>();
    var editor = Rectangle.Empty;
    AutomationElement? editorElement = null;
    bool otherEditor = false;
    bool blockedEditor = false;
    int visited = 0;
    if (!Collect(container, 0)) { definitive = blockedEditor; return null; }
    if (editor.IsEmpty || editorElement == null)
    {
      // A partial accessibility frame can expose the toolbar before its editor.
      // A replacement input or a detached/offscreen original is actual evidence.
      definitive = otherEditor || (previous?.Controls is { } earlier && LostEditor(earlier.Editor));
      return null;
    }
    // Read only action labels in the composer's bottom row. The editor, transcript,
    // model menu contents and text entered by the user are never queried.
    var controls = observed.Where(o => (o.Type == ControlType.Button || o.Type == ControlType.ComboBox) &&
      o.Bounds.Top >= editor.Bottom - 3).Select(o => (o.Element, Button: new ToolbarButton(o.Bounds, ActionOf(o.Element.Current.Name)))).ToArray();
    var layout = IdentifyLayout(target.Bounds, editor, body, controls.Select(o => o.Button).ToArray(),
      observed.Select(o => o.Bounds), target.Dpi);
    if (layout == null)
    {
      // An occupied or clipped gap is affirmative evidence once actual row controls are present.
      // A renderer temporarily answering with only an editor has supplied no layout evidence.
      definitive = ConfirmsLostSpace(previous, editor, controls.Select(c => c.Button).ToArray(), observed.Select(c => c.Bounds));
      return null;
    }
    AutomationElement? At(Rectangle at)
    {
      var matches = controls.Where(c => c.Button.Bounds == at).ToArray();
      return matches.Length == 1 ? matches[0].Element : null;
    }
    var left = At(layout.Anchor);
    var right = At(layout.RightControl);
    if (left == null || right == null) return null;
    var trailing = layout.RequiresConversation ? At(layout.Trailing) : null;
    if (layout.RequiresConversation && trailing == null) return null;
    return layout with { Controls = new(composer, editorElement, left, right, trailing),
      MenuOpen = controls.Any(c => Expanded(c.Element)) };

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
        if (IsRequestCard(data.ClassName) || type == ControlType.RadioButton || type == ControlType.CheckBox)
        { blockedEditor = true; return false; }
        if ((type == ControlType.Edit || type == ControlType.Document || type == ControlType.Group || type == ControlType.Pane) &&
            data.ClassName.Contains("ProseMirror", StringComparison.Ordinal))
        {
          if (!data.IsEnabled || ReadOnlyEditor(child)) { blockedEditor = true; return false; }
          if (editorElement != null) return false;
          editorElement = child;
          editor = bounds;
          continue;
        }
        if (type == ControlType.Edit || type == ControlType.Document) { otherEditor = true; continue; }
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

  private static bool LostEditor(AutomationElement editor)
  {
    try { return editor.Current.IsOffscreen || !editor.Current.IsEnabled || ToRect(editor.Current.BoundingRectangle).IsEmpty; }
    catch (Exception ex) when (ElementDetached(ex)) { return true; }
  }

  internal static bool ConfirmsLostSpace(Layout? previous, Rectangle editor, ToolbarButton[] controls, IEnumerable<Rectangle> occupied)
  {
    if (previous != null)
    {
      var expected = previous.RequiresConversation ? ToolbarAction.Add : ToolbarAction.Permission;
      if (editor.Bottom > previous.Anchor.Top + 3 || controls.Any(c => c.Action == expected && c.Bounds != previous.Anchor) ||
          occupied.Any(bounds => bounds.Left >= previous.Anchor.Right && bounds.IntersectsWith(previous.ProbeArea))) return true;
    }
    foreach (var permission in controls.Where(c => c.Action == ToolbarAction.Permission))
    {
      if (controls.Any(c => c.Bounds.Left >= permission.Bounds.Right && c.Bounds.Bottom > permission.Bounds.Top &&
          c.Bounds.Top < permission.Bounds.Bottom)) return true;
    }
    return controls.Any(c => c.Action == ToolbarAction.Add) && controls.Any(c => c.Action == ToolbarAction.Model) &&
      controls.Any(c => c.Action == ToolbarAction.VoiceOrSubmit);
  }

  internal enum PermissionHit { Confirmed, Composer, Container, Other }

  private static bool Expanded(AutomationElement button) => button.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var pattern) &&
    ((ExpandCollapsePattern)pattern).Current.ExpandCollapseState is ExpandCollapseState.Expanded or ExpandCollapseState.PartiallyExpanded;

  private static PermissionHit PointVerdict(AutomationElement button, Rectangle rect, IntPtr hwnd, CancellationToken token,
    AutomationElement? composer = null)
  {
    var point = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
    var foreground = NativeWallpaperWindows.GetForegroundWindow();
    if (foreground == IntPtr.Zero) return PermissionHit.Other;
    return CheckPoint(
      () => NativeWallpaperWindows.GetForegroundWindow() == foreground && GetAncestor(WindowFromPoint(point), 2) == hwnd,
      () => HitAtButton(point, rect, button, composer), token,
      static cancellation => cancellation.WaitHandle.WaitOne(40));
  }

  private static PermissionHit HitAtButton(Point point, Rectangle button, AutomationElement expected, AutomationElement? composer)
  {
    var hit = AutomationElement.FromPoint(new UiPoint(point.X, point.Y));
    if (hit == null) return PermissionHit.Container;
    var current = hit.Current;
    var type = current.ControlType;
    var actual = ToRect(current.BoundingRectangle);
    if (!actual.Contains(point) && current.ProcessId == expected.Current.ProcessId) return PermissionHit.Container;
    if (type == ControlType.Group || type == ControlType.Document || type == ControlType.Pane)
    {
      if (actual.Contains(button) && actual.Width >= button.Width * 2 && actual.Height >= button.Height * 1.5)
      {
        if (composer != null && IsComposerSurface(hit, actual, composer)) return PermissionHit.Composer;
        return PermissionHit.Container;
      }
    }
    var walker = TreeWalker.RawViewWalker;
    for (int i = 0; hit != null && i < 6; i++, hit = walker.GetParent(hit))
    {
      if (Automation.Compare(hit, expected)) return PermissionHit.Confirmed;
      if (composer == null) continue;
      var info = hit.Current;
      if ((info.ControlType != ControlType.Button && info.ControlType != ControlType.ComboBox) ||
          ToRect(info.BoundingRectangle) != button || info.IsOffscreen || info.ProcessId != expected.Current.ProcessId) continue;
      // A keystroke can replace the button between the row measurement and the point
      // query. Accept its successor only inside that same verified composer.
      var parent = walker.GetParent(hit);
      for (int depth = 0; parent != null && depth < 9; depth++, parent = walker.GetParent(parent))
      {
        if (!Automation.Compare(parent, composer)) continue;
        var expectedAction = ActionOf(expected.Current.Name);
        return expectedAction != ToolbarAction.Other && expectedAction == ActionOf(info.Name)
          ? PermissionHit.Confirmed : PermissionHit.Other;
      }
    }
    return PermissionHit.Other;
  }

  // Chromium exposes a few nested, coextensive groups around the composer. A point
  // on that very branch is more informative than one on the entire app's document.
  private static bool IsComposerSurface(AutomationElement hit, Rectangle bounds, AutomationElement composer)
  {
    if (Automation.Compare(hit, composer)) return true;
    if (bounds != ToRect(composer.Current.BoundingRectangle)) return false;
    bool AncestorWithinSurface(AutomationElement child, AutomationElement expected)
    {
      var walker = TreeWalker.RawViewWalker;
      for (int depth = 0; depth < 4; depth++)
      {
        var parent = walker.GetParent(child);
        if (parent == null || ToRect(parent.Current.BoundingRectangle) != bounds) return false;
        if (Automation.Compare(parent, expected)) return true;
        child = parent;
      }
      return false;
    }
    return AncestorWithinSurface(hit, composer) || AncestorWithinSurface(composer, hit);
  }

  internal static bool ConfirmPermissionHit(Func<bool> ownsForegroundPoint, Func<PermissionHit> hitTest,
      CancellationToken token, Action<CancellationToken> waitForRenderer) =>
    CheckPoint(ownsForegroundPoint, hitTest, token, waitForRenderer) == PermissionHit.Confirmed;

  private static PermissionHit CheckPoint(Func<bool> ownsForegroundPoint, Func<PermissionHit> hitTest,
      CancellationToken token, Action<CancellationToken> waitForRenderer)
  {
    // Chromium can answer a new point synchronously with its document root while its
    // renderer resolves the actual child. Retry the *same* point only for that coarse
    // answer. An unrelated control, a window switch, or a persistent root cannot qualify.
    bool knownComposer = false;
    for (int attempt = 0; attempt < 4; attempt++)
    {
      token.ThrowIfCancellationRequested();
      if (!ownsForegroundPoint()) return PermissionHit.Other;
      var hit = hitTest();
      token.ThrowIfCancellationRequested();
      if (!ownsForegroundPoint()) return PermissionHit.Other;
      if (hit == PermissionHit.Other || hit == PermissionHit.Confirmed) return hit;
      knownComposer |= hit == PermissionHit.Composer;
      if (attempt == 3) return knownComposer ? PermissionHit.Composer : PermissionHit.Container;
      waitForRenderer(token);
    }
    return PermissionHit.Other;
  }

  internal static bool IsPermissionLabel(string? name)
  {
    if (string.IsNullOrWhiteSpace(name) || name.Length > 150) return false;
    return PermissionLabels.Any(label => name.Contains(label, StringComparison.OrdinalIgnoreCase));
  }

  internal static ToolbarAction ActionOf(string? name)
  {
    if (IsPermissionLabel(name)) return ToolbarAction.Permission;
    return name?.Trim().ToLowerInvariant() switch
    {
      "添加文件等内容" or "新增檔案等內容" or "新增檔案和其他內容" or "add files and more" or "add files and tools" => ToolbarAction.Add,
      "选择 chatgpt 模型" or "選擇 chatgpt 模型" or "select chatgpt model" or "choose chatgpt model" or
        "select a model" or "select model" => ToolbarAction.Model,
      "听写" or "聽寫" or "发送" or "發送" or "傳送" or "发送消息" or "停止" or "停止生成" or "停止回复" or "停止回覆" or
        "dictate" or "dictation" or "send" or "send message" or "stop" or "stop response" or "stop generating" => ToolbarAction.VoiceOrSubmit,
      _ => ToolbarAction.Other
    };
  }

  internal static bool IsNamedConversation(string? title)
  {
    if (string.IsNullOrWhiteSpace(title) || title.Length > 256) return false;
    return title.Trim().ToLowerInvariant() is not ("新对话" or "新對話" or "新聊天" or "新建对话" or "新建對話" or
      "new conversation" or "new chat" or "new thread" or "设置" or "設定" or "settings");
  }

  internal static Layout? IdentifyLayout(Rectangle client, Rectangle editor, Rectangle body, IReadOnlyList<ToolbarButton> controls,
    IEnumerable<Rectangle> occupied, uint dpi)
  {
    var permissions = controls.Where(c => c.Action == ToolbarAction.Permission).ToArray();
    if (permissions.Length != 0)
    {
      var anchor = permissions[0].Bounds;
      var right = controls.Where(c => c.Bounds.Left >= anchor.Right && c.Bounds.Bottom > anchor.Top && c.Bounds.Top < anchor.Bottom)
        .OrderBy(c => c.Bounds.Left).FirstOrDefault();
      if (permissions.Length != 1 || anchor.Left > body.Left + 0.65 * body.Width || right.Bounds.IsEmpty) return null;
      var space = AvailableSpace(client, editor, body, anchor, occupied, dpi);
      return space.HasValue ? new Layout(space.Value, anchor, PermissionRight: right.Bounds) : null;
    }

    var add = controls.Where(c => c.Action == ToolbarAction.Add).ToArray();
    var models = controls.Where(c => c.Action == ToolbarAction.Model).ToArray();
    if (add.Length != 1 || models.Length != 1) return null;
    var left = add[0].Bounds;
    var model = models[0].Bounds;
    double scale = Math.Max(dpi, 96u) / 96d;
    bool SameRow(Rectangle other) => body.Contains(other) && client.Contains(other) &&
      other.Height >= 16 * scale && other.Height <= 60 * scale &&
      Math.Abs((other.Top + other.Height / 2) - (left.Top + left.Height / 2)) <= Math.Ceiling(3 * scale);
    if (model.Left <= left.Right || !SameRow(model)) return null;
    var trailing = controls.FirstOrDefault(c => c.Action == ToolbarAction.VoiceOrSubmit &&
      c.Bounds.Left >= model.Right && SameRow(c.Bounds));
    if (trailing.Bounds.IsEmpty) return null;
    var slot = AvailableSpace(client, editor, body, left, occupied, dpi);
    return slot.HasValue && slot.Value.Right <= model.Left ? new Layout(slot.Value, left, model, trailing.Bounds) : null;
  }

  internal static Rectangle? AvailableSpace(Rectangle client, Rectangle editor, Rectangle body, Rectangle anchor,
      IEnumerable<Rectangle> occupied, uint dpi)
  {
    double scale = Math.Max(96u, dpi) / 96d;
    int gap = (int)Math.Ceiling(6 * scale);
    if (anchor.Width <= 0 || anchor.Height < 16 * scale || anchor.Height > 60 * scale ||
        !client.Contains(anchor) || !body.Contains(anchor) || editor.Width <= 0 ||
        anchor.Top < editor.Bottom - Math.Ceiling(3 * scale)) return null;
    int left = anchor.Right + gap;
    int right = Math.Min(client.Right, body.Right) - gap;
    bool hasRightControl = false;
    foreach (var other in occupied)
    {
      if (other.Right <= anchor.Right || other.Bottom <= anchor.Top || other.Top >= anchor.Bottom) continue;
      right = Math.Min(right, other.Left - gap);
      hasRightControl = true;
    }
    if (!hasRightControl || right - left < 32 * scale) return null;
    return Rectangle.FromLTRB(left, anchor.Top, right, anchor.Bottom);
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
