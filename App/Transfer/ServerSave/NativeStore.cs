using System.Runtime.InteropServices;
using System.IO;

namespace EveSharper.Transfer;

// Windows provides SQLite. Open existing saves with SQLITE_OPEN_READONLY, including their WAL.
internal sealed class NativeStore : IDisposable
{
    const string Library = "winsqlite3.dll";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string name, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out IntPtr stmt, IntPtr tail);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_bytes(IntPtr stmt, int col);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern void sqlite3_interrupt(IntPtr db);
    IntPtr db;
    public NativeStore(string path)
    {
        if (sqlite3_open_v2(path, out db, 1, IntPtr.Zero) != 0)
        {
            var error = Error();
            Dispose();
            throw error;
        }
        sqlite3_busy_timeout(db, 3000);
    }
    IOException Error() => new(Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) ?? "Could not read the server save.");
    public List<string?[]> Query(string sql, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var registration = token.Register(() => sqlite3_interrupt(db));
        if (sqlite3_prepare_v2(db, sql, -1, out var stmt, IntPtr.Zero) != 0) throw Error();
        try
        {
            var rows = new List<string?[]>();
            int rc;
            while ((rc = sqlite3_step(stmt)) == 100)
            {
                token.ThrowIfCancellationRequested();
                var row = new string?[sqlite3_column_count(stmt)];
                for (int i = 0; i < row.Length; i++)
                {
                    var ptr = sqlite3_column_text(stmt,i);
                    row[i] = ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr, sqlite3_column_bytes(stmt,i));
                }
                rows.Add(row);
            }
            token.ThrowIfCancellationRequested();
            if (rc != 101) throw Error();
            return rows;
        }
        finally { sqlite3_finalize(stmt); }
    }
    public void Dispose()
    {
        if (db != IntPtr.Zero) { sqlite3_close(db); db = IntPtr.Zero; }
    }
}
