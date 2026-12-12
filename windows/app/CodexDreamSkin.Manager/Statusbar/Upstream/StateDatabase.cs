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
    private const int SqliteDone = 101;
    private const int SqliteOpenReadOnly = 0x00000001;

    private const string ThreadColumns = "id, rollout_path, tokens_used";
    private const string DisplayName = "COALESCE(NULLIF(name,''),title)";

    internal static string? TryReadUniqueTitle(string databasePath, string title)
    {
        var rows = ReadTitleCandidates(databasePath, title);
        return rows.Count == 1 && Guid.TryParseExact(rows[0].Id, "D", out _) ? rows[0].Id : null;
    }

    internal static IReadOnlyList<StateThreadRecord> ReadTitleCandidates(string databasePath, string title, ReadHandle? reader = null)
    {
        // Recent clients display threads.name; older databases expose only threads.title.
        // Choose one display name per row so renaming cannot match a different thread's old title.
        return Query(databasePath,
            $"SELECT {ThreadColumns} FROM threads WHERE archived = 0 AND {DisplayName} = $id COLLATE BINARY LIMIT 2",
            title, $"SELECT {ThreadColumns} FROM threads WHERE archived = 0 AND title = $id COLLATE BINARY LIMIT 2", reader: reader);
    }

    internal static bool MatchesTitle(string databasePath, string id, string title) =>
        ReadByIdAndTitle(databasePath, id, title) != null;

    internal static StateThreadRecord? ReadByIdAndTitle(string databasePath, string id, string title, ReadHandle? reader = null)
    {
        var rows = Query(databasePath,
            $"SELECT {ThreadColumns} FROM threads WHERE id = $id AND archived = 0 AND {DisplayName} = $title COLLATE BINARY LIMIT 2",
            id, $"SELECT {ThreadColumns} FROM threads WHERE id = $id AND archived = 0 AND title = $title COLLATE BINARY LIMIT 2", title, reader);
        return rows.Count == 1 ? rows[0] : null;
    }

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

    // One polling worker, one read-only handle per database. Statements are
    // finalized per query, so no snapshot or read transaction spans polls.
    internal sealed class ReadHandle : IDisposable
    {
        private IntPtr _handle;
        private string? _path;
        private long _expires;
        private DateTime _creation;

        internal IntPtr Acquire(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists) { Dispose(); return IntPtr.Zero; }
            var now = Environment.TickCount64;
            if (_handle != IntPtr.Zero && _path == path && now < _expires && info.CreationTimeUtc == _creation)
                return _handle;
            Dispose();
            var name = Marshal.StringToCoTaskMemUTF8(path);
            try
            {
                if (sqlite3_open_v2(name, out _handle, SqliteOpenReadOnly, IntPtr.Zero) != SqliteOk)
                {
                    Dispose();
                    return IntPtr.Zero;
                }
                _path = path;
                _expires = now + 30000;
                _creation = info.CreationTimeUtc;
                return _handle;
            }
            finally { FreeString(name); }
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero) _ = sqlite3_close_v2(_handle);
            _handle = IntPtr.Zero;
        }
    }

    private static IReadOnlyList<StateThreadRecord> Query(string databasePath, string sql, string? parameter,
        string? legacySql = null, string? title = null, ReadHandle? reader = null) =>
        QueryRows(databasePath, sql, static statement => new StateThreadRecord(ReadText(statement, 0) ?? string.Empty,
            ReadText(statement, 1), sqlite3_column_int64(statement, 2)), parameter, legacySql, title, reader);

    private static IReadOnlyList<T> QueryRows<T>(string databasePath, string sql, Func<IntPtr, T> readRow,
        string? parameter = null, string? legacySql = null, string? title = null, ReadHandle? reader = null)
    {
        var connection = reader ?? new ReadHandle();
        bool completed = false;
        IntPtr statement = IntPtr.Zero;
        var sqlPointer = IntPtr.Zero;
        var parameterPointer = IntPtr.Zero;
        var titlePointer = IntPtr.Zero;
        try
        {
            var database = connection.Acquire(databasePath);
            if (database == IntPtr.Zero) return [];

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
            var rows = new List<T>();
            int result;
            while ((result = sqlite3_step(statement)) == SqliteRow)
                rows.Add(readRow(statement));
            // SQLITE_BUSY/IOERR after one row does not prove uniqueness.
            completed = result == SqliteDone;
            return completed ? rows : [];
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

            if (reader == null || !completed) connection.Dispose();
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
