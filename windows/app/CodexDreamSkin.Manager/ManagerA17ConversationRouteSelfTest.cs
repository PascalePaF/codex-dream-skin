using System.Runtime.InteropServices;
using System.Text.Json;
using CodexStatusbar;
using ControlType = System.Windows.Automation.ControlType;

namespace CodexDreamSkin.Manager;

internal static partial class ManagerA17ConversationRouteSelfTest
{
  internal static void Run()
  {
    const string alpha = "10000000-0000-4000-9000-000000000001", beta = "10000000-0000-4000-9000-000000000002";
    var root = Directory.CreateTempSubdirectory("dreamskin-a17-route-");
    var path = Path.Combine(root.FullName, "state_5.sqlite");
    IntPtr handle = IntPtr.Zero;
    try
    {
      if (sqlite3_open_v2(path, out handle, 6, IntPtr.Zero) != 0) throw new IOException("Create a private route test database.");
      Execute(handle, $"""
        CREATE TABLE threads(id TEXT PRIMARY KEY, archived INT, title TEXT, rollout_path TEXT, tokens_used INT);
        INSERT INTO threads VALUES('{alpha}',0,'Old Alpha','',120);
        INSERT INTO threads VALUES('{beta}',0,'Old Beta','',12);
        """);
      var legacy = new StatusbarVisibleConversation(path);
      Check(legacy.Resolve("Old Alpha") == alpha && legacy.Matches(beta, "Old Beta") && !legacy.Matches(alpha, "Old Beta"));

      Execute(handle, "ALTER TABLE threads ADD COLUMN name TEXT; UPDATE threads SET name = 'Same title';");
      var modern = new StatusbarVisibleConversation(path);
      Check(modern.Resolve("Same title") == null && modern.Matches(alpha, "Same title") && modern.Matches(beta, "Same title"));
      Check(modern.Resolve("Old Alpha") == null && !modern.Matches(alpha, "Old Alpha"));
      Execute(handle, $"UPDATE threads SET archived=1 WHERE id='{beta}'; UPDATE threads SET name='Chat''s name' WHERE id='{alpha}';");
      var renamed = new StatusbarVisibleConversation(path);
      Check(renamed.Resolve("Chat's name") == alpha && renamed.Resolve("chat's name") == null && renamed.Resolve("Same title") == null);
      Check(!renamed.Matches(beta, "Same title") && !renamed.Matches(alpha, "Old Alpha") && renamed.Matches(alpha, "Chat's name"));
      Check(renamed.Resolve(null) == null && renamed.Resolve(new string('x', 257)) == null);
      CheckChangingTitles(root, handle, alpha, beta);
    }
    finally
    {
      if (handle != IntPtr.Zero) sqlite3_close_v2(handle);
      if (File.Exists(path)) File.Delete(path);
      root.Delete(false);
    }
  }

  private sealed class Node(ControlType type, string css = "", string? name = null, bool hidden = false)
  {
    internal readonly ControlType Type = type;
    internal readonly string Classes = css;
    internal readonly bool Hidden = hidden;
    internal string? Name = name;
    internal Node? First, Next;
  }

  private static void CheckTitleBar(CodexStatusbarSource source)
  {
    var tree = new StatusbarVisibleConversation.TitleTree<Node>(
      n => n.Type, n => n.Classes, n => n.Hidden, n => n.First, n => n.Next);
    const string marker = "text-conversation-title";
    var toolbar = new Node(ControlType.ToolBar);
    var root = new Node(ControlType.Group) { First = new Node(ControlType.Group) { First = toolbar } };
    Node? Read() => StatusbarVisibleConversation.ReadTitleBranch(root, tree, out _);
    StatusbarDashboard Dashboard()
    {
      var name = Read()?.Name;
      var header = name == null ? null : StatusbarVisibleConversation.Classify(name).Title;
      return StatusbarDashboard.From(source.ReadForHeader(header), new());
    }

    // No IPC broadcast. The current client has a named button and no child text node.
    var title = new Node(ControlType.Button, $"px-conversation-title-inline {marker} conversation-header-control", "Known");
    var action = new Node(ControlType.Button, "conversation-header-control", "Other");
    toolbar.First = title;
    title.Next = new Node(ControlType.Group) { First = action };
    Check(Read() == title && Dashboard() is { SpeedValue: "30 tok/s", CachedInputValue: "90%" });
    title.Name = "Other";
    var switched = Dashboard();
    Check(switched is { SpeedValue: "90 tok/s", CachedInputValue: "20%" } &&
      switched.ReadoutSummary.Contains("90 tok/s") && switched.ReadoutSummary.Contains("20%"));
    title.Name = "新聊天";
    Check(Dashboard() is { SpeedValue: "— tok/s", CachedInputValue: "—%" });
    title.Name = "Known";
    title.Next = new Node(ControlType.Button, marker, "Other");
    Check(Read() == null && Dashboard() is { SpeedValue: "— tok/s", CachedInputValue: "—%" });
    title.Next = new Node(ControlType.Button, marker, "Other", hidden: true);
    Check(Read() == title);
    toolbar.First = action;
    Check(Read() == null);
    toolbar.First = new Node(ControlType.Button, marker + "-secondary", "Other");
    Check(Read() == null);
    root.First = title;
    Check(Read() == null); // Outside the conversation toolbar.

    // Compact layout with a text child. A second child makes this ambiguous.
    var label = new Node(ControlType.Text, name: "Known");
    root.First = new Node(ControlType.Group,
      "me-[anchor-size(--titlebar-end-controls_inline)] top-[var(--app-shell-page-header-offset,0px)]")
      { First = new Node(ControlType.Group, marker) { First = label } };
    Check(Read() == label && Dashboard() is { SpeedValue: "30 tok/s", CachedInputValue: "90%" });
    label.Next = new Node(ControlType.Text, name: "Other");
    Check(Read() == null);
  }

  private static void CheckChangingTitles(DirectoryInfo root, IntPtr database, string alpha, string beta)
  {
    var sessions = root.CreateSubdirectory("sessions");
    string Session(string id, string title, int tokens, int cached)
    {
      var path = Path.Combine(sessions.FullName, $"rollout-test-{id}.jsonl");
      static string Row(string type, object payload) => JsonSerializer.Serialize(new { type, payload }) + "\n";
      File.WriteAllText(path, Row("session_meta", new { id, originator = "Codex Desktop" }) +
        Row("event_msg", new { type = "item_completed", turn_id = "one", started_at_ms = 1000, completed_at_ms = 2000,
          content_token_count = tokens, item = new { type = "AgentMessage", id = "text" } }) +
        Row("event_msg", new { type = "token_count", info = new { last_token_usage = new { input_tokens = 100, cached_input_tokens = cached } } }));
      Execute(database, $"UPDATE threads SET archived=0, name='{title}', rollout_path='{path.Replace("'", "''")}' WHERE id='{id}';");
      return path;
    }
    var first = Session(alpha, "Known", 30, 90);
    var second = Session(beta, "Other", 90, 20);
    try
    {
      var ipc = new CodexIpcActiveThreadMonitor();
      using var source = new CodexStatusbarSource(root.FullName, ipc);
      CheckTitleBar(source);
      void Follow(string id, string window = "one", bool following = true) => ipc.ProcessFrame(JsonSerializer.SerializeToUtf8Bytes(new {
        type = "broadcast", method = "thread-stream-following-changed", sourceClientId = window,
        @params = new { conversationId = id, hostId = "local", following } }));
      StatusbarDashboard Current() => StatusbarDashboard.From(source.ReadForHeader("Known"), new());
      Follow(alpha);
      Check(Current() is { SpeedValue: "30 tok/s", CachedInputValue: "90%" });
      Execute(database, $"UPDATE threads SET name='Known' WHERE id='{beta}';");
      Follow(beta);
      Check(Current() is { SpeedValue: "90 tok/s", CachedInputValue: "20%" });
      // A delayed route no longer matches the visible title, even within the old cache interval.
      Execute(database, $"UPDATE threads SET name='Other' WHERE id='{beta}';");
      Check(Current() is { SpeedValue: "30 tok/s", CachedInputValue: "90%" });
      Execute(database, $"UPDATE threads SET name='Known' WHERE id='{beta}';");
      Follow(alpha, "two");
      Check(Current() is { SpeedValue: "— tok/s", CachedInputValue: "—%" });
      Execute(database, $"UPDATE threads SET archived=1 WHERE id='{alpha}';");
      // Archiving a thread does not close its window. Its title can stay
      // visible even when only one matching row remains in the index.
      Check(ipc.GetStatus().ActiveWindowCount == 2 && Current() is { SpeedValue: "— tok/s", CachedInputValue: "—%" });
      Follow(alpha, "two", following: false);
      Check(ipc.GetStatus().ActiveWindowCount == 1);
      Check(Current() is { SpeedValue: "90 tok/s", CachedInputValue: "20%" });
      Follow(beta, following: false);
      Check(ipc.GetStatus().ActiveWindowCount == 0);
      Check(Current() is { SpeedValue: "90 tok/s", CachedInputValue: "20%" });
    }
    finally
    {
      File.Delete(first);
      File.Delete(second);
      sessions.Delete(false);
    }
  }

  private static void Check(bool valid)
  {
    if (!valid) throw new InvalidOperationException("Visible conversation identity regression.");
  }

  private static void Execute(IntPtr database, string sql)
  {
    if (sqlite3_exec(database, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0) throw new IOException("Write private route test data.");
  }

  [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
  private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
  [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
  private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr user, IntPtr message);
  [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
  private static extern int sqlite3_close_v2(IntPtr db);
}
