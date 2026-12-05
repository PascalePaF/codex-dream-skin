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
/// Reads only the thread ID, local rollout path and token total.
/// </summary>
internal static class StateDatabase
{
    private const int SqliteOk = 0;
    private const int SqliteRow = 100;
    private const int SqliteOpenReadOnly = 0x00000001;

    private const string ThreadColumns = "id, rollout_path, tokens_used";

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

    private static IReadOnlyList<StateThreadRecord> Query(string databasePath, string sql, string? parameter)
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
        try
        {
            databasePathPointer = Marshal.StringToCoTaskMemUTF8(databasePath);
            if (sqlite3_open_v2(databasePathPointer, out database, SqliteOpenReadOnly, IntPtr.Zero) != SqliteOk)
            {
                return [];
            }

            sqlPointer = Marshal.StringToCoTaskMemUTF8(sql);
            if (sqlite3_prepare_v2(database, sqlPointer, -1, out statement, IntPtr.Zero) != SqliteOk)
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
