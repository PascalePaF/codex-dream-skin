using CodexStatusbar;

namespace CodexDreamSkin.Manager;

// Survives respawning the reader when a menu or a different window hides the composer.
// Only the source worker touches this object. Do not persist private identifiers.
internal sealed class StatusbarWindowEvidence
{
  private readonly Func<StatusbarWindowTarget, bool> _only;
  private (IntPtr, uint)? _owner;
  private DesktopRoute? _observed, _blocked;

  internal StatusbarWindowEvidence(Func<StatusbarWindowTarget, bool>? only = null) =>
    _only = only ?? StatusbarForeground.IsOnlyClient;

  internal bool Accept(StatusbarWindowTarget target, DesktopRoute? route, bool multiple)
  {
    var owner = (target.Handle, target.ProcessId);
    bool changed = _owner.HasValue && _owner.Value != owner;
    _owner = owner;
    if (changed && _observed.HasValue) _blocked = _observed;
    if (multiple || !_only(target))
    {
      _blocked = route ?? _observed;
      if (route.HasValue) _observed = route;
      return false;
    }
    // Closing B may leave B's last route behind in A. A timeout or a
    // modification of an unrelated setting does not prove A has been selected.
    if (!route.HasValue) return true;
    _observed = route;
    if (_blocked == route) return false;
    _blocked = null;
    return true;
  }
}

internal sealed class StatusbarConversationResolver(string home, string database, StatusbarWindowEvidence windows) : IDisposable
{
  private readonly string _settings = Path.Combine(home, ".codex-global-state.sqlite");
  private readonly StateDatabase.ReadHandle _index = new(), _routes = new();

  internal readonly record struct Selection(StateThreadRecord? Thread, bool Ambiguous = false,
    DesktopRoute? Desktop = null, bool WaitingForIndex = false);

  internal Selection Resolve(string? title, ActiveThreadRouteStatus ipc, StatusbarWindowTarget? window)
  {
    if (string.IsNullOrWhiteSpace(title) || title.Length > 256) return default;
    var desktop = window.HasValue ? StateDatabase.ReadDesktopRoute(_settings, _routes) : null;
    var active = ipc.ActiveWindowCount == 1 ? ipc.ThreadId : null;
    var selected = desktop?.Id ?? active;
    bool conflict = active != null && !string.Equals(active, selected, StringComparison.OrdinalIgnoreCase);
    bool allowed = window == null || windows.Accept(window.Value, desktop, ipc.ActiveWindowCount > 1);

    // A single title match can belong to an older, already indexed window.
    // Never use the legacy lookup to override negative window evidence.
    if (!allowed || conflict || ipc.ActiveWindowCount > 1) return new(null, Ambiguous: true);

    // The indexed lookup works for any number of namesakes. The exact title is
    // a cross-check, never a tiebreaker based on file existence or timestamps.
    if (selected != null &&
        StateDatabase.ReadByIdAndTitle(database, selected, title, _index) is { } direct)
      return new(direct, Desktop: desktop);

    // A fresh or renamed B may not be in the index yet, leaving A as the only
    // matching title. Never let that turn a verified window's B into A. This
    // also applies on the second lookup if a route arrived during the read.
    if (window.HasValue && selected != null)
      return new(null, WaitingForIndex: true);

    // Older clients with no window-specific route can still use a unique
    // visible name. Without a window a broadcast alone can lag behind a rename.
    var candidates = StateDatabase.ReadTitleCandidates(database, title, _index);
    if (candidates.Count == 1 && Guid.TryParseExact(candidates[0].Id, "D", out var id) && id != Guid.Empty)
      return new(candidates[0]);
    return new(null, candidates.Count > 1);
  }

  internal bool StillSelected(Selection selection, string title, ActiveThreadRouteStatus ipc, StatusbarWindowTarget? window)
  {
    var row = selection.Thread!;
    if (selection.Desktop is not { } before)
    {
      var next = Resolve(title, ipc, window);
      return next.Thread?.Id == row.Id && next.Thread.RolloutPath == row.RolloutPath &&
        (window == null || StateDatabase.ReadDesktopRoute(_settings, _routes) == next.Desktop);
    }
    if (window == null || !windows.Accept(window.Value, before, ipc.ActiveWindowCount > 1) ||
        ipc.ActiveWindowCount == 1 && ipc.ThreadId != null && !string.Equals(ipc.ThreadId, row.Id, StringComparison.OrdinalIgnoreCase))
      return false;
    return StateDatabase.ReadDesktopRoute(_settings, _routes) == before &&
      StateDatabase.ReadByIdAndTitle(database, row.Id, title, _index) is { } after &&
      after.RolloutPath == row.RolloutPath;
  }

  public void Dispose() { _index.Dispose(); _routes.Dispose(); }
}
