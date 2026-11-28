using System.Runtime.InteropServices;

namespace Glesity.Wasm.Sqlite;

public static partial class SqliteInfo
{
    [LibraryImport("sqlite3", EntryPoint = "sqlite3_libversion")]
    private static partial nint LibVersionPtr();

    public static string GetVersion()
        => Marshal.PtrToStringUTF8(LibVersionPtr()) ?? "unknown";
}