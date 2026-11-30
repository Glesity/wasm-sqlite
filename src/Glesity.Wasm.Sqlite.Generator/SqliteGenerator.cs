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
    private const string ValueConverterAttributeName = "Glesity.Wasm.Data.Abstractions.ValueConverterAttribute";
    private const string DefaultValueConverterAttributeName = "Glesity.Wasm.Data.Abstractions.DefaultValueConverterAttribute";
    private const string FlattenAttributeName = "Glesity.Wasm.Data.Abstractions.FlattenAttribute";
    private const string JsonColumnAttributeName = "Glesity.Wasm.Data.Abstractions.JsonColumnAttribute";
    private const string OrderByAttributeName = "Glesity.Wasm.Data.Abstractions.OrderByAttribute";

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

    private static ImmutableDictionary<string, ConverterSpec> CollectDefaultConverters(Compilation compilation)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, ConverterSpec>();

        void ScanNamespace(INamespaceSymbol ns)
        {
            foreach (var type in ns.GetTypeMembers())
                ScanType(type);

            foreach (var childNs in ns.GetNamespaceMembers())
                ScanNamespace(childNs);
        }

        void ScanType(INamedTypeSymbol type)
        {
            foreach (var nested in type.GetTypeMembers())
                ScanType(nested);

            var hasDefaultAttr = type.GetAttributes().Any(a =>
                a.AttributeClass?.ToDisplayString() == DefaultValueConverterAttributeName);

            if (!hasDefaultAttr)
                return;

            var iface = type.AllInterfaces.FirstOrDefault(i =>
                i.IsGenericType &&
                i.Name == "IValueConverter" &&
                i.ContainingNamespace?.ToDisplayString() == "Glesity.Wasm.Data.Abstractions");

            if (iface is null || iface.TypeArguments.Length != 2)
                return;

            var modelType = iface.TypeArguments[0];
            var providerType = iface.TypeArguments[1];
            var modelKey = modelType.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            builder[modelKey] = new ConverterSpec(
                type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                modelKey,
                providerType.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(),
                providerType.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                    .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                type.IsValueType);
        }

        ScanNamespace(compilation.GlobalNamespace);
        return builder.ToImmutable();
    }

    private static ImmutableDictionary<string, ConverterSpec> ExtractConverters(ImmutableArray<AttributeData> attributes)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, ConverterSpec>();
        foreach (var attr in attributes)
        {
            if (attr.AttributeClass?.ToDisplayString() != ValueConverterAttributeName)
                continue;

            if (attr.ConstructorArguments.Length == 0 ||
                attr.ConstructorArguments[0].Value is not INamedTypeSymbol converterSymbol)
                continue;

            var iface = converterSymbol.AllInterfaces.FirstOrDefault(i =>
                i.IsGenericType &&
                i.Name == "IValueConverter" &&
                i.ContainingNamespace?.ToDisplayString() == "Glesity.Wasm.Data.Abstractions");

            if (iface is null || iface.TypeArguments.Length != 2)
                continue;

            var modelType = iface.TypeArguments[0];
            var providerType = iface.TypeArguments[1];
            var modelKey = modelType.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            builder[modelKey] = new ConverterSpec(
                converterSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                modelKey,
                providerType.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(),
                providerType.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                    .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                converterSymbol.IsValueType);
        }
        return builder.ToImmutable();
    }

    private static TableModel? ExtractTableModel(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol)
            return null;

        var entityAttr = ctx.Attributes.FirstOrDefault();
        var tableName = entityAttr?.ConstructorArguments.FirstOrDefault().Value as string;
        if (string.IsNullOrWhiteSpace(tableName))
            return null;

        var defaultConverters = CollectDefaultConverters(ctx.SemanticModel.Compilation);
        var assemblyConverters = ExtractConverters(ctx.SemanticModel.Compilation.Assembly.GetAttributes());
        var classConverters = ExtractConverters(typeSymbol.GetAttributes());
        var effectiveConverters = defaultConverters
            .SetItems(assemblyConverters)
            .SetItems(classConverters);

        var ctorParamsByName = new Dictionary<string, IParameterSymbol>(StringComparer.OrdinalIgnoreCase);
        foreach (var ctor in typeSymbol.InstanceConstructors)
        {
            if (ctor.IsImplicitlyDeclared || ctor.Parameters.Length == 0)
                continue;

            foreach (var param in ctor.Parameters)
                ctorParamsByName[param.Name] = param;
            break;
        }

        var properties = new List<PropertyModel>();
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
                allAttributes.AddRange(matchingParam.GetAttributes());

            var isIgnored = false;
            var isPk = false;
            var autoInc = false;
            var isUnique = false;
            var isFlatten = false;
            string? flattenPrefix = null;
            string? jsonContextFqn = null;
            var isOrderBy = false;
            var orderByDesc = true;
            string? colName = null;
            var propIndices = new List<(string? Name, bool IsUnique)>();
            var propConverters = ExtractConverters(allAttributes.ToImmutableArray());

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
                else if (attrName == FlattenAttributeName)
                {
                    isFlatten = true;
                    foreach (var named in attr.NamedArguments)
                    {
                        if (named.Key == "Prefix" && named.Value.Value is string p)
                            flattenPrefix = p;
                    }
                }
                else if (attrName == JsonColumnAttributeName)
                {
                    if (attr.ConstructorArguments.Length > 0 &&
                        attr.ConstructorArguments[0].Value is INamedTypeSymbol jsonCtxSymbol)
                    {
                        jsonContextFqn = jsonCtxSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    }
                }
                else if (attrName == OrderByAttributeName)
                {
                    isOrderBy = true;
                    foreach (var named in attr.NamedArguments)
                    {
                        if (named.Key == "Descending" && named.Value.Value is bool d)
                            orderByDesc = d;
                    }
                }
            }

            if (isIgnored)
                continue;

            var baseColName = colName ?? ToSnakeCase(member.Name);
            var (unwrappedType, isNullable) = UnwrapNullable(member.Type);
            var unwrappedFqn = unwrappedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            if (isFlatten && unwrappedType is INamedTypeSymbol structSymbol)
            {
                var prefix = string.IsNullOrWhiteSpace(flattenPrefix) ? baseColName : flattenPrefix!;
                var subMembers = GetFlattenableMembers(structSymbol);
                var subColumns = new List<FlattenedMemberModel>();
                var accessPrefix = isNullable ? $"{member.Name}.GetValueOrDefault()" : member.Name;

                foreach (var sub in subMembers)
                {
                    var (subUnwrapped, subNullable) = UnwrapNullable(sub.Type);
                    var subColName = $"{prefix}_{ToSnakeCase(sub.Name)}";
                    var colModel = new ColumnModel(
                        propertyName: $"{accessPrefix}.{sub.Name}",
                        columnName: subColName,
                        csharpType: sub.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        baseType: subUnwrapped.ToDisplayString(),
                        isNullable: isNullable || subNullable,
                        isPrimaryKey: false,
                        autoIncrement: false,
                        isUnique: false,
                        converter: null,
                        jsonContextFqn: null,
                        nullGuardExpr: isNullable ? $"{member.Name}.HasValue" : null);

                    columns.Add(colModel);
                    subColumns.Add(new FlattenedMemberModel(sub.Name, colModel));
                }

                properties.Add(new PropertyModel(
                    propertyName: member.Name,
                    csharpType: member.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    unwrappedCSharpType: unwrappedFqn,
                    isNullable: isNullable,
                    isPrimaryKey: false,
                    autoIncrement: false,
                    isFlatten: true,
                    flattenedMembers: new EquatableArray<FlattenedMemberModel>(subColumns.ToImmutableArray()),
                    singleColumn: null,
                    indices: EquatableArray<IndexModel>.Empty,
                    isOrderBy: false,
                    orderByDescending: true));
                continue;
            }

            ConverterSpec? converter = null;
            if (propConverters.TryGetValue(unwrappedFqn, out var propConv))
                converter = propConv;
            else if (effectiveConverters.TryGetValue(unwrappedFqn, out var scopeConv))
                converter = scopeConv;

            var storageBaseType = converter is not null
                ? converter.ProviderBaseType
                : jsonContextFqn is not null
                    ? "byte[]"
                    : unwrappedType.ToDisplayString();

            var propIndexModels = new List<IndexModel>();
            foreach (var (idxName, idxUnique) in propIndices)
            {
                var resolvedIdxName = !string.IsNullOrWhiteSpace(idxName)
                    ? idxName!
                    : $"idx_{tableName}_{baseColName}";
                var idxModel = new IndexModel(resolvedIdxName, baseColName, idxUnique);
                indices.Add(idxModel);
                propIndexModels.Add(idxModel);
            }

            var singleCol = new ColumnModel(
                propertyName: member.Name,
                columnName: baseColName,
                csharpType: member.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                baseType: storageBaseType,
                isNullable: isNullable,
                isPrimaryKey: isPk,
                autoIncrement: autoInc,
                isUnique: isUnique,
                converter: converter,
                jsonContextFqn: jsonContextFqn,
                nullGuardExpr: null);

            columns.Add(singleCol);
            properties.Add(new PropertyModel(
                propertyName: member.Name,
                csharpType: member.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                unwrappedCSharpType: unwrappedFqn,
                isNullable: isNullable,
                isPrimaryKey: isPk,
                autoIncrement: autoInc,
                isFlatten: false,
                flattenedMembers: EquatableArray<FlattenedMemberModel>.Empty,
                singleColumn: singleCol,
                indices: new EquatableArray<IndexModel>(propIndexModels.ToImmutableArray()),
                isOrderBy: isOrderBy,
                orderByDescending: orderByDesc));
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
            properties: new EquatableArray<PropertyModel>(properties.ToImmutableArray()),
            columns: new EquatableArray<ColumnModel>(columns.ToImmutableArray()),
            indices: new EquatableArray<IndexModel>(indices.ToImmutableArray()));
    }

    private static (ITypeSymbol Unwrapped, bool IsNullable) UnwrapNullable(ITypeSymbol type)
    {
        var isNullable = type.NullableAnnotation == NullableAnnotation.Annotated ||
                         type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableT)
            return (nullableT.TypeArguments[0], true);

        return (type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), isNullable);
    }

    private static List<(string Name, ITypeSymbol Type)> GetFlattenableMembers(INamedTypeSymbol structSymbol)
    {
        var result = new List<(string Name, ITypeSymbol Type)>();

        var primaryCtor = structSymbol.InstanceConstructors
            .FirstOrDefault(c => !c.IsImplicitlyDeclared && c.Parameters.Length > 0);

        if (primaryCtor is not null)
        {
            foreach (var p in primaryCtor.Parameters)
                result.Add((ToPascalCase(p.Name), p.Type));
            return result;
        }

        foreach (var member in structSymbol.GetMembers())
        {
            if (member is IPropertySymbol { IsStatic: false, DeclaredAccessibility: Accessibility.Public, GetMethod: not null } prop)
                result.Add((prop.Name, prop.Type));
            else if (member is IFieldSymbol { IsStatic: false, DeclaredAccessibility: Accessibility.Public } field)
                result.Add((field.Name, field.Type));
        }

        return result;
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
        var pkProp = model.Properties.AsImmutableArray().FirstOrDefault(p => p.IsPrimaryKey);
        var pkCol = pkProp?.SingleColumn;
        var allCols = model.Columns.AsImmutableArray();
        var insertCols = allCols.Where(c => !(c.IsPrimaryKey && c.AutoIncrement)).ToList();

        var ddlCols = string.Join(", ", allCols.Select(BuildColumnDdl));
        var allColNames = string.Join(", ", allCols.Select(c => c.ColumnName));
        var insertColNames = string.Join(", ", insertCols.Select(c => c.ColumnName));
        var insertParams = string.Join(", ", insertCols.Select((_, i) => $"?{i + 1}"));

        var interfaceClause = pkProp is not null
            ? $" : global::Glesity.Wasm.Data.Abstractions.ISqlRepository<{model.FullTypeName}, {pkProp.CSharpType}>"
            : string.Empty;

        sb.AppendLine($"public readonly struct {tableClassName}(global::Glesity.Wasm.Sqlite.SqliteDatabase db){interfaceClause}");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly global::Glesity.Wasm.Sqlite.SqliteDatabase _db = db;");
        sb.AppendLine();

        // EnsureCreated
        sb.AppendLine("    public void EnsureCreated()");
        sb.AppendLine("    {");
        sb.AppendLine($"        _db.Execute(\"CREATE TABLE IF NOT EXISTS {model.TableName} ({ddlCols});\");");
        foreach (var idx in model.Indices.AsImmutableArray())
        {
            var uniqueSql = idx.IsUnique ? "UNIQUE " : string.Empty;
            sb.AppendLine($"        _db.Execute(\"CREATE {uniqueSql}INDEX IF NOT EXISTS {idx.IndexName} ON {model.TableName} ({idx.ColumnName});\");");
        }
        sb.AppendLine("    }");
        sb.AppendLine();

        // Migrate
        sb.AppendLine("    public void Migrate(int targetVersion = 1, global::System.Action<global::Glesity.Wasm.Data.Abstractions.IMigrationStep>? customSteps = null)");
        sb.AppendLine("    {");
        sb.AppendLine("        EnsureCreated();");
        sb.AppendLine($"        var currentVersion = global::Glesity.Wasm.Sqlite.Migrations.SqliteMigrationStep.GetTableVersion(_db, \"{model.TableName}\");");
        sb.AppendLine("        if (currentVersion >= targetVersion) return;");
        sb.AppendLine("        var database = _db;");
        sb.AppendLine("        database.InTransaction(() =>");
        sb.AppendLine("        {");
        sb.AppendLine($"            var step = new global::Glesity.Wasm.Sqlite.Migrations.SqliteMigrationStep(database, \"{model.TableName}\", currentVersion, targetVersion);");
        foreach (var col in allCols)
        {
            if (col.IsPrimaryKey) continue;
            var colDef = BuildAlterColumnDef(col);
            sb.AppendLine($"            step.AddColumnIfMissing(\"{col.ColumnName}\", \"{colDef}\");");
        }
        foreach (var idx in model.Indices.AsImmutableArray())
        {
            var isUniqueStr = idx.IsUnique ? "true" : "false";
            sb.AppendLine($"            step.CreateIndexIfMissing(\"{idx.IndexName}\", \"{idx.ColumnName}\", {isUniqueStr});");
        }
        sb.AppendLine("            customSteps?.Invoke(step);");
        sb.AppendLine($"            global::Glesity.Wasm.Sqlite.Migrations.SqliteMigrationStep.SetTableVersion(database, \"{model.TableName}\", targetVersion);");
        sb.AppendLine("        });");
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

        // Upsert
        if (pkCol is not null)
        {
            var nonPkCols = allCols.Where(c => !c.IsPrimaryKey).ToList();
            if (!pkCol.AutoIncrement && nonPkCols.Count > 0)
            {
                var updateSet = string.Join(", ", nonPkCols.Select(c => $"{c.ColumnName} = excluded.{c.ColumnName}"));
                sb.AppendLine($"    public void Upsert({model.FullTypeName} entity)");
                sb.AppendLine("    {");
                sb.AppendLine($"        using var stmt = _db.Prepare(\"INSERT INTO {model.TableName} ({insertColNames}) VALUES ({insertParams}) ON CONFLICT({pkCol.ColumnName}) DO UPDATE SET {updateSet};\");");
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

        // InsertRange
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

        // Primary key queries
        if (pkProp is not null && pkCol is not null)
        {
            var pkBindExpr = GetConvertedExpr(pkCol, "key");

            sb.AppendLine($"    public {model.FullTypeName}? Find({pkProp.CSharpType} key)");
            sb.AppendLine("    {");
            sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT {allColNames} FROM {model.TableName} WHERE {pkCol.ColumnName} = ?1 LIMIT 1;\");");
            sb.AppendLine($"        stmt.Bind(1, {pkBindExpr});");
            sb.AppendLine("        return stmt.Step() ? ReadRow(stmt) : default;");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine($"    public bool Exists({pkProp.CSharpType} key)");
            sb.AppendLine("    {");
            sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT 1 FROM {model.TableName} WHERE {pkCol.ColumnName} = ?1 LIMIT 1;\");");
            sb.AppendLine($"        stmt.Bind(1, {pkBindExpr});");
            sb.AppendLine("        return stmt.Step();");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine($"    public bool Delete({pkProp.CSharpType} key)");
            sb.AppendLine("    {");
            sb.AppendLine($"        using var stmt = _db.Prepare(\"DELETE FROM {model.TableName} WHERE {pkCol.ColumnName} = ?1;\");");
            sb.AppendLine($"        stmt.Bind(1, {pkBindExpr}).ExecuteNonQuery();");
            sb.AppendLine("        return _db.Changes() > 0;");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine($"    public {model.FullTypeName}? FindBy{pkProp.PropertyName}({pkProp.CSharpType} key) => Find(key);");
            sb.AppendLine();

            sb.AppendLine($"    public bool DeleteBy{pkProp.PropertyName}({pkProp.CSharpType} key) => Delete(key);");
            sb.AppendLine();
            
            sb.AppendLine($"    public int DeleteRange(global::System.Collections.Generic.IEnumerable<{pkProp.CSharpType}> keys)");
            sb.AppendLine("    {");
            sb.AppendLine("        var deleted = 0;");
            sb.AppendLine("        var database = _db;");
            sb.AppendLine("        database.InTransaction(() =>");
            sb.AppendLine("        {");
            sb.AppendLine($"            using var stmt = database.Prepare(\"DELETE FROM {model.TableName} WHERE {pkCol.ColumnName} = ?1;\");");
            sb.AppendLine("            foreach (var key in keys)");
            sb.AppendLine("            {");
            sb.AppendLine($"                stmt.Bind(1, {pkBindExpr}).ExecuteNonQuery();");
            sb.AppendLine("                deleted += database.Changes();");
            sb.AppendLine("                stmt.Reset(clearBindings: true);");
            sb.AppendLine("            }");
            sb.AppendLine("        });");
            sb.AppendLine("        return deleted;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // Index queries: FindBy<Prop> / ListBy<Prop> / DeleteBy<Prop>
        foreach (var prop in model.Properties.AsImmutableArray())
        {
            var propIndices = prop.Indices.AsImmutableArray();
            if (prop.IsPrimaryKey || prop.SingleColumn is null || propIndices.Length == 0)
                continue;

            var col = prop.SingleColumn;
            var paramType = prop.UnwrappedCSharpType;
            var bindExpr = GetConvertedExpr(col, "value");
            var hasUniqueIndex = propIndices.Any(i => i.IsUnique);

            if (hasUniqueIndex)
            {
                sb.AppendLine($"    public {model.FullTypeName}? FindBy{prop.PropertyName}({paramType} value)");
                sb.AppendLine("    {");
                sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT {allColNames} FROM {model.TableName} WHERE {col.ColumnName} = ?1 LIMIT 1;\");");
                sb.AppendLine($"        stmt.Bind(1, {bindExpr});");
                sb.AppendLine("        return stmt.Step() ? ReadRow(stmt) : default;");
                sb.AppendLine("    }");
                sb.AppendLine();
            }

            sb.AppendLine($"    public global::System.Collections.Generic.List<{model.FullTypeName}> ListBy{prop.PropertyName}({paramType} value)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var list = new global::System.Collections.Generic.List<{model.FullTypeName}>();");
            sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT {allColNames} FROM {model.TableName} WHERE {col.ColumnName} = ?1;\");");
            sb.AppendLine($"        stmt.Bind(1, {bindExpr});");
            sb.AppendLine("        while (stmt.Step())");
            sb.AppendLine("            list.Add(ReadRow(stmt));");
            sb.AppendLine("        return list;");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.AppendLine($"    public int DeleteBy{prop.PropertyName}({paramType} value)");
            sb.AppendLine("    {");
            sb.AppendLine($"        using var stmt = _db.Prepare(\"DELETE FROM {model.TableName} WHERE {col.ColumnName} = ?1;\");");
            sb.AppendLine($"        stmt.Bind(1, {bindExpr}).ExecuteNonQuery();");
            sb.AppendLine("        return _db.Changes();");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // OrderBy queries: TopBy<Prop>(int limit)
        foreach (var prop in model.Properties.AsImmutableArray())
        {
            if (!prop.IsOrderBy || prop.SingleColumn is null)
                continue;

            var dir = prop.OrderByDescending ? "DESC" : "ASC";
            sb.AppendLine($"    public global::System.Collections.Generic.List<{model.FullTypeName}> TopBy{prop.PropertyName}(int limit)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var list = new global::System.Collections.Generic.List<{model.FullTypeName}>();");
            sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT {allColNames} FROM {model.TableName} ORDER BY {prop.SingleColumn.ColumnName} {dir} LIMIT ?1;\");");
            sb.AppendLine("        stmt.Bind(1, limit);");
            sb.AppendLine("        while (stmt.Step())");
            sb.AppendLine("            list.Add(ReadRow(stmt));");
            sb.AppendLine("        return list;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // All()
        sb.AppendLine($"    public global::System.Collections.Generic.List<{model.FullTypeName}> All()");
        sb.AppendLine("    {");
        sb.AppendLine($"        var list = new global::System.Collections.Generic.List<{model.FullTypeName}>();");
        sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT {allColNames} FROM {model.TableName};\");");
        sb.AppendLine("        while (stmt.Step())");
        sb.AppendLine("            list.Add(ReadRow(stmt));");
        sb.AppendLine("        return list;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Page(int offset, int limit)
        sb.AppendLine($"    public global::System.Collections.Generic.List<{model.FullTypeName}> Page(int offset, int limit)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var list = new global::System.Collections.Generic.List<{model.FullTypeName}>();");
        sb.AppendLine($"        using var stmt = _db.Prepare(\"SELECT {allColNames} FROM {model.TableName} LIMIT ?1 OFFSET ?2;\");");
        sb.AppendLine("        stmt.Bind(1, limit);");
        sb.AppendLine("        stmt.Bind(2, offset);");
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
        var colIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < allCols.Length; i++)
            colIndexMap[allCols[i].ColumnName] = i;

        var ctorArgs = string.Join(",\n            ", model.Properties.AsImmutableArray().Select(p => GeneratePropertyRead(p, colIndexMap)));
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

    private static string BuildColumnDdl(ColumnModel c)
    {
        var sqlType = MapSqlType(c.BaseType);
        var pkClause = c.IsPrimaryKey ? (c.AutoIncrement ? " PRIMARY KEY AUTOINCREMENT" : " PRIMARY KEY") : "";
        var nullClause = !c.IsPrimaryKey && !c.IsNullable ? " NOT NULL" : "";
        var uniqueClause = !c.IsPrimaryKey && c.IsUnique ? " UNIQUE" : "";
        return $"{c.ColumnName} {sqlType}{pkClause}{nullClause}{uniqueClause}";
    }

    private static string BuildAlterColumnDef(ColumnModel c)
    {
        var sqlType = MapSqlType(c.BaseType);
        if (c.IsNullable)
            return sqlType;

        var defaultVal = sqlType switch
        {
            "INTEGER" => "0",
            "REAL" => "0.0",
            "BLOB" => "X''",
            _ => "''"
        };
        return $"{sqlType} NOT NULL DEFAULT {defaultVal}";
    }

    private static void AppendBindCalls(StringBuilder sb, List<ColumnModel> cols, string varName, string indent)
    {
        for (int i = 0; i < cols.Count; i++)
        {
            var c = cols[i];
            var idx = i + 1;
            var accessExpr = $"{varName}.{c.PropertyName}";

            if (c.NullGuardExpr is not null)
            {
                var converted = GetConvertedExpr(c, accessExpr);
                sb.AppendLine($"{indent}if ({varName}.{c.NullGuardExpr}) stmt.Bind({idx}, {converted}); else stmt.BindNull({idx});");
            }
            else if (c.IsNullable)
            {
                var converted = GetConvertedExpr(c, $"v{idx}");
                sb.AppendLine($"{indent}if ({accessExpr} is {{ }} v{idx}) stmt.Bind({idx}, {converted}); else stmt.BindNull({idx});");
            }
            else
            {
                var converted = GetConvertedExpr(c, accessExpr);
                sb.AppendLine($"{indent}stmt.Bind({idx}, {converted});");
            }
        }
    }

    private static string GetConvertedExpr(ColumnModel col, string valueExpr)
    {
        if (col.Converter is not null)
        {
            var instanceExpr = col.Converter.IsValueType
                ? $"default({col.Converter.ConverterFqn})"
                : $"new {col.Converter.ConverterFqn}()";
            return $"{instanceExpr}.ToProvider({valueExpr})";
        }

        if (col.JsonContextFqn is not null)
            return $"global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes({valueExpr}, (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{col.CSharpType.TrimEnd('?')}>){col.JsonContextFqn}.Default.GetTypeInfo(typeof({col.CSharpType.TrimEnd('?')}))!)";

        return valueExpr;
    }

    private static string GeneratePropertyRead(PropertyModel prop, Dictionary<string, int> colIndexMap)
    {
        if (prop.IsFlatten)
        {
            var flattenedMembers = prop.FlattenedMembers.AsImmutableArray();
            var subArgs = string.Join(", ", flattenedMembers.Select(sub =>
            {
                var idx = colIndexMap[sub.Column.ColumnName];
                return GenerateSingleColumnRead(sub.Column, idx);
            }));

            if (prop.IsNullable)
            {
                var firstIdx = colIndexMap[flattenedMembers[0].Column.ColumnName];
                return $"(stmt.IsNull({firstIdx}) ? default({prop.CSharpType}) : new {prop.UnwrappedCSharpType}({subArgs}))";
            }

            return $"new {prop.UnwrappedCSharpType}({subArgs})";
        }

        var col = prop.SingleColumn!;
        var colIdx = colIndexMap[col.ColumnName];
        return GenerateSingleColumnRead(col, colIdx);
    }

    private static string GenerateSingleColumnRead(ColumnModel col, int index)
    {
        if (col.JsonContextFqn is not null)
        {
            var targetType = col.CSharpType.TrimEnd('?');
            var deserExpr = $"global::System.Text.Json.JsonSerializer.Deserialize<{targetType}>(stmt.GetBlob({index})!, (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{targetType}>){col.JsonContextFqn}.Default.GetTypeInfo(typeof({targetType}))!)!";
            return col.IsNullable ? $"(stmt.IsNull({index}) ? default : {deserExpr})" : deserExpr;
        }

        var rawExpr = col.BaseType switch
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

        string finalExpr;
        if (col.Converter is not null)
        {
            var instanceExpr = col.Converter.IsValueType
                ? $"default({col.Converter.ConverterFqn})"
                : $"new {col.Converter.ConverterFqn}()";
            finalExpr = $"{instanceExpr}.FromProvider({rawExpr})";
        }
        else
        {
            finalExpr = rawExpr;
        }

        return col.IsNullable ? $"(stmt.IsNull({index}) ? default : {finalExpr})" : finalExpr;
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

    private static string ToPascalCase(string name) =>
        string.IsNullOrEmpty(name) ? name : char.ToUpperInvariant(name[0]) + name.Substring(1);

    private sealed class ConverterSpec(
        string converterFqn,
        string modelFqn,
        string providerBaseType,
        string providerFqn,
        bool isValueType) : IEquatable<ConverterSpec>
    {
        public string ConverterFqn { get; } = converterFqn;
        public string ModelFqn { get; } = modelFqn;
        public string ProviderBaseType { get; } = providerBaseType;
        public string ProviderFqn { get; } = providerFqn;
        public bool IsValueType { get; } = isValueType;

        public bool Equals(ConverterSpec? other) =>
            other is not null &&
            ConverterFqn == other.ConverterFqn &&
            ModelFqn == other.ModelFqn &&
            ProviderBaseType == other.ProviderBaseType &&
            ProviderFqn == other.ProviderFqn &&
            IsValueType == other.IsValueType;

        public override bool Equals(object? obj) => obj is ConverterSpec other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = ConverterFqn.GetHashCode();
                hash = (hash * 397) ^ ModelFqn.GetHashCode();
                hash = (hash * 397) ^ ProviderBaseType.GetHashCode();
                hash = (hash * 397) ^ ProviderFqn.GetHashCode();
                hash = (hash * 397) ^ IsValueType.GetHashCode();
                return hash;
            }
        }
    }

    private sealed class TableModel(
        string? @namespace,
        string typeName,
        string fullTypeName,
        string tableName,
        EquatableArray<PropertyModel> properties,
        EquatableArray<ColumnModel> columns,
        EquatableArray<IndexModel> indices) : IEquatable<TableModel>
    {
        public string? Namespace { get; } = @namespace;
        public string TypeName { get; } = typeName;
        public string FullTypeName { get; } = fullTypeName;
        public string TableName { get; } = tableName;
        public EquatableArray<PropertyModel> Properties { get; } = properties;
        public EquatableArray<ColumnModel> Columns { get; } = columns;
        public EquatableArray<IndexModel> Indices { get; } = indices;

        public bool Equals(TableModel? other) =>
            other is not null &&
            Namespace == other.Namespace &&
            TypeName == other.TypeName &&
            FullTypeName == other.FullTypeName &&
            TableName == other.TableName &&
            Properties.Equals(other.Properties) &&
            Columns.Equals(other.Columns) &&
            Indices.Equals(other.Indices);

        public override bool Equals(object? obj) => obj is TableModel other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = Namespace?.GetHashCode() ?? 0;
                hash = (hash * 397) ^ TypeName.GetHashCode();
                hash = (hash * 397) ^ FullTypeName.GetHashCode();
                hash = (hash * 397) ^ TableName.GetHashCode();
                hash = (hash * 397) ^ Properties.GetHashCode();
                hash = (hash * 397) ^ Columns.GetHashCode();
                hash = (hash * 397) ^ Indices.GetHashCode();
                return hash;
            }
        }
    }

    private sealed class PropertyModel(
        string propertyName,
        string csharpType,
        string unwrappedCSharpType,
        bool isNullable,
        bool isPrimaryKey,
        bool autoIncrement,
        bool isFlatten,
        EquatableArray<FlattenedMemberModel> flattenedMembers,
        ColumnModel? singleColumn,
        EquatableArray<IndexModel> indices,
        bool isOrderBy,
        bool orderByDescending) : IEquatable<PropertyModel>
    {
        public string PropertyName { get; } = propertyName;
        public string CSharpType { get; } = csharpType;
        public string UnwrappedCSharpType { get; } = unwrappedCSharpType;
        public bool IsNullable { get; } = isNullable;
        public bool IsPrimaryKey { get; } = isPrimaryKey;
        public bool AutoIncrement { get; } = autoIncrement;
        public bool IsFlatten { get; } = isFlatten;
        public EquatableArray<FlattenedMemberModel> FlattenedMembers { get; } = flattenedMembers;
        public ColumnModel? SingleColumn { get; } = singleColumn;
        public EquatableArray<IndexModel> Indices { get; } = indices;
        public bool IsOrderBy { get; } = isOrderBy;
        public bool OrderByDescending { get; } = orderByDescending;

        public bool Equals(PropertyModel? other) =>
            other is not null &&
            PropertyName == other.PropertyName &&
            CSharpType == other.CSharpType &&
            UnwrappedCSharpType == other.UnwrappedCSharpType &&
            IsNullable == other.IsNullable &&
            IsPrimaryKey == other.IsPrimaryKey &&
            AutoIncrement == other.AutoIncrement &&
            IsFlatten == other.IsFlatten &&
            FlattenedMembers.Equals(other.FlattenedMembers) &&
            Equals(SingleColumn, other.SingleColumn) &&
            Indices.Equals(other.Indices) &&
            IsOrderBy == other.IsOrderBy &&
            OrderByDescending == other.OrderByDescending;

        public override bool Equals(object? obj) => obj is PropertyModel other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = PropertyName.GetHashCode();
                hash = (hash * 397) ^ CSharpType.GetHashCode();
                hash = (hash * 397) ^ UnwrappedCSharpType.GetHashCode();
                hash = (hash * 397) ^ IsNullable.GetHashCode();
                hash = (hash * 397) ^ IsPrimaryKey.GetHashCode();
                hash = (hash * 397) ^ AutoIncrement.GetHashCode();
                hash = (hash * 397) ^ IsFlatten.GetHashCode();
                hash = (hash * 397) ^ FlattenedMembers.GetHashCode();
                hash = (hash * 397) ^ (SingleColumn?.GetHashCode() ?? 0);
                hash = (hash * 397) ^ Indices.GetHashCode();
                hash = (hash * 397) ^ IsOrderBy.GetHashCode();
                hash = (hash * 397) ^ OrderByDescending.GetHashCode();
                return hash;
            }
        }
    }

    private sealed class FlattenedMemberModel(string memberName, ColumnModel column) : IEquatable<FlattenedMemberModel>
    {
        public string MemberName { get; } = memberName;
        public ColumnModel Column { get; } = column;

        public bool Equals(FlattenedMemberModel? other) =>
            other is not null &&
            MemberName == other.MemberName &&
            Column.Equals(other.Column);

        public override bool Equals(object? obj) => obj is FlattenedMemberModel other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                return (MemberName.GetHashCode() * 397) ^ Column.GetHashCode();
            }
        }
    }

    private sealed class ColumnModel(
        string propertyName,
        string columnName,
        string csharpType,
        string baseType,
        bool isNullable,
        bool isPrimaryKey,
        bool autoIncrement,
        bool isUnique,
        ConverterSpec? converter,
        string? jsonContextFqn,
        string? nullGuardExpr) : IEquatable<ColumnModel>
    {
        public string PropertyName { get; } = propertyName;
        public string ColumnName { get; } = columnName;
        public string CSharpType { get; } = csharpType;
        public string BaseType { get; } = baseType;
        public bool IsNullable { get; } = isNullable;
        public bool IsPrimaryKey { get; } = isPrimaryKey;
        public bool AutoIncrement { get; } = autoIncrement;
        public bool IsUnique { get; } = isUnique;
        public ConverterSpec? Converter { get; } = converter;
        public string? JsonContextFqn { get; } = jsonContextFqn;
        public string? NullGuardExpr { get; } = nullGuardExpr;

        public bool Equals(ColumnModel? other) =>
            other is not null &&
            PropertyName == other.PropertyName &&
            ColumnName == other.ColumnName &&
            CSharpType == other.CSharpType &&
            BaseType == other.BaseType &&
            IsNullable == other.IsNullable &&
            IsPrimaryKey == other.IsPrimaryKey &&
            AutoIncrement == other.AutoIncrement &&
            IsUnique == other.IsUnique &&
            Equals(Converter, other.Converter) &&
            JsonContextFqn == other.JsonContextFqn &&
            NullGuardExpr == other.NullGuardExpr;

        public override bool Equals(object? obj) => obj is ColumnModel other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = PropertyName.GetHashCode();
                hash = (hash * 397) ^ ColumnName.GetHashCode();
                hash = (hash * 397) ^ CSharpType.GetHashCode();
                hash = (hash * 397) ^ BaseType.GetHashCode();
                hash = (hash * 397) ^ IsNullable.GetHashCode();
                hash = (hash * 397) ^ IsPrimaryKey.GetHashCode();
                hash = (hash * 397) ^ AutoIncrement.GetHashCode();
                hash = (hash * 397) ^ IsUnique.GetHashCode();
                hash = (hash * 397) ^ (Converter?.GetHashCode() ?? 0);
                hash = (hash * 397) ^ (JsonContextFqn?.GetHashCode() ?? 0);
                hash = (hash * 397) ^ (NullGuardExpr?.GetHashCode() ?? 0);
                return hash;
            }
        }
    }

    private sealed class IndexModel(string indexName, string columnName, bool isUnique) : IEquatable<IndexModel>
    {
        public string IndexName { get; } = indexName;
        public string ColumnName { get; } = columnName;
        public bool IsUnique { get; } = isUnique;

        public bool Equals(IndexModel? other) =>
            other is not null &&
            IndexName == other.IndexName &&
            ColumnName == other.ColumnName &&
            IsUnique == other.IsUnique;

        public override bool Equals(object? obj) => obj is IndexModel other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = IndexName.GetHashCode();
                hash = (hash * 397) ^ ColumnName.GetHashCode();
                hash = (hash * 397) ^ IsUnique.GetHashCode();
                return hash;
            }
        }
    }

    private readonly struct EquatableArray<T>(ImmutableArray<T> array) : IEquatable<EquatableArray<T>>
        where T : IEquatable<T>
    {
        public static readonly EquatableArray<T> Empty = new(ImmutableArray<T>.Empty);
        private readonly ImmutableArray<T> _array = array;

        public ImmutableArray<T> AsImmutableArray() => _array.IsDefault ? ImmutableArray<T>.Empty : _array;

        public bool Equals(EquatableArray<T> other) =>
            AsImmutableArray().SequenceEqual(other.AsImmutableArray());

        public override bool Equals(object? obj) =>
            obj is EquatableArray<T> other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = 17;
                foreach (var item in AsImmutableArray())
                    hash = hash * 31 + (item?.GetHashCode() ?? 0);
                return hash;
            }
        }
    }
}