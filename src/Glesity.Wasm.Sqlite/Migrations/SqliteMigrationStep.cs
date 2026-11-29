using Glesity.Wasm.Data.Abstractions;

namespace Glesity.Wasm.Sqlite.Migrations;

public sealed class SqliteMigrationStep(
    SqliteDatabase database,
    string tableName,
    int fromVersion,
    int toVersion) : IMigrationStep
{
    private HashSet<string>? _existingColumns;

    public int FromVersion { get; } = fromVersion;
    public int ToVersion { get; } = toVersion;

    public void ExecuteSql(string sql)
    {
        database.Execute(sql);
        _existingColumns = null;
    }

    public void AddColumnIfMissing(string columnName, string columnDefinition)
    {
        var columns = GetExistingColumns();
        if (columns.Contains(columnName))
            return;

        database.Execute($"ALTER TABLE \"{tableName}\" ADD COLUMN \"{columnName}\" {columnDefinition};");
        columns.Add(columnName);
    }

    public void CreateIndexIfMissing(string indexName, string columnsSql, bool isUnique = false)
    {
        var uniqueSql = isUnique ? "UNIQUE " : string.Empty;
        database.Execute($"CREATE {uniqueSql}INDEX IF NOT EXISTS \"{indexName}\" ON \"{tableName}\" ({columnsSql});");
    }

    private HashSet<string> GetExistingColumns()
    {
        if (_existingColumns is not null)
            return _existingColumns;

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var stmt = database.Prepare($"PRAGMA table_info(\"{tableName}\");");
        while (stmt.Step())
        {
            var colName = stmt.GetString(1);
            if (!string.IsNullOrEmpty(colName))
                set.Add(colName);
        }

        _existingColumns = set;
        return set;
    }

    public static int GetTableVersion(SqliteDatabase database, string tableName)
    {
        database.Execute("""
            CREATE TABLE IF NOT EXISTS "_glesity_schema_migrations" (
                "table_name" TEXT PRIMARY KEY NOT NULL,
                "version" INTEGER NOT NULL
            );
            """);

        using var stmt = database.Prepare(
            "SELECT \"version\" FROM \"_glesity_schema_migrations\" WHERE \"table_name\" = ?1;");
        stmt.Bind(1, tableName);

        return stmt.Step() ? (int)stmt.GetInt64(0) : 0;
    }

    public static void SetTableVersion(SqliteDatabase database, string tableName, int version)
    {
        using var stmt = database.Prepare("""
            INSERT INTO "_glesity_schema_migrations" ("table_name", "version")
            VALUES (?1, ?2)
            ON CONFLICT("table_name") DO UPDATE SET "version" = excluded."version";
            """);
        stmt.Bind(1, tableName);
        stmt.Bind(2, version);
        stmt.ExecuteNonQuery();
    }
}