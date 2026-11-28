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
            using Glesity.Wasm.Sqlite;

            namespace Demo;

            [SqlTable("ban_records")]
            public record BanRecord(
                [property: SqlPrimaryKey(AutoIncrement = true)] long Id,
                Guid PlayerId,
                string Reason,
                DateTimeOffset? ExpiresAt
            );
            """;

        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .Cast<MetadataReference>()
            .ToList();

        references.Add(MetadataReference.CreateFromFile(typeof(SqlTableAttribute).Assembly.Location));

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

        Assert.Contains("CREATE TABLE IF NOT EXISTS ban_records (id INTEGER PRIMARY KEY AUTOINCREMENT, player_id TEXT NOT NULL, reason TEXT NOT NULL, expires_at INTEGER);", generatedCode);
        Assert.Contains("INSERT INTO ban_records (player_id, reason, expires_at) VALUES (?1, ?2, ?3);", generatedCode);
        Assert.Contains("FindById(long key)", generatedCode);
    }
}