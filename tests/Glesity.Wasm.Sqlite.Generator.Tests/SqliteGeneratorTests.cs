using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Glesity.Wasm.Data.Abstractions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Glesity.Wasm.Sqlite.Generator.Tests;

public sealed class SqliteGeneratorTests
{
    [Fact]
    public void Generates_Valid_Compilable_Table_For_Record_And_Class()
    {
        const string source = """
            using System;
            using Glesity.Wasm.Data.Abstractions;

            namespace Demo;

            [DataEntity("ban_records")]
            public record BanRecord(
                [property: PrimaryKey(AutoIncrement = true)] long Id,
                [property: Index] Guid PlayerId,
                string Reason,
                DateTimeOffset? ExpiresAt,
                [property: Ignore] string? CachedNote = null
            );
            """;

        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .Cast<MetadataReference>()
            .ToList();

        references.Add(MetadataReference.CreateFromFile(typeof(SqliteDatabase).Assembly.Location));
        references.Add(MetadataReference.CreateFromFile(typeof(DataEntityAttribute).Assembly.Location));

        var compilation = CSharpCompilation.Create(
            "GeneratorTestAssembly",
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new SqliteGenerator();
        CSharpGeneratorDriver.Create(generator)
            .RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

        Assert.Empty(diagnostics);
        Assert.Empty(outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        var generatedCode = outputCompilation.SyntaxTrees
            .Single(t => t.FilePath.EndsWith("BanRecordTable.g.cs"))
            .ToString();

        Assert.Contains("ISqlRepository<global::Demo.BanRecord, long>", generatedCode);
        Assert.Contains("CREATE TABLE IF NOT EXISTS ban_records (id INTEGER PRIMARY KEY AUTOINCREMENT, player_id TEXT NOT NULL, reason TEXT NOT NULL, expires_at INTEGER);", generatedCode);
        Assert.Contains("CREATE INDEX IF NOT EXISTS idx_ban_records_player_id ON ban_records (player_id);", generatedCode);
        Assert.Contains("INSERT INTO ban_records (player_id, reason, expires_at) VALUES (?1, ?2, ?3);", generatedCode);
        Assert.Contains("FindById(long key)", generatedCode);
    }

    [Fact]
    public void Generator_Produces_Compilable_Code_For_Converters_Flatten_Json_Indices_And_Migrations()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using Glesity.Wasm.Data.Abstractions;
            using Glesity.Wasm.Sqlite;

            [assembly: ValueConverter(typeof(DemoPlugin.PlayerIdConverter))]
            [assembly: ValueConverter(typeof(DemoPlugin.WorldIdConverter))]

            namespace DemoPlugin;

            public sealed record FakePlayer(Guid Uuid, string Name);
            public sealed record FakeWorld(string Id);
            public readonly record struct BlockPos(int X, int Y, int Z);

            public readonly struct PlayerIdConverter : IValueConverter<FakePlayer, Guid>
            {
                public Guid ToProvider(FakePlayer value) => value.Uuid;
                public FakePlayer FromProvider(Guid value) => new(value, "Restored");
            }

            public readonly struct WorldIdConverter : IValueConverter<FakeWorld, string>
            {
                public string ToProvider(FakeWorld value) => value.Id;
                public FakeWorld FromProvider(string value) => new(value);
            }

            [JsonSerializable(typeof(List<string>))]
            public sealed class PluginJsonContext : JsonSerializerContext
            {
                public static PluginJsonContext Default { get; } = new();
                public PluginJsonContext() : base(new System.Text.Json.JsonSerializerOptions()) { }
                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => Options;
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) =>
                    Options.GetTypeInfo(type);
            }

            [DataEntity("player_homes")]
            public record PlayerHome(
                [property: PrimaryKey(AutoIncrement = true)] long Id,
                [property: Index] FakePlayer Owner,
                [property: Index] FakeWorld World,
                [property: Index(IsUnique = true)] string InviteCode,
                [property: Flatten] BlockPos Pos,
                [property: JsonColumn(typeof(PluginJsonContext))] List<string> Tags,
                [property: OrderBy(Descending = true)] long Rating
            );
            """;

        var (diagnostics, generatedTrees) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        var generatedCode = Assert.Single(generatedTrees);

        Assert.Contains("pos_x INTEGER NOT NULL, pos_y INTEGER NOT NULL, pos_z INTEGER NOT NULL", generatedCode);
        Assert.Contains("tags BLOB NOT NULL", generatedCode);

        Assert.Contains("default(global::DemoPlugin.PlayerIdConverter).ToProvider(", generatedCode);
        Assert.Contains("default(global::DemoPlugin.PlayerIdConverter).FromProvider(", generatedCode);
        Assert.Contains("default(global::DemoPlugin.WorldIdConverter).ToProvider(", generatedCode);

        Assert.Contains("public global::System.Collections.Generic.List<global::DemoPlugin.PlayerHome> ListByOwner(global::DemoPlugin.FakePlayer value)", generatedCode);
        Assert.Contains("public int DeleteByOwner(global::DemoPlugin.FakePlayer value)", generatedCode);
        Assert.Contains("public global::System.Collections.Generic.List<global::DemoPlugin.PlayerHome> ListByWorld(global::DemoPlugin.FakeWorld value)", generatedCode);
        Assert.Contains("public global::DemoPlugin.PlayerHome? FindByInviteCode(string value)", generatedCode);

        Assert.Contains("public global::System.Collections.Generic.List<global::DemoPlugin.PlayerHome> TopByRating(int limit)", generatedCode);
        Assert.Contains("ORDER BY rating DESC LIMIT ?1", generatedCode);

        Assert.Contains("new global::DemoPlugin.BlockPos(stmt.GetInt32(4), stmt.GetInt32(5), stmt.GetInt32(6))", generatedCode);

        Assert.Contains("public void Migrate(int targetVersion = 1,", generatedCode);
        Assert.Contains("step.AddColumnIfMissing(\"rating\", \"INTEGER NOT NULL DEFAULT 0\");", generatedCode);
    }

    [Fact]
    public void Generator_Supports_PropertyLevel_Converter_Override_And_Nullable_Flattened_Struct()
    {
        const string source = """
            using System;
            using Glesity.Wasm.Data.Abstractions;

            namespace OverrideTest;

            public readonly record struct CustomId(int Value);
            public readonly record struct Offset(int Dx, int Dz);

            public readonly struct CustomIdIntConverter : IValueConverter<CustomId, int>
            {
                public int ToProvider(CustomId value) => value.Value;
                public CustomId FromProvider(int value) => new(value);
            }

            [DataEntity("regions")]
            public record Region(
                [property: PrimaryKey, ValueConverter(typeof(CustomIdIntConverter))] CustomId Id,
                [property: Flatten(Prefix = "off")] Offset? Shift
            );
            """;

        var (diagnostics, generatedTrees) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        var generatedCode = Assert.Single(generatedTrees);

        Assert.Contains("id INTEGER PRIMARY KEY", generatedCode);
        Assert.Contains("off_dx INTEGER, off_dz INTEGER", generatedCode);
        Assert.Contains("public global::OverrideTest.Region? Find(global::OverrideTest.CustomId key)", generatedCode);
        Assert.Contains("default(global::OverrideTest.CustomIdIntConverter).ToProvider(key)", generatedCode);
        Assert.Contains("(stmt.IsNull(1) ? default(global::OverrideTest.Offset?) : new global::OverrideTest.Offset(", generatedCode);
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<string> GeneratedSources) RunGenerator(string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);

        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrWhiteSpace(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .Cast<MetadataReference>()
            .ToList();

        EnsureReference(references, typeof(DataEntityAttribute).Assembly);
        EnsureReference(references, typeof(SqliteDatabase).Assembly);
        EnsureReference(references, typeof(JsonSerializerContext).Assembly);

        var compilation = CSharpCompilation.Create(
            assemblyName: "GeneratorTestAssembly",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new SqliteGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var genDiagnostics);

        var allDiagnostics = genDiagnostics
            .AddRange(outputCompilation.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();

        var generatedSources = driver.GetRunResult()
            .GeneratedTrees
            .Select(t => t.GetText().ToString())
            .ToImmutableArray();

        return (allDiagnostics, generatedSources);
    }

    private static void EnsureReference(List<MetadataReference> references, System.Reflection.Assembly assembly)
    {
        if (!string.IsNullOrWhiteSpace(assembly.Location) &&
            references.All(r => !string.Equals(r.Display, assembly.Location, StringComparison.OrdinalIgnoreCase)))
        {
            references.Add(MetadataReference.CreateFromFile(assembly.Location));
        }
    }
}