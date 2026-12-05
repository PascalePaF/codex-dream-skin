using System.Windows.Automation;
using UiPoint = System.Windows.Point;

namespace CodexDreamSkin.Manager;

internal sealed partial class StatusbarComposerLocator
{
  private enum InputSurface { Unknown, Chat, Blocked }

  internal static bool IsRequestCard(string? classes) => classes?.Contains("@container/request-card", StringComparison.Ordinal) == true &&
    classes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("@container/request-card", StringComparer.Ordinal);

  private static bool ReadOnlyEditor(AutomationElement editor) =>
    editor.GetCurrentPropertyValue(ValuePattern.IsReadOnlyProperty, true) is true;

  // The question can replace the editor, cover it, or sit next to it in the same footer.
  // Inspect only structural properties. A draft or an answered question in the transcript
  // must never serve as a signal about the current input surface.
  private static InputSurface InspectInputSurface(RowControls row, StatusbarWindowTarget target, CancellationToken token)
  {
    var single = SurfaceProperties(TreeScope.Element);
    var walker = TreeWalker.RawViewWalker;
    var scope = row.Composer;
    var ancestor = row.Composer.GetUpdatedCache(single);
    var composerBounds = ToRect(ancestor.Cached.BoundingRectangle);
    bool namedDock = false;
    for (int depth = 0; ancestor != null && depth < 24; depth++, ancestor = walker.GetParent(ancestor, single))
    {
      token.ThrowIfCancellationRequested();
      var node = ancestor.Cached;
      var classes = node.ClassName;
      if (IsRequestCard(classes) || IsDialog(ancestor)) return InputSurface.Blocked;
      if (node.ControlType == ControlType.Document || IsPageBoundary(classes)) break;
      var bounds = ToRect(node.BoundingRectangle);
      if (classes.StartsWith("footer-", StringComparison.Ordinal) || classes.Contains("--thread-composer-bottom-inset", StringComparison.Ordinal)
          || classes.Contains("ComposerRegion-", StringComparison.Ordinal))
      { scope = ancestor; namedDock = true; }
      else if (!namedDock && depth > 0 && bounds.Contains(composerBounds) &&
          bounds.Height > composerBounds.Height && bounds.Height < target.Bounds.Height * .8)
        scope = ancestor;
      if (classes.StartsWith("footer-", StringComparison.Ordinal)) break;
    }
    var footprint = ToRect(row.Editor.Current.BoundingRectangle);
    if (footprint.IsEmpty || !target.Bounds.IntersectsWith(footprint)) return InputSurface.Blocked;
    var dock = InspectDock(scope, target.Bounds, token);
    if (dock != InputSurface.Chat) return dock;
    if (NativeWallpaperWindows.GetForegroundWindow() == target.Handle && FocusInModal(row, single, token))
      return InputSurface.Blocked;

    // A same-window modal can be outside the footer in the accessibility tree. Confirm it
    // at the editor itself. A coarse Chromium hit or a separate IME window is inconclusive
    // about occlusion and does not contradict the verified attached editor.
    // Our nonactivating details popup may cover the centre. Try the exposed flanks before
    // treating a completely covered edit area as indeterminate; never inspect a foreign window.
    bool ownPopup = false;
    foreach (int quarter in new[] { 2, 3, 1 })
    {
      var point = new Point(footprint.Left + footprint.Width * quarter / 4, footprint.Top + footprint.Height / 2);
      var window = GetAncestor(WindowFromPoint(point), 2);
      if (window != target.Handle)
      {
        ownPopup |= StatusbarForeground.IsOurOverlay(window, target.Handle);
        continue;
      }
      var hit = EditorAtPoint(row, point, single, token);
      if (hit != InputSurface.Unknown) return hit;
    }
    return ownPopup && HasCoverBehindDetails(scope, footprint, single, token) ? InputSurface.Blocked : InputSurface.Chat;
  }

  // On a narrow window our own details can cover every probe. An official action
  // mounted after the chat may then cover the whole editor underneath the details.
  // Walk structural siblings towards the document without entering the transcript.
  private static bool HasCoverBehindDetails(AutomationElement dock, Rectangle editor, CacheRequest cache, CancellationToken token)
  {
    var walker = TreeWalker.RawViewWalker;
    var branch = dock.GetUpdatedCache(cache);
    int budget = 64;
    for (int depth = 0; branch != null && depth < 32 && branch.Cached.ControlType != ControlType.Document;
        depth++, branch = walker.GetParent(branch, cache))
    {
      token.ThrowIfCancellationRequested();
      for (var next = walker.GetNextSibling(branch, cache); next != null; next = walker.GetNextSibling(next, cache))
      {
        if (--budget < 0) return false;
        var node = next.Cached;
        if (node.IsOffscreen || !ToRect(node.BoundingRectangle).Contains(editor)) continue;
        if (IsDialog(next) || IsRequestCard(node.ClassName) || node.ControlType == ControlType.Button ||
            node.ControlType == ControlType.Edit || node.ControlType == ControlType.Menu) return true;
      }
    }
    return false;
  }

  private static InputSurface EditorAtPoint(RowControls row, Point point, CacheRequest single, CancellationToken token)
  {
    var walker = TreeWalker.RawViewWalker;
    AutomationElement? hit;
    using (single.Activate()) hit = AutomationElement.FromPoint(new UiPoint(point.X, point.Y));
    bool interactive = false;
    for (int depth = 0; hit != null && depth < 18; depth++, hit = walker.GetParent(hit, single))
    {
      token.ThrowIfCancellationRequested();
      if (SameElement(hit, row.Editor)) return InputSurface.Chat;
      var info = hit.Cached;
      if (IsDialog(hit) || IsRequestCard(info.ClassName) || info.ControlType == ControlType.RadioButton ||
          info.ControlType == ControlType.CheckBox) return InputSurface.Blocked;
      if (SameElement(hit, row.Composer) || info.ControlType == ControlType.Document) break;
      interactive |= info.ControlType == ControlType.Edit || info.ControlType == ControlType.Button ||
        info.ControlType == ControlType.ListItem || info.ControlType == ControlType.MenuItem;
    }
    return interactive ? InputSurface.Blocked : InputSurface.Unknown;
  }

  private static bool FocusInModal(RowControls row, CacheRequest cache, CancellationToken token)
  {
    AutomationElement? focused;
    using (cache.Activate()) focused = AutomationElement.FocusedElement;
    if (focused == null || focused.Current.ProcessId != row.Editor.Current.ProcessId) return false;
    var walker = TreeWalker.RawViewWalker;
    for (int depth = 0; focused != null && depth < 25; depth++, focused = walker.GetParent(focused, cache))
    {
      token.ThrowIfCancellationRequested();
      if (IsDialog(focused)) return true;
      if (SameElement(focused, row.Editor) || SameElement(focused, row.Composer) ||
          focused.Cached.ControlType == ControlType.Document) break;
    }
    return false;
  }

  private static CacheRequest SurfaceProperties(TreeScope scope)
  {
    var cache = Properties(scope);
    cache.Add(AutomationElement.IsDialogProperty);
    return cache;
  }

  private static bool IsDialog(AutomationElement element) =>
    element.GetCachedPropertyValue(AutomationElement.IsDialogProperty, true) is true;

  private static bool IsPageBoundary(string classes) =>
    classes.Contains("thread-scroll-container", StringComparison.Ordinal) ||
    classes.Contains("app-shell-main-content", StringComparison.Ordinal);

  private static InputSurface InspectDock(AutomationElement scope, Rectangle viewport, CancellationToken token)
  {
    var cache = SurfaceProperties(TreeScope.Element | TreeScope.Children);
    var pending = new Queue<AutomationElement>();
    pending.Enqueue(scope);
    int visited = 0;
    while (pending.TryDequeue(out var parent))
    {
      token.ThrowIfCancellationRequested();
      foreach (AutomationElement child in parent.GetUpdatedCache(cache).CachedChildren)
      {
        // An unknown future layout must not authorize stale coordinates or an unbounded walk.
        if (++visited > 160) return InputSurface.Unknown;
        var node = child.Cached;
        var bounds = ToRect(node.BoundingRectangle);
        if (node.IsOffscreen || (!bounds.IsEmpty && !bounds.IntersectsWith(viewport))) continue;
        var type = node.ControlType;
        var classes = node.ClassName;
        if (IsRequestCard(classes) || IsDialog(child) || type == ControlType.RadioButton || type == ControlType.CheckBox)
          return InputSurface.Blocked;
        if (type != ControlType.Group && type != ControlType.Pane && type != ControlType.Custom) continue;
        if (classes.Contains("ProseMirror", StringComparison.Ordinal) || IsPageBoundary(classes) ||
            classes.Contains("markdown", StringComparison.OrdinalIgnoreCase)) continue;
        pending.Enqueue(child);
      }
    }
    return InputSurface.Chat;
  }
}
