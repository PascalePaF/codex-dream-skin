using System.Runtime.InteropServices;

namespace CodexDreamSkin.Manager;

internal static class ManagerA17ConversationRouteSelfTest
{
  internal static void Run()
  {
    const string alpha = "10000000-0000-4000-9000-000000000001", beta = "10000000-0000-4000-9000-000000000002";
    var path = Path.Combine(Path.GetTempPath(), "dreamskin-a17-route-" + Guid.NewGuid().ToString("N") + ".sqlite");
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
    }
    finally
    {
      if (handle != IntPtr.Zero) sqlite3_close_v2(handle);
      if (File.Exists(path)) File.Delete(path);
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
