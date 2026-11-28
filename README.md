# Glesity.Wasm.Sqlite

Zero-reflection, NativeAOT-LLVM SQLite engine for .NET WebAssembly (`wasi-wasm`).

Bundles a statically compiled SQLite (`libsqlite3.a` v3.54.1), MSBuild targets for automatic `DirectPInvoke` linking, and a Roslyn Source Generator that emits AOT-safe CRUD tables without runtime reflection.

## Features

- **Zero Reflection & Full Trimming Safe:** Built with `[LibraryImport]` and `IIncrementalGenerator`, compatible with `<PublishTrimmed>true</PublishTrimmed>` and `<TrimMode>full</TrimMode>`.
- **Self-Contained WASI Native Library:** Ships `runtimes/wasi-wasm/native/libsqlite3.a` and MSBuild `buildTransitive` targets that automatically wire `DirectPInvoke` and `NativeLibrary` into `ilc` and `wasm-ld`.
- **Compile-Time Table Mapping:** Annotate C# `record` or `class` types with `[SqlTable]` to generate strongly typed table wrappers (`EnsureCreated`, `Insert`, `InsertIgnore`, `Upsert`, `InsertRange`, `FindBy<Pk>`, `DeleteBy<Pk>`, `All`, `Count`).
- **WASI VFS & In-Memory Support:** Works with both `:memory:` databases and persistent files inside WASI preopened directories (e.g., `/data/app.db`).

## Installation

Add the NuGet package to your `wasi-wasm` project:

```bash
dotnet add package Glesity.Wasm.Sqlite --prerelease
```

Your WASI project should target `net11.0` with `wasi-wasm` and `BytecodeAlliance.Componentize.DotNet.Wasm.SDK`:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <RuntimeIdentifier>wasi-wasm</RuntimeIdentifier>

    <ImplicitUsings>enable</ImplicitUsings>

    <SelfContained>true</SelfContained>
    <UseAppHost>false</UseAppHost>

    <InvariantGlobalization>true</InvariantGlobalization>

    <PublishTrimmed>true</PublishTrimmed>
    <TrimMode>full</TrimMode>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Glesity.Wasm.Sqlite" Version="0.1.0-alpha"/>

    <PackageReference
      Include="BytecodeAlliance.Componentize.DotNet.Wasm.SDK"
      Version="0.8.0-preview00011" />

    <PackageReference
      Condition="$([MSBuild]::IsOSPlatform('Linux'))"
      Include="runtime.linux-x64.Microsoft.DotNet.ILCompiler.LLVM"
      Version="10.0.0-rc.1.26306.1" />

    <PackageReference
      Condition="$([MSBuild]::IsOSPlatform('Windows'))"
      Include="runtime.win-x64.Microsoft.DotNet.ILCompiler.LLVM"
      Version="10.0.0-rc.1.26306.1" />

    <PackageReference
      Condition="$([MSBuild]::IsOSPlatform('OSX'))"
      Include="runtime.osx-x64.Microsoft.DotNet.ILCompiler.LLVM"
      Version="10.0.0-rc.1.26306.1" />
  </ItemGroup>

</Project>
```

## Quick Start

### 1. Define a Model

No `partial` modifier is required on your model type:

```csharp
using Glesity.Wasm.Sqlite;

namespace MyWasiApp;

[SqlTable("player_profiles")]
public record PlayerProfile(
    [property: SqlPrimaryKey] Guid Uuid,
    string Nickname,
    int Level,
    string? Role,
    DateTimeOffset LastSeen
);
```

Supported attributes:
- `[SqlTable("table_name")]` — marks a type for table code generation.
- `[SqlPrimaryKey(AutoIncrement = false)]` — marks the primary key column and generates `FindBy<Property>` and `DeleteBy<Property>`.
- `[SqlColumn("custom_name")]` — overrides the default `snake_case` column name.
- `[SqlIgnore]` — excludes a property from database mapping.

### 2. Query and Persist Data

```csharp
using Glesity.Wasm.Sqlite;
using MyWasiApp;

// Open a persistent database inside a WASI preopened directory (or ":memory:")
using var db = SqliteDatabase.Open("/data/game.db");

var profiles = db.PlayerProfiles();
profiles.EnsureCreated();

var id = Guid.NewGuid();
profiles.Insert(new PlayerProfile(id, "Steve", 10, null, DateTimeOffset.UtcNow));
profiles.Upsert(new PlayerProfile(id, "Steve", 42, "Builder", DateTimeOffset.UtcNow));

PlayerProfile? found = profiles.FindByUuid(id);
long total = profiles.Count();

foreach (var profile in profiles.All())
{
    Console.WriteLine($"{profile.Nickname}: lvl {profile.Level}");
}
```

### 3. Raw SQL & Transactions

For custom queries or multi-statement scripts, use `SqliteDatabase` and `SqliteStatement` directly:

```csharp
using var db = SqliteDatabase.Open(":memory:");

db.InTransaction(() =>
{
    db.Execute("CREATE TABLE kv (k TEXT PRIMARY KEY, v INTEGER);");

    using var stmt = db.Prepare("INSERT INTO kv (k, v) VALUES (?1, ?2);");
    stmt.Bind(1, "apples").Bind(2, 64).ExecuteNonQuery();
});
```

## Supported Types

| C# Type | SQLite Storage Class | Notes |
| :--- | :--- | :--- |
| `int`, `long`, `bool` | `INTEGER` | `bool` stored as `0` / `1` |
| `double` | `REAL` | |
| `string` | `TEXT` | UTF-8 |
| `Guid` | `TEXT` | Formatted as `"D"` (`xxxxxxxx-xxxx-...`) |
| `DateTimeOffset` | `INTEGER` | Stored as Unix time milliseconds |
| `byte[]` | `BLOB` | |
| `Nullable<T>` / `T?` | Nullable column | Mapped to SQL `NULL` |

## Running with Wasmtime

When using file-backed databases, grant directory access to your WASI runtime:

```bash
wasmtime run --dir ./data::/data MyWasiApp.wasm
```

## Installation

```bash
dotnet add package Glesity.Wasm.Sqlite --prerelease
```

> **Note:** Prebuilt `libsqlite3.a` for `wasi-wasm` is bundled inside the package — consumers do **not** need to install Bytecode Alliance `wasi-sdk` manually. Your target project only needs .NET NativeAOT-LLVM (`wasi-wasm`) configured.

## Building from Source

Native SQLite (`libsqlite3.a`) is compiled targeting WASI using the [Bytecode Alliance WASI SDK](https://github.com/WebAssembly/wasi-sdk) (managed automatically via Nix in this repository):

```bash
nix develop
just test        # Run Source Generator unit tests
just test-wasi   # Compile to WASI WASM and run integration tests in wasmtime
just pack        # Build the self-contained .nupkg package
```
## License

MIT