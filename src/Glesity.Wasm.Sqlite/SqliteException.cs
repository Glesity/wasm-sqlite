using System.Runtime.InteropServices;
using Glesity.Wasm.Data.Abstractions;

namespace Glesity.Wasm.Sqlite;

public sealed class SqliteException : WasmDataException
{
    public int ResultCode { get; }

    public SqliteException(int resultCode, string message)
        : base(
            message,
            errorCode: $"SQLITE_{resultCode}",
            isTransient: resultCode is 5 or 6) // SQLITE_BUSY (5), SQLITE_LOCKED (6)
    {
        ResultCode = resultCode;
    }

    public static void ThrowIfError(nint db, int rc)
    {
        if (rc is 0 or 100 or 101)
        {
            return;
        }

        throw FromDb(db, rc);
    }

    public static WasmDataException FromDb(nint db, int rc)
    {
        if (db == nint.Zero)
        {
            return FromResultCode(rc, $"SQLite error {rc}");
        }

        var extendedRc = SqliteNative.ExtendedErrCode(db);
        if (extendedRc != 0)
        {
            rc = extendedRc;
        }

        var msgPtr = SqliteNative.ErrMsg(db);
        var message = msgPtr != nint.Zero
            ? Marshal.PtrToStringUTF8(msgPtr) ?? $"SQLite error {rc}"
            : $"SQLite error {rc}";

        return FromResultCode(rc, message);
    }

    public static WasmDataException FromResultCode(int resultCode, string message)
    {
        var baseCode = resultCode & 0xFF;
        return baseCode switch
        {
            14 => new WasmDataConnectionException(message, errorCode: $"SQLITE_{resultCode}"), // SQLITE_CANTOPEN
            19 => new WasmDataConstraintException(message, errorCode: $"SQLITE_{resultCode}"), // SQLITE_CONSTRAINT
            _ => new SqliteException(resultCode, message)
        };
    }
}