using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Glesity.Wasm.Sqlite.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class SqliteGenerator : IIncrementalGenerator
{
    private const string DataEntityAttributeName = "Glesity.Wasm.Data.Abstractions.DataEntityAttribute";
    private const string PrimaryKeyAttributeName = "Glesity.Wasm.Data.Abstractions.PrimaryKeyAttribute";
    private const string ColumnAttributeName = "Glesity.Wasm.Data.Abstractions.ColumnAttribute";
    private const string IndexAttributeName = "Glesity.Wasm.Data.Abstractions.IndexAttribute";
    private const string IgnoreAttributeName = "Glesity.Wasm.Data.Abstractions.IgnoreAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var tableDeclarations = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                DataEntityAttributeName,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, _) => ExtractTableModel(ctx))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(tableDeclarations, static (spc, model) =>
        {
            if (model is null) return;
            spc.AddSource($"{model.TypeName}Table.g.cs", GenerateTableCode(model));
        });
    }

    private static TableModel? ExtractTableModel(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol)
            return null;

        var entityAttr = ctx.Attributes.FirstOrDefault();
        var tableName = entityAttr?.ConstructorArguments.FirstOrDefault().Value as string;
        if (string.IsNullOrWhiteSpace(tableName))
            return null;

        var ctorParamsByName = new Dictionary<string, IParameterSymbol>(StringComparer.OrdinalIgnoreCase);
        foreach (var ctor in typeSymbol.InstanceConstructors)
        {
            if (ctor.IsImplicitlyDeclared || ctor.Parameters.Length == 0)
                continue;

            foreach (var param in ctor.Parameters)
            {
                ctorParamsByName.Add(param.Name, param);
            }
            break;
        }

        var columns = new List<ColumnModel>();
        var indices = new List<IndexModel>();

        foreach (var member in typeSymbol.GetMembers().OfType<IPropertySymbol>())
        {
            if (member.IsStatic || member.IsImplicitlyDeclared || member.GetMethod is null)
                continue;

            if (member.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                continue;

            var allAttributes = new List<AttributeData>(member.GetAttributes());
            if (ctorParamsByName.TryGetValue(member.Name, out var matchingParam))
            {
                allAttributes.AddRange(matchingParam.GetAttributes());
            }

            var isIgnored = false;
            var isPk = false;
            var autoInc = false;
            var isUnique = false;
            string? colName = null;
            var propIndices = new List<(string? Name, bool IsUnique)>();

            foreach (var attr in allAttributes)
            {
                var attrName = attr.AttributeClass?.ToDisplayString();
                if (attrName == IgnoreAttributeName)
                {
                    isIgnored = true;
                    break;
                }

                if (attrName == PrimaryKeyAttributeName)
                {
                    isPk = true;
                    foreach (var named in attr.NamedArguments)
                    {
                        if (named.Key == "AutoIncrement" && named.Value.Value is bool b)
                            autoInc = b;
                    }
                }
                else if (attrName == ColumnAttributeName)
                {
                    colName = attr.ConstructorArguments.FirstOrDefault().Value as string;
                    foreach (var named in attr.NamedArguments)
                    {
                        if (named.Key == "IsUnique" && named.Value.Value is bool u)
                            isUnique = u;
                    }
                }
                else if (attrName == IndexAttributeName)
                {
                    var idxName = attr.ConstructorArguments.Length > 0
                        ? attr.ConstructorArguments[0].Value as string
                        : null;
                    var idxUnique = false;
                    foreach (var named in attr.NamedArguments)
                    {
                        if (named.Key == "IsUnique" && named.Value.Value is bool u)
                            idxUnique = u;
                    }
                    propIndices.Add((idxName, idxUnique));
                }
            }

            if (isIgnored)
                continue;

            colName ??= ToSnakeCase(member.Name);

            foreach (var (idxName, idxUnique) in propIndices)
            {
                var resolvedIdxName = !string.IsNullOrWhiteSpace(idxName)
                    ? idxName!
                    : $"idx_{tableName}_{colName}";
                indices.Add(new IndexModel(resolvedIdxName, colName, idxUnique));
            }

            var baseTypeSymbol = member.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            var isNullable = member.NullableAnnotation == NullableAnnotation.Annotated ||
                             member.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;

            if (member.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableT)
                baseTypeSymbol = nullableT.TypeArguments[0];

            columns.Add(new ColumnModel(
                propertyName: member.Name,
                columnName: colName,
                csharpType: member.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                baseType: baseTypeSymbol.ToDisplayString(),
                isNullable: isNullable,
                isPrimaryKey: isPk,
                autoIncrement: autoInc,
                isUnique: isUnique));
        }

        if (columns.Count == 0)
            return null;

        return new TableModel(
            @namespace: typeSymbol.ContainingNamespace.IsGlobalNamespace
                ? null
                : typeSymbol.ContainingNamespace.ToDisplayString(),
            typeName: typeSymbol.Name,
            fullTypeName: typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            tableName: tableName!,
            columns: columns.ToImmutableArray(),
            indices: indices.ToImmutableArray());
    }

    private static string GenerateTableCode(TableModel model)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (model.Namespace is not null)
        {
            sb.AppendLine($"namespace {model.Namespace};");
            sb.AppendLine();
        }

        var tableClassName = $"{model.TypeName}Table";
        var pk = model.Columns.FirstOrDefault(c => c.IsPrimaryKey);
        var insertCols = model.Columns.Where(c => !(c.IsPrimaryKey && c.AutoIncrement)).ToList();

        var ddlCols = string.Join(", ", model.Columns.Select(c =>
        {
            var sqlType = MapSqlType(c.BaseType);
            var pkClause = c.IsPrimaryKey ? (c.AutoIncrement ? " PRIMARY KEY AUTOINCREMENT" : " PRIMARY KEY") : "";
            var nullClause = !c.IsPrimaryKey && !c.IsNullable ? " NOT NULL" : "";
            var uniqueClause = !c.IsPrimaryKey && c.IsUnique ? " UNIQUE" : "";
            return $"{c.ColumnName} {sqlType}{pkClause}{nullClause}{uniqueClause}";
        }));

        var allColNames = string.Join(", ", model.Columns.Select(c => c.ColumnName));
        var insertColNames = string.Join(", ", insertCols.Select(c => c.ColumnName));
        var insertParams = string.Join(", ", insertCols.Select((_, i) => $"?{i + 1}"));

        var interfaceClause = pk is not null
            ? $" : global::Glesity.Wasm.Data.Abstractions.ISqlRepository<{model.FullTypeName}, {pk.CSharpType}>"
            : string.Empty;

        sb.AppendLine($"public readonly struct {tableClassName}(global::Glesity.Wasm.Sqlite.SqliteDatabase db){interfaceClause}");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly global::Glesity.Wasm.Sqlite.SqliteDatabase _db = db;");
        sb.AppendLine();

        // EnsureCreated
        sb.AppendLine("    public void EnsureCreated()");
        sb.AppendLine("    {");
        sb.AppendLine($"        _db.Execute(\"CREATE TABLE IF NOT EXISTS {model.TableName} ({ddlCols});\");");
        foreach (var idx in model.Indices)
        {
            var uniqueSql = idx.IsUnique ? "UNIQUE " : string.Empty;
            sb.AppendLine($"        _db.Execute(\"CREATE {uniqueSql}INDEX IF NOT EXISTS {idx.IndexName} ON {model.TableName} ({idx.ColumnName});\");");
        }
        sb.AppendLine("    }");
        sb.AppendLine();

        // Insert
        sb.AppendLine($"    public void Insert({model.FullTypeName} entity)");
        sb.AppendLine("    {");
        sb.AppendLine($"        using var stmt = _db.Prepare(\"INSERT INTO {model.TableName} ({insertColNames}) VALUES ({insertParams});\");");
        AppendBindCalls(sb, insertCols, "entity", "        ");
        sb.AppendLine("        stmt.ExecuteNonQuery();");
        sb.AppendLine("    }");
        sb.AppendLine();

        // InsertIgnore
        sb.AppendLine($"    public void InsertIgnore({model.FullTypeName} entity)");
        sb.AppendLine("    {");
        sb.AppendLine($"        using var stmt = _db.Prepare(\"INSERT OR IGNORE INTO {model.TableName} ({insertColNames}) VALUES ({insertParams});\");");
        AppendBindCalls(sb, insertCols, "entity", "        ");
        sb.AppendLine("        stmt.ExecuteNonQuery();");
        sb.AppendLine("    }");
        sb.AppendLine();

        if (pk is not null)
        {
            var nonPkCols = model.Columns.Where(c => !c.IsPrimaryKey).ToList();
            if (!pk.AutoIncrement && nonPkCols.Count > 0)
            {
                var updateSet = string.Join(", ", nonPkCols.Select(c => $"{c.ColumnName} = excluded.{c.ColumnName}"));
                sb.AppendLine($"    public void Upsert({model.FullTypeName} entity)");
                sb.AppendLine("    {");
                sb.AppendLine($"        using var stmt = _db.Prepare(\"INSERT INTO {model.TableName} ({insertColNames}) VALUES ({insertParams}) ON CONFLICT({pk.ColumnName}) DO UPDATE SET {updateSet};\");");
                AppendBindCalls(sb, insertCols, "entity", "        ");
                sb.AppendLine("        stmt.ExecuteNonQuery();");
                sb.AppendLine("    }");
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine($"    public void Upsert({model.FullTypeName} entity)");
                sb.AppendLine("    {");
                sb.AppendLine($"        using var stmt = _db.Prepare(\"INSERT OR REPLACE INTO {model.TableName} ({insertColNames}) VALUES ({insertParams});\");");
                AppendBindCalls(sb, insertCols, "entity", "        ");
                sb.AppendLine("        stmt.ExecuteNonQuery();");
                sb.AppendLine("    }");
                sb.AppendLine();
            }
        }

        sb.AppendLine($"    public void InsertRange(global::System.Collections.Generic.IEnumerable<{model.FullTypeName}> entities)");
        sb.AppendLine("    {");
        sb.AppendLine("        var database = _db;");
        sb.AppendLine("        database.InTransaction(() =>");
        sb.AppendLine("        {");
        sb.AppendLine($"            using var stmt = database.Prepare(\"INSERT INTO {model.TableName} ({insertColNames}) VALUES ({insertParams});\");");
        sb.AppendLine("            foreach (var entity in entities)");
        sb.AppendLine("            {");
        AppendBindCalls(sb, insertCols, "entity", "                ");
        sb.AppendLine("                stmt.ExecuteNonQuery();");
        sb.AppendLine("                stmt.Reset(clearBindings: true);");
        sb.AppendLine("            }");
        sb.AppendLine("        });");
        sb.AppendLine("    }");
        sb.AppendLine();

        // ISqlRepository<TEntity, TKey> + FindBy / DeleteBy
        if (pk is not null)
        {
            sb.AppendLine($"    public {model.FullTypeName}? Find({pk.CSharpType} key)");
            sb.AppendLine("    {");
            sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT {allColNames} FROM {model.TableName} WHERE {pk.ColumnName} = ?1 LIMIT 1;\");");
            sb.AppendLine("        stmt.Bind(1, key);");
            sb.AppendLine("        return stmt.Step() ? ReadRow(stmt) : default;");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine($"    public bool Exists({pk.CSharpType} key)");
            sb.AppendLine("    {");
            sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT 1 FROM {model.TableName} WHERE {pk.ColumnName} = ?1 LIMIT 1;\");");
            sb.AppendLine("        stmt.Bind(1, key);");
            sb.AppendLine("        return stmt.Step();");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine($"    public bool Delete({pk.CSharpType} key)");
            sb.AppendLine("    {");
            sb.AppendLine($"        using var stmt = _db.Prepare(\"DELETE FROM {model.TableName} WHERE {pk.ColumnName} = ?1;\");");
            sb.AppendLine("        stmt.Bind(1, key).ExecuteNonQuery();");
            sb.AppendLine("        return _db.Changes() > 0;");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine($"    public {model.FullTypeName}? FindBy{pk.PropertyName}({pk.CSharpType} key) => Find(key);");
            sb.AppendLine();

            sb.AppendLine($"    public bool DeleteBy{pk.PropertyName}({pk.CSharpType} key) => Delete(key);");
            sb.AppendLine();
        }

        // All() — List<T>
        sb.AppendLine($"    public global::System.Collections.Generic.List<{model.FullTypeName}> All()");
        sb.AppendLine("    {");
        sb.AppendLine($"        var list = new global::System.Collections.Generic.List<{model.FullTypeName}>();");
        sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT {allColNames} FROM {model.TableName};\");");
        sb.AppendLine("        while (stmt.Step())");
        sb.AppendLine("            list.Add(ReadRow(stmt));");
        sb.AppendLine("        return list;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Count()
        sb.AppendLine("    public long Count()");
        sb.AppendLine("    {");
        sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT COUNT(*) FROM {model.TableName};\");");
        sb.AppendLine("        return stmt.Step() ? stmt.GetInt64(0) : 0;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // ReadRow
        sb.AppendLine($"    private static {model.FullTypeName} ReadRow(global::Glesity.Wasm.Sqlite.SqliteStatement stmt)");
        sb.AppendLine("    {");
        var ctorArgs = string.Join(",\n            ", model.Columns.Select((c, i) => GenerateColumnRead(c, i)));
        sb.AppendLine($"        return new {model.FullTypeName}(\n            {ctorArgs});");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        sb.AppendLine($"public static class {model.TypeName}DatabaseExtensions");
        sb.AppendLine("{");
        sb.AppendLine($"    public static {tableClassName} {model.TypeName}s(this global::Glesity.Wasm.Sqlite.SqliteDatabase db) => new(db);");
        sb.AppendLine("}");

        return sb.ToString();
    }

    private static void AppendBindCalls(StringBuilder sb, List<ColumnModel> cols, string varName, string indent)
    {
        for (int i = 0; i < cols.Count; i++)
        {
            var c = cols[i];
            var idx = i + 1;
            if (c.IsNullable)
                sb.AppendLine($"{indent}if ({varName}.{c.PropertyName} is {{ }} v{idx}) stmt.Bind({idx}, v{idx}); else stmt.BindNull({idx});");
            else
                sb.AppendLine($"{indent}stmt.Bind({idx}, {varName}.{c.PropertyName});");
        }
    }

    private static string GenerateColumnRead(ColumnModel col, int index)
    {
        var expr = col.BaseType switch
        {
            "string" => $"stmt.GetString({index})!",
            "long" or "System.Int64" => $"stmt.GetInt64({index})",
            "int" or "System.Int32" => $"stmt.GetInt32({index})",
            "bool" or "System.Boolean" => $"stmt.GetBoolean({index})",
            "double" or "System.Double" => $"stmt.GetDouble({index})",
            "System.Guid" => $"stmt.GetGuid({index})",
            "System.DateTimeOffset" => $"stmt.GetDateTimeOffset({index})",
            "byte[]" => $"stmt.GetBlob({index})!",
            _ => $"stmt.GetString({index})!"
        };

        return col.IsNullable ? $"(stmt.IsNull({index}) ? default : {expr})" : expr;
    }

    private static string MapSqlType(string baseType) => baseType switch
    {
        "long" or "System.Int64" or "int" or "System.Int32" or "bool" or "System.Boolean" or "System.DateTimeOffset" => "INTEGER",
        "double" or "System.Double" or "float" or "System.Single" => "REAL",
        "byte[]" => "BLOB",
        _ => "TEXT"
    };

    private static string ToSnakeCase(string name)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private sealed class TableModel(
        string? @namespace,
        string typeName,
        string fullTypeName,
        string tableName,
        ImmutableArray<ColumnModel> columns,
        ImmutableArray<IndexModel> indices)
    {
        public string? Namespace = @namespace;
        public string TypeName = typeName;
        public string FullTypeName = fullTypeName;
        public string TableName = tableName;
        public ImmutableArray<ColumnModel> Columns = columns;
        public ImmutableArray<IndexModel> Indices = indices;
    }

    private sealed class ColumnModel(
        string propertyName,
        string columnName,
        string csharpType,
        string baseType,
        bool isNullable,
        bool isPrimaryKey,
        bool autoIncrement,
        bool isUnique)
    {
        public string PropertyName = propertyName;
        public string ColumnName = columnName;
        public string CSharpType = csharpType;
        public string BaseType = baseType;
        public bool IsNullable = isNullable;
        public bool IsPrimaryKey = isPrimaryKey;
        public bool AutoIncrement = autoIncrement;
        public bool IsUnique = isUnique;
    }

    private sealed class IndexModel(string indexName, string columnName, bool isUnique)
    {
        public string IndexName = indexName;
        public string ColumnName = columnName;
        public bool IsUnique = isUnique;
    }
}