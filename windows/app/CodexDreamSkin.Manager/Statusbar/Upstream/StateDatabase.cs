// Adapted from dongyue-19/codex-statusbar, MIT. See third_party/codex-statusbar.
using System.Runtime.InteropServices;

namespace CodexStatusbar;

/// <summary>One row of <c>~/.codex/state_5.sqlite</c>'s <c>threads</c> table.</summary>
internal sealed record StateThreadRecord(
    string Id,
    string? RolloutPath,
    long TokensUsed);

/// <summary>
/// Read-only access to <c>state_5.sqlite</c> through the SQLite library that ships with Windows
/// (<c>winsqlite3.dll</c>), so the overlay needs no extra package and never writes to Codex state.
/// Reads thread metadata. A title lookup accepts only a unique, visible conversation.
/// </summary>
internal static partial class StateDatabase
{
    private const int SqliteOk = 0;
    private const int SqliteRow = 100;
    private const int SqliteOpenReadOnly = 0x00000001;

    private const string ThreadColumns = "id, rollout_path, tokens_used";
    private const string DisplayName = "COALESCE(NULLIF(name,''),title)";

    internal static string? TryReadUniqueTitle(string databasePath, string title)
    {
        // Recent clients display threads.name; older databases expose only threads.title.
        // Choose one display name per row so renaming cannot match a different thread's old title.
        var rows = Query(databasePath,
            $"SELECT {ThreadColumns} FROM threads WHERE archived = 0 AND {DisplayName} = $id COLLATE BINARY LIMIT 2",
            title, $"SELECT {ThreadColumns} FROM threads WHERE archived = 0 AND title = $id COLLATE BINARY LIMIT 2");
        return rows.Count == 1 && Guid.TryParseExact(rows[0].Id, "D", out _) ? rows[0].Id : null;
    }

    internal static bool MatchesTitle(string databasePath, string id, string title) => Query(databasePath,
        $"SELECT {ThreadColumns} FROM threads WHERE id = $id AND archived = 0 AND {DisplayName} = $title COLLATE BINARY",
        id, $"SELECT {ThreadColumns} FROM threads WHERE id = $id AND archived = 0 AND title = $title COLLATE BINARY", title).Count == 1;

    public static StateThreadRecord? TryReadThread(string databasePath, string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return null;
        }

        return Query(
            databasePath,
            $"SELECT {ThreadColumns} FROM threads WHERE id = $id LIMIT 1",
            threadId).FirstOrDefault();
    }

    /// <summary>
    /// The most recently viewed non-archived thread. This is the documented fallback when the
    /// Codex IPC pipe is unavailable — never an aggregate across all of ~/.codex.
    /// </summary>
    public static IReadOnlyList<StateThreadRecord> RecentThreads(string databasePath)
    {
        var select = $"SELECT {ThreadColumns} FROM threads WHERE archived = 0 ORDER BY ";
        var rows = Query(databasePath, select + "recency_at_ms DESC LIMIT 12", null);
        return rows.Count > 0 ? rows : Query(databasePath, select + "updated_at DESC LIMIT 12", null);
    }

    private static IReadOnlyList<StateThreadRecord> Query(string databasePath, string sql, string? parameter,
        string? legacySql = null, string? title = null)
    {
        if (!File.Exists(databasePath))
        {
            return [];
        }

        IntPtr database = IntPtr.Zero;
        IntPtr statement = IntPtr.Zero;
        var databasePathPointer = IntPtr.Zero;
        var sqlPointer = IntPtr.Zero;
        var parameterPointer = IntPtr.Zero;
        var titlePointer = IntPtr.Zero;
        try
        {
            databasePathPointer = Marshal.StringToCoTaskMemUTF8(databasePath);
            if (sqlite3_open_v2(databasePathPointer, out database, SqliteOpenReadOnly, IntPtr.Zero) != SqliteOk)
            {
                return [];
            }

            sqlPointer = Marshal.StringToCoTaskMemUTF8(sql);
            var prepared = sqlite3_prepare_v2(database, sqlPointer, -1, out statement, IntPtr.Zero);
            if (prepared == 1 && legacySql is not null) // SQLITE_ERROR, including a missing column.
            {
                FreeString(sqlPointer);
                sqlPointer = Marshal.StringToCoTaskMemUTF8(legacySql);
                prepared = sqlite3_prepare_v2(database, sqlPointer, -1, out statement, IntPtr.Zero);
            }
            if (prepared != SqliteOk)
            {
                return [];
            }

            if (parameter is not null)
            {
                parameterPointer = Marshal.StringToCoTaskMemUTF8(parameter);
                if (sqlite3_bind_text(statement, 1, parameterPointer, -1, IntPtr.Zero) != SqliteOk)
                {
                    return [];
                }
            }

            if (title is not null)
            {
                titlePointer = Marshal.StringToCoTaskMemUTF8(title);
                if (sqlite3_bind_text(statement, 2, titlePointer, -1, IntPtr.Zero) != SqliteOk) return [];
            }
            var rows = new List<StateThreadRecord>();
            while (sqlite3_step(statement) == SqliteRow)
                rows.Add(new StateThreadRecord(ReadText(statement, 0) ?? string.Empty,
                    ReadText(statement, 1), sqlite3_column_int64(statement, 2)));
            return rows;
        }
        catch (Exception exception) when (exception is DllNotFoundException
            or EntryPointNotFoundException
            or BadImageFormatException
            or AccessViolationException)
        {
            // No usable SQLite on this machine: the overlay simply runs without the state-db fallback.
            return [];
        }
        finally
        {
            if (statement != IntPtr.Zero)
            {
                _ = sqlite3_finalize(statement);
            }

            if (database != IntPtr.Zero)
            {
                _ = sqlite3_close_v2(database);
            }

            FreeString(databasePathPointer);
            FreeString(sqlPointer);
            FreeString(titlePointer);
            FreeString(parameterPointer);
        }
    }

    private static void FreeString(IntPtr pointer)
    {
        if (pointer != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    private static string? ReadText(IntPtr statement, int column)
    {
        var pointer = sqlite3_column_text(statement, column);
        return pointer == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(pointer);
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2(IntPtr filename, out IntPtr database, int flags, IntPtr vfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(IntPtr database, IntPtr sql, int byteCount, out IntPtr statement, IntPtr tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_bind_text(IntPtr statement, int index, IntPtr value, int byteCount, IntPtr destructor);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_step(IntPtr statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern long sqlite3_column_int64(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_finalize(IntPtr statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close_v2(IntPtr database);
}
