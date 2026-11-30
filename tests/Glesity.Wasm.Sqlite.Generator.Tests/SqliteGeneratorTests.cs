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

        var (diagnostics, generatedTrees) = RunGenerator(source);

        Assert.Empty(diagnostics);
        var generatedCode = Assert.Single(generatedTrees);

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

        Assert.Empty(diagnostics);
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

        Assert.Empty(diagnostics);
        var generatedCode = Assert.Single(generatedTrees);

        Assert.Contains("id INTEGER PRIMARY KEY", generatedCode);
        Assert.Contains("off_dx INTEGER, off_dz INTEGER", generatedCode);
        Assert.Contains("public global::OverrideTest.Region? Find(global::OverrideTest.CustomId key)", generatedCode);
        Assert.Contains("default(global::OverrideTest.CustomIdIntConverter).ToProvider(key)", generatedCode);
        Assert.Contains("(stmt.IsNull(1) ? default(global::OverrideTest.Offset?) : new global::OverrideTest.Offset(", generatedCode);
    }

    [Fact]
    public void Generator_Supports_DefaultValueConverter_For_Class_And_Struct_And_Precedence()
    {
        const string source = """
            using System;
            using Glesity.Wasm.Data.Abstractions;

            namespace DefaultConverterTest;

            public readonly record struct WorldKey(string Name);
            public readonly record struct StructToken(long Raw);

            [DefaultValueConverter]
            public sealed class ClassWorldKeyConverter : IValueConverter<WorldKey, string>
            {
                public string ToProvider(WorldKey model) => model.Name;
                public WorldKey FromProvider(string provider) => new(provider);
            }

            [DefaultValueConverter]
            public readonly struct StructTokenConverter : IValueConverter<StructToken, long>
            {
                public long ToProvider(StructToken model) => model.Raw;
                public StructToken FromProvider(long provider) => new(provider);
            }

            public sealed class EntityOverrideWorldKeyConverter : IValueConverter<WorldKey, string>
            {
                public string ToProvider(WorldKey model) => "ent:" + model.Name;
                public WorldKey FromProvider(string provider) => new(provider);
            }

            public sealed class PropOverrideWorldKeyConverter : IValueConverter<WorldKey, string>
            {
                public string ToProvider(WorldKey model) => "prop:" + model.Name;
                public WorldKey FromProvider(string provider) => new(provider);
            }

            [DataEntity("default_conv_items")]
            public record DefaultConvItem(
                [property: PrimaryKey] StructToken Id,
                WorldKey DefaultWorld,
                [property: ValueConverter(typeof(PropOverrideWorldKeyConverter))] WorldKey OverriddenWorld
            );

            [DataEntity("entity_conv_items")]
            [ValueConverter(typeof(EntityOverrideWorldKeyConverter))]
            public record EntityConvItem(
                [property: PrimaryKey] long Id,
                WorldKey World
            );
            """;

        var (diagnostics, generatedTrees) = RunGenerator(source);

        Assert.Empty(diagnostics);
        Assert.Equal(2, generatedTrees.Length);

        var defaultItemCode = generatedTrees.Single(t => t.Contains("DefaultConvItemTable"));
        // Struct converter uses default(...)
        Assert.Contains("default(global::DefaultConverterTest.StructTokenConverter).ToProvider(", defaultItemCode);
        // Class converter uses new ...() without CS8602 warning
        Assert.Contains("new global::DefaultConverterTest.ClassWorldKeyConverter().ToProvider(entity.DefaultWorld)", defaultItemCode);
        Assert.Contains("new global::DefaultConverterTest.ClassWorldKeyConverter().FromProvider(", defaultItemCode);
        // Property-level converter overrides [DefaultValueConverter]
        Assert.Contains("new global::DefaultConverterTest.PropOverrideWorldKeyConverter().ToProvider(entity.OverriddenWorld)", defaultItemCode);

        var entityItemCode = generatedTrees.Single(t => t.Contains("EntityConvItemTable"));
        // Class-level converter overrides [DefaultValueConverter]
        Assert.Contains("new global::DefaultConverterTest.EntityOverrideWorldKeyConverter().ToProvider(entity.World)", entityItemCode);
    }

    [Fact]
    public void Generator_Emits_Upsert_OnConflict_Unique_Columns_And_Ascending_OrderBy()
    {
        const string source = """
            using System;
            using Glesity.Wasm.Data.Abstractions;

            namespace SqlFeaturesTest;

            [DataEntity("leaderboard_entries")]
            public record LeaderboardEntry(
                [property: PrimaryKey] string PlayerSlug,
                [property: Column("invite_token", IsUnique = true)] string Token,
                [property: OrderBy(Descending = false)] int Rank,
                double? OptionalScore
            );
            """;

        var (diagnostics, generatedTrees) = RunGenerator(source);

        Assert.Empty(diagnostics);
        var generatedCode = Assert.Single(generatedTrees);

        // Unique column constraint in DDL
        Assert.Contains("CREATE TABLE IF NOT EXISTS leaderboard_entries (player_slug TEXT PRIMARY KEY, invite_token TEXT NOT NULL UNIQUE, rank INTEGER NOT NULL, optional_score REAL);", generatedCode);

        // Non-autoincrement PK generates ON CONFLICT(...) DO UPDATE SET ...
        Assert.Contains("ON CONFLICT(player_slug) DO UPDATE SET invite_token = excluded.invite_token, rank = excluded.rank, optional_score = excluded.optional_score;", generatedCode);

        // Ascending OrderBy
        Assert.Contains("public global::System.Collections.Generic.List<global::SqlFeaturesTest.LeaderboardEntry> TopByRank(int limit)", generatedCode);
        Assert.Contains("ORDER BY rank ASC LIMIT ?1;", generatedCode);
    }

    [Fact]
    public void Generator_Caches_Unchanged_Entity_Across_Incremental_Runs()
    {
        const string source = """
            using Glesity.Wasm.Data.Abstractions;

            namespace CachingTest;

            [DataEntity("items")]
            public record Item([property: PrimaryKey] int Id, string Title);
            """;

        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var compilation = CreateCompilation([syntaxTree]);

        var generator = new SqliteGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(
                disabledOutputs: IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));

        // First run
        driver = driver.RunGenerators(compilation);

        // Second run with unrelated syntax tree added
        var unrelatedTree = CSharpSyntaxTree.ParseText("namespace Other { public class Helper { } }");
        var updatedCompilation = compilation.AddSyntaxTrees(unrelatedTree);
        driver = driver.RunGenerators(updatedCompilation);

        var runResult = driver.GetRunResult().Results.Single();
        var outputSteps = runResult.TrackedOutputSteps.SelectMany(kvp => kvp.Value).ToList();

        Assert.NotEmpty(outputSteps);
        Assert.All(outputSteps, step =>
            Assert.All(step.Outputs, output =>
                Assert.True(output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged)));
    }

    [Fact]
    public void Generator_Emits_Pagination_And_Batch_DeleteRange_Methods()
    {
        const string source = """
            using System;
            using Glesity.Wasm.Data.Abstractions;

            namespace BatchAndPagingTest;

            [DataEntity("player_sessions")]
            public record PlayerSession(
                [property: PrimaryKey] Guid SessionId,
                string ServerName,
                long ConnectedAt
            );

            [DataEntity("event_stream")]
            public record EventStreamEntry(
                string EventType,
                string Payload
            );
            """;

        var (diagnostics, generatedTrees) = RunGenerator(source);

        Assert.Empty(diagnostics);
        Assert.Equal(2, generatedTrees.Length);

        var sessionCode = generatedTrees.Single(t => t.Contains("PlayerSessionTable"));
        Assert.Contains("ISqlRepository<global::BatchAndPagingTest.PlayerSession, global::System.Guid>", sessionCode);
        Assert.Contains("public global::System.Collections.Generic.List<global::BatchAndPagingTest.PlayerSession> Page(int offset, int limit)", sessionCode);
        Assert.Contains("SELECT session_id, server_name, connected_at FROM player_sessions LIMIT ?1 OFFSET ?2;", sessionCode);
        Assert.Contains("DeleteRange(global::System.Collections.Generic.IEnumerable<global::System.Guid> keys)", sessionCode);
        Assert.Contains("DELETE FROM player_sessions WHERE session_id = ?1;", sessionCode);

        var eventCode = generatedTrees.Single(t => t.Contains("EventStreamEntryTable"));
        Assert.DoesNotContain("ISqlRepository<", eventCode);
        Assert.Contains("public void EnsureCreated()", eventCode);
        Assert.Contains("public global::System.Collections.Generic.List<global::BatchAndPagingTest.EventStreamEntry> All()", eventCode);
        Assert.Contains("public long Count()", eventCode);
    }

    private static CSharpCompilation CreateCompilation(IEnumerable<SyntaxTree> syntaxTrees)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrWhiteSpace(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .Cast<MetadataReference>()
            .ToList();

        EnsureReference(references, typeof(DataEntityAttribute).Assembly);
        EnsureReference(references, typeof(SqliteDatabase).Assembly);
        EnsureReference(references, typeof(JsonSerializerContext).Assembly);

        return CSharpCompilation.Create(
            assemblyName: "GeneratorTestAssembly",
            syntaxTrees: syntaxTrees,
            references: references,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<string> GeneratedSources) RunGenerator(string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var compilation = CreateCompilation([syntaxTree]);

        var generator = new SqliteGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var genDiagnostics);

        var allDiagnostics = genDiagnostics
            .AddRange(outputCompilation.GetDiagnostics())
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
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