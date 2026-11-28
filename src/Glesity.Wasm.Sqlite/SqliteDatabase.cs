using System.Text;

namespace Glesity.Wasm.Sqlite;

public sealed unsafe class SqliteDatabase : IDisposable
{
    private nint _handle;

    private SqliteDatabase(nint handle) => _handle = handle;

    internal nint Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_handle == 0, this);
            return _handle;
        }
    }

    public static SqliteDatabase Open(string path, bool readOnly = false)
    {
        var flags = readOnly
            ? SqliteNative.SQLITE_OPEN_READONLY | SqliteNative.SQLITE_OPEN_URI
            : SqliteNative.SQLITE_OPEN_READWRITE | SqliteNative.SQLITE_OPEN_CREATE | SqliteNative.SQLITE_OPEN_URI;

        var rc = SqliteNative.OpenV2(path, out var db, flags, null);
        if (rc != SqliteNative.SQLITE_OK)
        {
            var ex = SqliteException.FromDb(db, rc);
            if (db != 0) SqliteNative.CloseV2(db);
            throw ex;
        }

        SqliteNative.BusyTimeout(db, 5000);
        return new SqliteDatabase(db);
    }

    public SqliteStatement Prepare(string sql)
    {
        var db = Handle;
        var utf8 = Encoding.UTF8.GetBytes(sql);
        fixed (byte* ptr = utf8)
        {
            var rc = SqliteNative.PrepareV2(db, ptr, utf8.Length, out var stmt, out _);
            SqliteException.ThrowIfError(db, rc);
            return new SqliteStatement(db, stmt);
        }
    }

    public void Execute(string sqlScript)
    {
        var db = Handle;
        var utf8 = Encoding.UTF8.GetBytes(sqlScript);
        fixed (byte* start = utf8)
        {
            byte* current = start;
            byte* end = start + utf8.Length;

            while (current < end)
            {
                var remaining = (int)(end - current);
                var rc = SqliteNative.PrepareV2(db, current, remaining, out var stmt, out var tail);
                SqliteException.ThrowIfError(db, rc);

                if (stmt != 0)
                {
                    try
                    {
                        while (true)
                        {
                            var stepRc = SqliteNative.Step(stmt);
                            if (stepRc == SqliteNative.SQLITE_DONE) break;
                            if (stepRc == SqliteNative.SQLITE_ROW) continue;
                            throw SqliteException.FromDb(db, stepRc);
                        }
                    }
                    finally
                    {
                        SqliteNative.Finalize(stmt);
                    }
                }

                current = tail;
            }
        }
    }

    public int Changes() => SqliteNative.Changes(Handle);
    public long LastInsertRowId() => SqliteNative.LastInsertRowId(Handle);

    public void InTransaction(Action action)
    {
        Execute("BEGIN IMMEDIATE;");
        try
        {
            action();
            Execute("COMMIT;");
        }
        catch
        {
            try { Execute("ROLLBACK;"); } catch {  }
            throw;
        }
    }

    public T InTransaction<T>(Func<T> func)
    {
        Execute("BEGIN IMMEDIATE;");
        try
        {
            var result = func();
            Execute("COMMIT;");
            return result;
        }
        catch
        {
            try { Execute("ROLLBACK;"); } catch {  }
            throw;
        }
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            SqliteNative.CloseV2(_handle);
            _handle = 0;
        }
    }
}