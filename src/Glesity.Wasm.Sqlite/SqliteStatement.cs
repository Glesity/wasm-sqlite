using System.Runtime.InteropServices;
using System.Text;

namespace Glesity.Wasm.Sqlite;

public sealed unsafe class SqliteStatement : IDisposable
{
    private readonly nint _db;
    private nint _stmt;

    internal SqliteStatement(nint db, nint stmt)
    {
        _db = db;
        _stmt = stmt;
    }

    private nint Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_stmt == 0, this);
            return _stmt;
        }
    }

    public SqliteStatement BindNull(int index)
    {
        SqliteException.ThrowIfError(_db, SqliteNative.BindNull(Handle, index));
        return this;
    }

    public SqliteStatement Bind(int index, long value)
    {
        SqliteException.ThrowIfError(_db, SqliteNative.BindInt64(Handle, index, value));
        return this;
    }

    public SqliteStatement Bind(int index, int value) => Bind(index, (long)value);
    public SqliteStatement Bind(int index, bool value) => Bind(index, value ? 1L : 0L);

    public SqliteStatement Bind(int index, double value)
    {
        SqliteException.ThrowIfError(_db, SqliteNative.BindDouble(Handle, index, value));
        return this;
    }

    public SqliteStatement Bind(int index, string? value)
    {
        if (value is null) return BindNull(index);
        if (value.Length == 0)
        {
            byte empty = 0;
            SqliteException.ThrowIfError(_db, SqliteNative.BindText(Handle, index, &empty, 0, SqliteNative.SQLITE_TRANSIENT));
            return this;
        }

        var utf8 = Encoding.UTF8.GetBytes(value);
        fixed (byte* ptr = utf8)
        {
            SqliteException.ThrowIfError(_db, SqliteNative.BindText(Handle, index, ptr, utf8.Length, SqliteNative.SQLITE_TRANSIENT));
        }
        return this;
    }

    public SqliteStatement Bind(int index, byte[]? value)
    {
        if (value is null) return BindNull(index);
        if (value.Length == 0)
        {
            byte empty = 0;
            SqliteException.ThrowIfError(_db, SqliteNative.BindBlob(Handle, index, &empty, 0, SqliteNative.SQLITE_TRANSIENT));
            return this;
        }

        fixed (byte* ptr = value)
        {
            SqliteException.ThrowIfError(_db, SqliteNative.BindBlob(Handle, index, ptr, value.Length, SqliteNative.SQLITE_TRANSIENT));
        }
        return this;
    }

    public SqliteStatement Bind(int index, Guid value) => Bind(index, value.ToString("D"));
    public SqliteStatement Bind(int index, DateTimeOffset value) => Bind(index, value.ToUnixTimeMilliseconds());

    public bool Step()
    {
        var rc = SqliteNative.Step(Handle);
        if (rc == SqliteNative.SQLITE_ROW) return true;
        if (rc == SqliteNative.SQLITE_DONE) return false;
        throw SqliteException.FromDb(_db, rc);
    }

    public void ExecuteNonQuery()
    {
        while (Step()) { }
    }

    public void Reset(bool clearBindings = false)
    {
        var stmt = Handle;
        SqliteException.ThrowIfError(_db, SqliteNative.Reset(stmt));
        if (clearBindings)
            SqliteException.ThrowIfError(_db, SqliteNative.ClearBindings(stmt));
    }

    public bool IsNull(int col) => SqliteNative.ColumnType(Handle, col) == SqliteNative.SQLITE_NULL;
    public long GetInt64(int col) => SqliteNative.ColumnInt64(Handle, col);
    public int GetInt32(int col) => (int)SqliteNative.ColumnInt64(Handle, col);
    public bool GetBoolean(int col) => SqliteNative.ColumnInt64(Handle, col) != 0;
    public double GetDouble(int col) => SqliteNative.ColumnDouble(Handle, col);

    public string? GetString(int col)
    {
        var stmt = Handle;
        if (SqliteNative.ColumnType(stmt, col) == SqliteNative.SQLITE_NULL) return null;
        var ptr = SqliteNative.ColumnText(stmt, col);
        var len = SqliteNative.ColumnBytes(stmt, col);
        return ptr == null ? string.Empty : Marshal.PtrToStringUTF8((nint)ptr, len);
    }

    public byte[]? GetBlob(int col)
    {
        var stmt = Handle;
        if (SqliteNative.ColumnType(stmt, col) == SqliteNative.SQLITE_NULL) return null;
        var ptr = SqliteNative.ColumnBlob(stmt, col);
        var len = SqliteNative.ColumnBytes(stmt, col);
        if (len == 0 || ptr == null) return [];
        var result = new byte[len];
        new ReadOnlySpan<byte>(ptr, len).CopyTo(result);
        return result;
    }

    public Guid GetGuid(int col) => Guid.Parse(GetString(col)!);
    public DateTimeOffset GetDateTimeOffset(int col) => DateTimeOffset.FromUnixTimeMilliseconds(GetInt64(col));

    public void Dispose()
    {
        if (_stmt != 0)
        {
            SqliteNative.Finalize(_stmt);
            _stmt = 0;
        }
    }
}