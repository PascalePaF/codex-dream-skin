using Automation = System.Windows.Automation;
using CodexStatusbar;
using System.Runtime.CompilerServices;

namespace CodexDreamSkin.Manager;

/// <summary>Looks only at the conversation title in the desktop window's own toolbar.</summary>
internal sealed class StatusbarVisibleConversation
{
  private sealed class HeaderElement { internal Automation.AutomationElement? Element; internal long Expires; }
  internal readonly record struct HeaderReading(string? Title, bool Untitled = false, bool NoConversation = false);
  private static readonly ConditionalWeakTable<Automation.AutomationElement, HeaderElement> Headers = new();
  private readonly string _database;

  internal StatusbarVisibleConversation(string database) => _database = database;

  // Neither a display name nor its uniqueness is stable between two samples. In particular,
  // a rename or archive can invalidate a previous hit without changing the visible header.
  internal bool Matches(string? id, string? header) =>
    Guid.TryParseExact(id, "D", out _) && !string.IsNullOrWhiteSpace(header) && header.Length <= 256 &&
    StateDatabase.MatchesTitle(_database, id!, header);

  internal string? Resolve(string? header) =>
    string.IsNullOrWhiteSpace(header) || header.Length > 256 ? null : StateDatabase.TryReadUniqueTitle(_database, header);

  internal static string? ReadHeader(Automation.AutomationElement composer) => InspectHeader(composer).Title;

  internal static HeaderReading InspectHeader(Automation.AutomationElement composer)
  {
    // UIA can change the node or its name when the user switches chats. Cache the node, never its text.
    var entry = Headers.GetValue(composer, static _ => new HeaderElement());
    var now = Environment.TickCount64;
    if (entry.Element != null && now < entry.Expires)
    {
      try
      {
        var name = NameOf(entry.Element);
        if (name != null) return Classify(name);
      }
      catch (Exception ex) when (StatusbarComposerLocator.ElementDetached(ex)) { }
    }
    entry.Element = LocateTitle(composer, out var emptyTitlebar);
    entry.Expires = now + 8000;
    if (entry.Element == null) return new(null, Untitled: emptyTitlebar);
    var current = NameOf(entry.Element);
    return current == null ? new(null, Untitled: true) : Classify(current);
  }

  internal static HeaderReading Classify(string name) => StatusbarComposerLocator.IsNamedConversation(name) ? new(name) :
    name.Trim().ToLowerInvariant() is "设置" or "設定" or "settings" ? new(null, NoConversation: true) : new(null, Untitled: true);

  private static string? NameOf(Automation.AutomationElement element)
  {
    var current = element.Current;
    if (current.IsOffscreen) return null;
    var type = current.ControlType;
    if (type != Automation.ControlType.Text &&
        (type != Automation.ControlType.Button || !HasTitleClass(current.ClassName))) return null;
    var name = current.Name;
    return string.IsNullOrWhiteSpace(name) || name.Length > 256 ? null : name;
  }

  private static Automation.AutomationElement? LocateTitle(Automation.AutomationElement composer, out bool emptyTitlebar)
  {
    emptyTitlebar = false;
    var walker = Automation.TreeWalker.RawViewWalker;
    bool reachedContent = false;
    var ancestor = composer;
    for (int level = 0; level < 28 && ancestor != null; level++, ancestor = walker.GetParent(ancestor))
    {
      var css = ancestor.Current.ClassName ?? "";
      reachedContent |= css.Contains("app-shell-main-content", StringComparison.Ordinal) ||
                        css.Contains("--thread-floating-content-top-inset", StringComparison.Ordinal);
      if (!reachedContent) continue;
      var branch = walker.GetFirstChild(ancestor);
      for (var sibling = 0; branch != null && sibling < 9; sibling++, branch = walker.GetNextSibling(branch))
      {
        if (branch.Current.ClassName?.Contains("anchor-scope:--titlebar-end-controls", StringComparison.Ordinal) == true)
          return ReadTitleBranch(branch, DesktopTree, out emptyTitlebar);
      }
      if (ancestor.Current.ControlType == Automation.ControlType.Document) break;
    }
    return null;
  }

  // Keep traversal identical for live UI Automation and the recorded toolbar shapes in tests.
  internal sealed record TitleTree<T>(Func<T, Automation.ControlType> Type, Func<T, string> Classes,
      Func<T, bool> Hidden, Func<T, T?> First, Func<T, T?> Next) where T : class;

  private static readonly TitleTree<Automation.AutomationElement> DesktopTree = new(
    e => e.Current.ControlType, e => e.Current.ClassName ?? "", e => e.Current.IsOffscreen,
    e => Automation.TreeWalker.RawViewWalker.GetFirstChild(e), e => Automation.TreeWalker.RawViewWalker.GetNextSibling(e));

  private static bool HasTitleClass(string? css) =>
    css?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("text-conversation-title", StringComparer.Ordinal) == true;

  internal static T? ReadTitleBranch<T>(T header, TitleTree<T> tree, out bool emptyTitlebar) where T : class
  {
    // Ambiguous or incomplete title bars must clear the old conversation, even if the editor is reused.
    emptyTitlebar = true;
    bool populatedTitlebar = false;
    var pending = new Queue<(T Element, int Depth, bool InToolbar)>();
    pending.Enqueue((header, 0, false));
    T? title = null;
    for (int visited = 0; pending.Count > 0 && visited < 48; visited++)
    {
      var (element, depth, inToolbar) = pending.Dequeue();
      var css = tree.Classes(element);
      bool inTitleToolbar = inToolbar || IsTitleToolbar(tree.Type(element), css);
      if (inTitleToolbar && HasTitleClass(css))
      {
        // Older clients wrap the title in a group with one static text child.
        var text = tree.First(element);
        if (text == null || tree.Type(text) != Automation.ControlType.Text || tree.Next(text) != null) return null;
        if (tree.Hidden(text)) continue;
        if (title != null) return null;
        title = text;
        continue;
      }
      if (depth >= 7) continue;
      var child = tree.First(element);
      if (inTitleToolbar && child != null) populatedTitlebar = true;
      for (int i = 0; child != null && i < 12; i++, child = tree.Next(child))
      {
        var type = tree.Type(child);
        if (type == Automation.ControlType.Group || type == Automation.ControlType.ToolBar)
          pending.Enqueue((child, depth + 1, inTitleToolbar));
        // Newer clients expose the title as the button's own accessible name, with no text child.
        // Never read labels from ordinary toolbar actions or search inside their menus.
        else if (inTitleToolbar && type == Automation.ControlType.Button &&
                 HasTitleClass(tree.Classes(child)) && !tree.Hidden(child))
        {
          if (title != null) return null;
          title = child;
        }
      }
      if (child != null) return null;
    }
    if (pending.Count != 0) return null;
    emptyTitlebar = populatedTitlebar && title == null;
    return title;
  }

  internal static bool IsTitleToolbar(Automation.ControlType type, string css)
  {
    if (type == Automation.ControlType.ToolBar) return true;
    if (type != Automation.ControlType.Group) return false;
    // The compact composer exposes the main section of the title bar as a group.
    // Its end inset reserves the space used by the separate window controls.
    var classes = css.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    return classes.Contains("me-[anchor-size(--titlebar-end-controls_inline)]", StringComparer.Ordinal) &&
      classes.Contains("top-[var(--app-shell-page-header-offset,0px)]", StringComparer.Ordinal);
  }
}
