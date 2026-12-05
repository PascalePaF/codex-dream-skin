using Automation = System.Windows.Automation;
using CodexStatusbar;
using System.Runtime.CompilerServices;

namespace CodexDreamSkin.Manager;

/// <summary>Looks only at the conversation title in the desktop window's own toolbar.</summary>
internal sealed class StatusbarVisibleConversation
{
  private sealed class HeaderElement { internal Automation.AutomationElement? Text; internal long Expires; }
  private static readonly ConditionalWeakTable<Automation.AutomationElement, HeaderElement> Headers = new();
  private readonly string _database;
  private string? _header, _id;
  private long _validUntil;
  private (string Id, string Title)? _checkedRoute;
  private long _checkUntil;
  private bool _matches;

  internal StatusbarVisibleConversation(string database) => _database = database;

  internal bool Matches(string? id, string? header)
  {
    if (!Guid.TryParseExact(id, "D", out _) || string.IsNullOrWhiteSpace(header) || header.Length > 256) return false;
    var route = (id!, header);
    var now = Environment.TickCount64;
    if (_checkedRoute != route || now >= _checkUntil)
    {
      _checkedRoute = route;
      _matches = StateDatabase.MatchesTitle(_database, id!, header);
      _checkUntil = now + 4000;
    }
    return _matches;
  }

  internal string? Resolve(string? header)
  {
    if (string.IsNullOrWhiteSpace(header) || header.Length > 256)
    {
      _header = _id = null;
      return null;
    }
    var now = Environment.TickCount64;
    if (header == _header && now < _validUntil) return _id;
    _header = header;
    _id = StateDatabase.TryReadUniqueTitle(_database, header);
    _validUntil = now + (_id == null ? 4000 : 12000);
    return _id;
  }

  internal static string? ReadHeader(Automation.AutomationElement composer)
  {
    // UIA can change the node or its name when the user switches chats. Cache the node, never its text.
    var entry = Headers.GetValue(composer, static _ => new HeaderElement());
    var now = Environment.TickCount64;
    if (entry.Text != null && now < entry.Expires)
    {
      try
      {
        var name = NameOf(entry.Text);
        if (name != null) return name;
      }
      catch (Automation.ElementNotAvailableException) { }
    }
    entry.Text = LocateTitle(composer);
    entry.Expires = now + 8000;
    return entry.Text == null ? null : NameOf(entry.Text);
  }

  private static string? NameOf(Automation.AutomationElement text)
  {
    var current = text.Current;
    if (current.IsOffscreen) return null;
    var name = current.Name;
    return string.IsNullOrWhiteSpace(name) || name.Length > 256 ? null : name;
  }

  private static Automation.AutomationElement? LocateTitle(Automation.AutomationElement composer)
  {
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
          return ReadTitleBranch(branch, walker);
      }
      if (ancestor.Current.ControlType == Automation.ControlType.Document) break;
    }
    return null;
  }

  private static Automation.AutomationElement? ReadTitleBranch(Automation.AutomationElement header, Automation.TreeWalker walker)
  {
    var pending = new Queue<(Automation.AutomationElement Element, int Depth, bool InToolbar)>();
    pending.Enqueue((header, 0, false));
    Automation.AutomationElement? title = null;
    for (int visited = 0; pending.Count > 0 && visited < 48; visited++)
    {
      var (element, depth, inToolbar) = pending.Dequeue();
      var current = element.Current;
      var css = current.ClassName ?? "";
      bool inTitleToolbar = inToolbar || IsTitleToolbar(current.ControlType, css);
      if (inTitleToolbar && css.Split(' ', StringSplitOptions.RemoveEmptyEntries)
          .Contains("text-conversation-title", StringComparer.Ordinal))
      {
        var text = walker.GetFirstChild(element);
        if (text?.Current.ControlType != Automation.ControlType.Text || text.Current.IsOffscreen ||
            walker.GetNextSibling(text) != null || title != null) return null;
        title = text;
        continue;
      }
      if (depth >= 7 || (current.ControlType != Automation.ControlType.ToolBar &&
          current.ControlType != Automation.ControlType.Group)) continue;
      var child = walker.GetFirstChild(element);
      for (int i = 0; child != null && i < 12; i++, child = walker.GetNextSibling(child))
      {
        var type = child.Current.ControlType;
        if (type == Automation.ControlType.Group || type == Automation.ControlType.ToolBar)
          pending.Enqueue((child, depth + 1, inTitleToolbar));
      }
    }
    return pending.Count == 0 ? title : null;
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
