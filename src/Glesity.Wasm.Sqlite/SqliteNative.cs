using System.Runtime.InteropServices;

namespace Glesity.Wasm.Sqlite;

internal static unsafe partial class SqliteNative
{
    public const int SQLITE_OK = 0;
    public const int SQLITE_ERROR = 1;
    public const int SQLITE_BUSY = 5;
    public const int SQLITE_CONSTRAINT = 19;
    public const int SQLITE_ROW = 100;
    public const int SQLITE_DONE = 101;

    public const int SQLITE_OPEN_READONLY = 0x00000001;
    public const int SQLITE_OPEN_READWRITE = 0x00000002;
    public const int SQLITE_OPEN_CREATE = 0x00000004;
    public const int SQLITE_OPEN_URI = 0x00000040;
    public const int SQLITE_OPEN_MEMORY = 0x00000080;

    public const int SQLITE_INTEGER = 1;
    public const int SQLITE_FLOAT = 2;
    public const int SQLITE_TEXT = 3;
    public const int SQLITE_BLOB = 4;
    public const int SQLITE_NULL = 5;

    public static readonly nint SQLITE_TRANSIENT = -1;

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_open_v2", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int OpenV2(string filename, out nint ppDb, int flags, string? zVfs);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_close_v2")]
    public static partial int CloseV2(nint db);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_errmsg")]
    public static partial nint ErrMsg(nint db);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_extended_errcode")]
    public static partial int ExtendedErrCode(nint db);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_changes")]
    public static partial int Changes(nint db);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_last_insert_rowid")]
    public static partial long LastInsertRowId(nint db);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_busy_timeout")]
    public static partial int BusyTimeout(nint db, int ms);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_prepare_v2")]
    public static partial int PrepareV2(nint db, byte* zSql, int nByte, out nint ppStmt, out byte* pzTail);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_step")]
    public static partial int Step(nint stmt);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_reset")]
    public static partial int Reset(nint stmt);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_clear_bindings")]
    public static partial int ClearBindings(nint stmt);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_finalize")]
    public static partial int Finalize(nint stmt);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_bind_null")]
    public static partial int BindNull(nint stmt, int index);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_bind_int64")]
    public static partial int BindInt64(nint stmt, int index, long value);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_bind_double")]
    public static partial int BindDouble(nint stmt, int index, double value);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_bind_text")]
    public static partial int BindText(nint stmt, int index, byte* value, int nBytes, nint destructor);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_bind_blob")]
    public static partial int BindBlob(nint stmt, int index, byte* value, int nBytes, nint destructor);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_column_type")]
    public static partial int ColumnType(nint stmt, int col);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_column_int64")]
    public static partial long ColumnInt64(nint stmt, int col);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_column_double")]
    public static partial double ColumnDouble(nint stmt, int col);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_column_text")]
    public static partial byte* ColumnText(nint stmt, int col);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_column_blob")]
    public static partial byte* ColumnBlob(nint stmt, int col);

    [LibraryImport("sqlite3", EntryPoint = "sqlite3_column_bytes")]
    public static partial int ColumnBytes(nint stmt, int col);
}