using System.Runtime.InteropServices;

namespace Glesity.Wasm.Sqlite;

public sealed class SqliteException(int errorCode, string message)
    : Exception($"SQLite error ({errorCode}): {message}")
{
    public int ErrorCode { get; } = errorCode;

    internal static SqliteException FromDb(nint db, int fallbackCode)
    {
        if (db == 0)
            return new SqliteException(fallbackCode, "Failed to allocate database handle.");

        var code = SqliteNative.ExtendedErrCode(db);
        var msgPtr = SqliteNative.ErrMsg(db);
        var msg = Marshal.PtrToStringUTF8(msgPtr) ?? "Unknown SQLite error";
        return new SqliteException(code != 0 ? code : fallbackCode, msg);
    }

    internal static void ThrowIfError(nint db, int rc)
    {
        if (rc != SqliteNative.SQLITE_OK)
            throw FromDb(db, rc);
    }
}