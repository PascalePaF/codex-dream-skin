using System.Text.Json;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

internal static partial class ManagerA17ConversationRouteSelfTest
{
  private const string First = "10000000-1111-4000-8000-000000000001";
  private const string Second = "10000000-1111-4000-8000-000000000002";
  private const string Third = "10000000-1111-4000-8000-000000000003";

  internal static void DesktopRoutes()
  {
    static string Document(string id) =>
      JsonSerializer.Serialize(new { route = "/local/" + id, row = new { sidebarThreadLocationId = "opaque" } });
    Check(DesktopRoute.Parse(Document(First)) == First);
    foreach (var invalid in new[] { null, "", "{", "[]", "{}", "{\"route\":0}", Document(Guid.Empty.ToString()),
      Document(First + "/next"), Document(First + "?id"), Document(First + " "), Document(First.Replace("-", "")),
      Document(First).Replace("/local/", "/cloud/"), "{\"row\":" + Document(Second) + "}",
      "{\"route\":\"/local/" + First + "\",\"route\":\"/local/" + Second + "\"}", Document(First) + new string(' ', 4096) })
      Check(DesktopRoute.Parse(invalid) == null);

    var root = Directory.CreateTempSubdirectory("dreamskin-route-");
    var dir = root.CreateSubdirectory("sessions");
    var state = Path.Combine(root.FullName, "state_5.sqlite");
    var settings = Path.Combine(root.FullName, ".codex-global-state.sqlite");
    IntPtr index = 0, global = 0;
    string Log(string id) => Path.Combine(dir.FullName, $"rollout-demo-{id}.jsonl");
    static string Line(string type, object payload) => JsonSerializer.Serialize(new { type, payload }) + "\n";
    void Write(string path, string id, int speed, int hits, string originator = "Codex Desktop")
    {
      File.WriteAllText(path, Line("session_meta", new { id, source = "vscode", originator, padding = new string(' ', 17000) }) +
        Line("event_msg", new { type = "item_completed", turn_id = "begin", started_at_ms = 1000, completed_at_ms = 2000,
          content_token_count = speed, item = new { type = "AgentMessage", id = "text" } }) +
        Line("event_msg", new { type = "token_count", info = new { last_token_usage = new { input_tokens = 100, cached_input_tokens = hits } } }));
    }
    void Select(string id) => Execute(global, $"UPDATE settings SET value='{Document(id)}' WHERE key='desktop-last-route-v1';");
    try
    {
      Check(sqlite3_open_v2(state, out index, 6, 0) == 0 && sqlite3_open_v2(settings, out global, 6, 0) == 0);
      Execute(index, "PRAGMA journal_mode=WAL; CREATE TABLE threads(id TEXT PRIMARY KEY, archived INT, name TEXT, title TEXT, rollout_path TEXT, tokens_used INT);");
      Execute(global, """
        PRAGMA journal_mode=WAL;
        CREATE TABLE settings(scope TEXT,key TEXT,value TEXT,PRIMARY KEY(scope,key));
        INSERT INTO settings VALUES('electron-owner-atoms:one','desktop-last-route-v1','');
        INSERT INTO settings VALUES('global','desktop-last-route-v1','{}');
        """);
      foreach (var id in new[] { First, Second, Third })
        Execute(index, $"INSERT INTO threads VALUES('{id}',0,'同名','old','{Log(id).Replace("'", "''")}',120);");
      Write(Log(First), First, 11, 90);
      Write(Log(Second), Second, 22, 0, "codex_work_desktop");
      Write(Log(Third), Third, 33, 70);
      var target = new StatusbarWindowTarget(1, new Rectangle(0, 0, 1000, 900), 96, 12);
      bool only = true;
      int checks = 0;
      Action? onVerification = null;
      var evidence = new StatusbarWindowEvidence(window =>
      {
        if (++checks == 2) onVerification?.Invoke();
        return only && window == target;
      });
      var ipc = new CodexIpcActiveThreadMonitor();
      using var src = new CodexStatusbarSource(root.FullName, ipc, evidence);
      StatusbarSample Current()
      {
        checks = 0;
        return src.ReadForHeader("同名", target);
      }
      StatusbarSample Expect(string id, int speed, int hits)
      {
        var reading = Current();
        var d = StatusbarDashboard.From(reading, new());
        Check(reading.ConfirmedThreadId == id && d.SpeedValue == $"{speed} tok/s" && d.CachedInputPercent == hits);
        return reading;
      }
      void Unknown()
      {
        var s = Current();
        Check(s.ConfirmedThreadId == null && s.Reading.History == null && !s.TemporarilyUnavailable);
      }
      Unknown();
      Select(First);
      var first = Expect(First, 11, 90);
      Select(Second);
      var second = Expect(Second, 22, 0);
      Check(CodexStatusbarRuntime.ChangedConversation(first, second));
      Check(!CodexStatusbarRuntime.ChangedConversation(first, first with { }));
      Select(Third);
      Expect(Third, 33, 70);
      Select(First);
      Expect(First, 11, 90);
      // Navigation landing during a read must discard the old observation.
      onVerification = () => Select(Second);
      Unknown();
      onVerification = null;
      Expect(Second, 22, 0);
      only = false;
      Unknown();
      only = true;
      Unknown(); // Last closed window still owns the saved route.
      Select(Third);
      Expect(Third, 33, 70);
      target = target with { Handle = 3, ProcessId = 16 };
      Execute(global, "UPDATE settings SET value='{}';");
      Unknown();
      Select(Third);
      Unknown();
      Select(First);
      Expect(First, 11, 90);
      Execute(global, $"INSERT INTO settings VALUES('electron-owner-atoms:two','desktop-last-route-v1','{Document(Second)}')");
      Unknown();
      Execute(global, "DELETE FROM settings WHERE scope='electron-owner-atoms:two';");
      Execute(global, "UPDATE settings SET value=zeroblob(6000);");
      Unknown();
      Select(First);
      Execute(index, $"UPDATE threads SET archived=1 WHERE id='{First}';");
      Unknown();
      Execute(index, $"UPDATE threads SET archived=0,name='其他' WHERE id='{First}';");
      Unknown();
      Check(src.ReadForHeader("其他", target).ConfirmedThreadId == First);
      Execute(index, $"UPDATE threads SET name='同名' WHERE id='{First}';");
      Select(Third);
      File.Delete(Log(Third));
      var absent = Current();
      Check(absent.ConfirmedThreadId == null && absent.IndexedTokens == 120 && absent.Source == "本地日志待同步" &&
        StatusbarDashboard.From(absent, new()).SessionRows.Any(x => x.Label == "索引累计 token" && x.Value == "120"));
      Write(Log(Third), First, 11, 90);
      Unknown(); // Mismatched log header must not inherit the prior cached sample.
      File.WriteAllText(Log(Third), Line("session_meta", new { id = Third, source = "vscode",
        originator = "codex_work_desktop", thread_source = "subagent", padding = new string(' ', 1100000) }));
      Unknown();
      Write(Log(Third), Third, 77, 48);
      Expect(Third, 77, 48);
      Select(Second);
      using (File.Open(Log(Second), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Unknown();
      Expect(Second, 22, 0);
      // The newly selected conversation has the same visible title as a
      // different row. A delayed index must not show the unique old match.
      Execute(index, $"UPDATE threads SET archived=1 WHERE id!='{First}';");
      Unknown();
      Execute(global, "UPDATE settings SET value='{}';");
      Expect(First, 11, 90); // Legacy clients without a route.
      using (var legacy = new StatusbarConversationResolver(dir.FullName, state, new StatusbarWindowEvidence(_ => true)))
      {
        var silent = new ActiveThreadRouteStatus(null, 0, false, 0, null);
        var unique = legacy.Resolve("同名", silent, target);
        Check(unique.Thread?.Id == First && legacy.StillSelected(unique, "同名", silent, target));
        Check(legacy.Resolve("同名\0后缀", silent, target).Thread == null);
      }
      // A missing route can use the unique title. An unusable or ambiguous
      // route must not turn a newly selected namesake into that old row.
      Execute(global, """
        DELETE FROM settings WHERE scope='electron-owner-atoms:one';
        INSERT INTO settings VALUES('electron-owner-atoms:two','unrelated','{');
        """);
      Expect(First, 11, 90);
      Execute(global, "INSERT INTO settings VALUES('electron-owner-atoms:one','desktop-last-route-v1',zeroblob(6000));");
      Check(Current() is { ConfirmedThreadId: null, Reading.History: null, Source: "无法核对桌面会话编号，等待同步" });
      Execute(global, "UPDATE settings SET value='{' WHERE scope='electron-owner-atoms:one';");
      Unknown();
      using (var resolver = new StatusbarConversationResolver(root.FullName, state, new StatusbarWindowEvidence(_ => true)))
      {
        // A single active broadcast with an exact index hit does not need
        // the malformed saved route. Unfollowing it revokes that evidence.
        var active = new ActiveThreadRouteStatus(First, 1, true, 1, null);
        var selection = resolver.Resolve("同名", active, target);
        Check(selection.Thread?.Id == First && resolver.StillSelected(selection, "同名", active, target));
        Select(First);
        var left = active with { ThreadId = null, ActiveWindowCount = 0, Version = 2 };
        Check(resolver.Resolve("同名", left, target).Thread == null);
        Check(resolver.Resolve("同名", active with { Version = 3 }, target).Thread?.Id == First);
      }
      Execute(global, $"INSERT INTO settings VALUES('electron-owner-atoms:two','desktop-last-route-v1','{Document(Second)}');");
      Check(Current() is { ConfirmedThreadId: null, Reading.History: null, Source: "有多个账号的会话记录，暂时无法确认" });
      Execute(global, "DELETE FROM settings WHERE scope='electron-owner-atoms:two'; UPDATE settings SET value='{}';");
      Execute(global, "ALTER TABLE settings RENAME TO unavailable;");
      Unknown(); // A query failure is not evidence that no route exists.
      Execute(global, "ALTER TABLE unavailable RENAME TO settings;");
      Expect(First, 11, 90);
      onVerification = () => Execute(global, "UPDATE settings SET value='{' WHERE scope='electron-owner-atoms:one';");
      Unknown(); // Route became invalid between the two identity checks.
      onVerification = null;
      Execute(global, "UPDATE settings SET value='{}';");
      // A second window may already be on a namesake even though its row
      // has not reached this index. Neither check may reuse the old answer.
      only = false;
      Unknown();
      only = true;
      onVerification = () => only = false;
      Unknown();
      onVerification = null;
      only = true;
      using (var resolver = new StatusbarConversationResolver(root.FullName, state, new StatusbarWindowEvidence(_ => true)))
      {
        var single = new ActiveThreadRouteStatus(null, 0, true, 1, null);
        var multiple = single with { ActiveWindowCount = 2 };
        var previous = resolver.Resolve("同名", single, target);
        Check(previous.Thread?.Id == First && resolver.Resolve("同名", multiple, target).Thread == null &&
          !resolver.StillSelected(previous, "同名", multiple, target));
      }
      Expect(First, 11, 90);
      onVerification = () => Select(Second);
      Unknown(); // A route arrived while double-checking the title-only read.
      onVerification = null;
      Unknown();
      Execute(index, $"UPDATE threads SET archived=0 WHERE id!='{First}';");
      ipc.ProcessFrame(JsonSerializer.SerializeToUtf8Bytes(new {
        type = "broadcast", method = "thread-stream-following-changed", sourceClientId = "one",
        @params = new { conversationId = First, hostId = "local", following = true } }));
      Unknown(); // Two conflicting sources for a pair of namesakes.
      Select(First);
      Expect(First, 11, 90);
      Execute(index, $"UPDATE threads SET archived=1 WHERE id!='{Second}';");
      Unknown();
      Execute(index, $"UPDATE threads SET archived=0,name='之前的名称' WHERE id='{First}';");
      Unknown();
      Check(src.ReadForHeader("之前的名称", target).ConfirmedThreadId == First);
      Execute(index, $"DELETE FROM threads WHERE id='{First}';");
      Unknown();
      Check(Current().Source == "等待会话索引同步");
      Execute(index, $"INSERT INTO threads VALUES('{First}',0,'同名','old','{Log(First).Replace("'", "''")}',120);");
      Expect(First, 11, 90);
      Execute(index, $"UPDATE threads SET archived=1 WHERE id='{First}';");
      Select(Second);
      Unknown(); // Conflict between an active broadcast and the saved route.
      Execute(index, $"UPDATE threads SET archived=0 WHERE id='{First}';");

      // Hiding closes IPC and DB handles; subsequent sources must verify the
      // latest desktop route and the physical file before reusing any totals.
      var recent = new StatusbarReaderCache();
      StatusbarSample Resume()
      {
        using var live = new CodexStatusbarSource(root.FullName, new(), evidence, recent);
        var sample = live.ReadForHeader("同名", target);
        live.PauseForHide();
        return sample;
      }
      Select(First);
      File.AppendAllText(Log(First), Line("token_usage_record", new { response_id = "request-1",
        model = "gpt-6.3-astra", usage = new { input_tokens = 100, cached_input_tokens = 90,
          cache_write_input_tokens = 0, output_tokens = 10 } }));
      var ledger = Resume().Reading.ApiCost;
      Check(ledger is { Priced: 1 } && ReferenceEquals(ledger, Resume().Reading.ApiCost));
      Select(Second);
      Check(Resume() is { ConfirmedThreadId: Second, Reading.ApiCost.Requests: 0 });
      Select(First);
      Check(Resume() is { ConfirmedThreadId: First, Reading.ApiCost.Requests: 1 });
      Write(Log(First), Second, 22, 0);
      Check(Resume() is { ConfirmedThreadId: null, Reading.ApiCost: null });
    }
    finally
    {
      if (global != 0) sqlite3_close_v2(global);
      if (index != 0) sqlite3_close_v2(index);
      foreach (var id in new[] { First, Second, Third }) File.Delete(Log(id));
      foreach (var db in new[] { state, settings })
      foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(db + suffix);
      dir.Delete(false);
      root.Delete(false);
    }
  }

  internal static void CachedReadings()
  {
    ManagerV101A38StatusbarSelfTest.Run();
    var cache = new StatusbarDashboardCache();
    var options = new CodexStatusbarPreferences();
    var sample = new StatusbarSample(new(Total: 120), "当前会话") { ConfirmedThreadId = First };
    var first = cache.Get(sample, options, 1);
    Check(ReferenceEquals(first, cache.Get(sample with { Reading = sample.Reading with { } }, options, 1)));
    options.Total = false;
    var hidden = cache.Get(sample, options, 1);
    Check(!ReferenceEquals(first, hidden) && !hidden.SessionRows.Any(r => r.Label == "会话累计 token"));
    var switched = cache.Get(sample with { ConfirmedThreadId = Second }, options, 1);
    Check(!ReferenceEquals(hidden, switched));
    var moved = cache.Get(sample with { ConfirmedThreadId = Second }, options, 2);
    Check(!ReferenceEquals(switched, moved));
    cache.Clear();
    Check(!ReferenceEquals(moved, cache.Get(sample with { ConfirmedThreadId = Second }, options, 2)));

    var binding = new StatusbarComposerLocator.Attachment();
    var row = new StatusbarComposerLocator.Layout(new(100, 0, 200, 30), new(10, 0, 80, 30));
    binding.Observe(new(StatusbarComposerLocator.RowState.Verified, row, "同名"));
    long revision = binding.Revision;
    Check(binding.HeaderConfirmed);
    binding.Observe(new(StatusbarComposerLocator.RowState.Unavailable));
    Check(!binding.HeaderConfirmed && binding.Revision == revision && binding.Slot == row.Slot);
    binding.Observe(new(StatusbarComposerLocator.RowState.Verified, row, "同名", ReplacedEditor: true));
    Check(binding.HeaderConfirmed && binding.Revision != revision);
  }
}
