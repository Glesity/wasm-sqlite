namespace Glesity.Wasm.Sqlite;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class SqlTableAttribute(string tableName) : Attribute
{
    public string TableName { get; } = tableName;
}

[AttributeUsage(AttributeTargets.Property)]
public sealed class SqlPrimaryKeyAttribute : Attribute
{
    public bool AutoIncrement { get; set; }
}

[AttributeUsage(AttributeTargets.Property)]
public sealed class SqlColumnAttribute(string columnName) : Attribute
{
    public string ColumnName { get; } = columnName;
}

[AttributeUsage(AttributeTargets.Property)]
public sealed class SqlIgnoreAttribute : Attribute;