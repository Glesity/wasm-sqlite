using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Glesity.Wasm.Data.Abstractions;
using Glesity.Wasm.Sqlite;

namespace Glesity.Wasm.Sqlite.WasiTests;

public static class Program
{
    public static int Main(string[] args)
    {
        Directory.CreateDirectory("/data");
        var runner = new TestRunner();

        runner.Test("1. Native version check (3.54.1)", () =>
        {
            Assert.Equal("3.54.1", SqliteInfo.GetVersion());
        });

        runner.Test("2. WASI VFS persistence, BLOB, NULL, UTF-8 & ReadOnly mode", () =>
        {
            const string dbPath = "/data/wasi_engine.db";
            if (File.Exists(dbPath)) File.Delete(dbPath);

            var payload = new byte[] { 0x00, 0xFF, 0x42, 0x13, 0x37 };
            const string utf8Text = "Hello, WASI SQLite! 🚀";

            using (var db = SqliteDatabase.Open(dbPath))
            {
                db.Execute("CREATE TABLE kv (k TEXT PRIMARY KEY, txt TEXT, bin BLOB, opt TEXT);");
                using var insert = db.Prepare("INSERT INTO kv (k, txt, bin, opt) VALUES (?1, ?2, ?3, ?4);");
                insert.Bind(1, "item1")
                      .Bind(2, utf8Text)
                      .Bind(3, payload)
                      .BindNull(4)
                      .ExecuteNonQuery();
            }

            Assert.True(File.Exists(dbPath), "Database file must persist in WASI preopened directory.");

            using (var roDb = SqliteDatabase.Open(dbPath, true))
            {
                using var select = roDb.Prepare("SELECT txt, bin, opt FROM kv WHERE k = ?1;");
                select.Bind(1, "item1");
                Assert.True(select.Step(), "Expected row to exist after reopening database.");
                Assert.Equal(utf8Text, select.GetString(0));
                Assert.SequenceEqual(payload, select.GetBlob(1));
                Assert.True(select.IsNull(2), "Expected NULL column.");

                Assert.Throws<SqliteException>(() =>
                    roDb.Execute("INSERT INTO kv (k) VALUES ('fail_ro');"));
            }
        });

        runner.Test("3. Transactions (Commit with return value & Rollback on error)", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            db.Execute("CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL);");
            db.Execute("INSERT INTO accounts (id, balance) VALUES (1, 100);");

            var newBalance = db.InTransaction(() =>
            {
                db.Execute("UPDATE accounts SET balance = balance + 50 WHERE id = 1;");
                using var stmt = db.Prepare("SELECT balance FROM accounts WHERE id = 1;");
                stmt.Step();
                return stmt.GetInt64(0);
            });
            Assert.Equal(150L, newBalance);

            Assert.Throws<InvalidOperationException>(() =>
            {
                db.InTransaction(() =>
                {
                    db.Execute("UPDATE accounts SET balance = 0 WHERE id = 1;");
                    throw new InvalidOperationException("Simulated failure");
                });
            });

            using var check = db.Prepare("SELECT balance FROM accounts WHERE id = 1;");
            check.Step();
            Assert.Equal(150L, check.GetInt64(0), "Transaction must rollback on exception.");
        });

        runner.Test("4. SqliteException on syntax and constraint violations", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            Assert.Throws<SqliteException>(() => db.Execute("SELECT * FROM non_existent_table;"));

            db.Execute("CREATE TABLE uniq_test (id INTEGER PRIMARY KEY, code TEXT UNIQUE NOT NULL);");
            db.Execute("INSERT INTO uniq_test (id, code) VALUES (1, 'ABC');");
            Assert.Throws<WasmDataConstraintException>(() =>
                db.Execute("INSERT INTO uniq_test (id, code) VALUES (2, 'ABC');"));
        });

        runner.Test("5. Source Generator: all types, custom columns, ignored props & full CRUD", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            var users = db.UserEntitys();
            users.EnsureCreated();

            var id1 = Guid.NewGuid();
            var id2 = Guid.NewGuid();
            var now = DateTimeOffset.FromUnixTimeSeconds(1735689600);
            var avatar = new byte[] { 1, 2, 3, 4 };

            users.Insert(new UserEntity(id1, "alice", 25, 99.5, true, now, avatar, "Hello", "ignore-me"));
            users.InsertIgnore(new UserEntity(id1, "alice", 99, 0, false, now, avatar, "Ignored"));
            Assert.Equal(1L, users.Count());

            var found = users.Find(id1);
            Assert.True(found is not null);
            Assert.Equal("alice", found!.Username);
            Assert.Equal(25, found.Age);
            Assert.Equal(99.5, found.Balance);
            Assert.True(found.IsActive);
            Assert.Equal(now, found.CreatedAt);
            Assert.SequenceEqual(avatar, found.Avatar);
            Assert.Equal("Hello", found.Bio);
            Assert.Equal(null, found.TransientNote);

            users.Upsert(new UserEntity(id1, "alice", 26, 150.0, true, now, avatar, null));
            Assert.Equal(26, users.FindByUsername("alice")!.Age);
            Assert.Equal(null, users.Find(id1)!.Bio);

            users.InsertRange([
                new UserEntity(id2, "bob", 30, 10.0, false, now, [], null)
            ]);
            Assert.Equal(2L, users.Count());
            Assert.True(users.Exists(id2));
            Assert.Equal(2, users.All().Count);

            Assert.True(users.Delete(id2));
            Assert.True(!users.Exists(id2));
        });

        runner.Test("6. Source Generator: AutoIncrement primary key table", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            var logs = db.AuditLogEntitys();
            logs.EnsureCreated();

            logs.Insert(new AuditLogEntity(0, "LOGIN", 1000));
            logs.Insert(new AuditLogEntity(0, "LOGOUT", 2000));

            var all = logs.All();
            Assert.Equal(2, all.Count);
            Assert.Equal(1L, all[0].Id);
            Assert.Equal(2L, all[1].Id);
            Assert.Equal("LOGOUT", logs.Find(2L)!.Action);
        });

        runner.Test("7. Source Generator: ValueConverter, DefaultValueConverter, Flatten & JsonColumn", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            var homes = db.PlayerHomeEntitys();
            homes.EnsureCreated();

            var owner = new PlayerRef(Guid.NewGuid(), "Steve");
            var world = new WorldId("minecraft:overworld");
            var pos = new BlockPos(120, 64, -340);
            var bed = new BlockPos(125, 65, -338);
            var guests = new List<string> { "Alex", "Notch" };

            homes.Insert(new PlayerHomeEntity(0, owner, world, "castle", pos, bed, guests, 10));
            homes.Insert(new PlayerHomeEntity(0, owner, world, "mine", new BlockPos(0, 12, 0), null, [], 42));

            var castle = homes.FindByHomeName("castle");
            Assert.True(castle is not null);
            Assert.Equal(owner, castle!.Owner);
            Assert.Equal(world, castle.World);
            Assert.Equal(pos, castle.Pos);
            Assert.Equal(bed, castle.BedPos);
            Assert.Equal(2, castle.Guests.Count);
            Assert.Equal("Alex", castle.Guests[0]);

            var mine = homes.FindByHomeName("mine");
            Assert.True(mine is not null);
            Assert.Equal(null, mine!.BedPos);
            Assert.Equal(0, mine.Guests.Count);
        });

        runner.Test("8. Source Generator: TopBy leaderboard & index ListBy/DeleteBy", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            var homes = db.PlayerHomeEntitys();
            homes.EnsureCreated();

            var p1 = new PlayerRef(Guid.NewGuid(), "P1");
            var p2 = new PlayerRef(Guid.NewGuid(), "P2");
            var world = new WorldId("overworld");

            homes.InsertRange([
                new PlayerHomeEntity(0, p1, world, "h1", new BlockPos(1, 2, 3), null, [], 5),
                new PlayerHomeEntity(0, p2, world, "h2", new BlockPos(4, 5, 6), null, [], 100),
                new PlayerHomeEntity(0, p1, world, "h3", new BlockPos(7, 8, 9), null, [], 50)
            ]);

            var top2 = homes.TopByVisits(2);
            Assert.Equal(2, top2.Count);
            Assert.Equal("h2", top2[0].HomeName);
            Assert.Equal("h3", top2[1].HomeName);

            var p1Homes = homes.ListByOwner(p1);
            Assert.Equal(2, p1Homes.Count);

            var deleted = homes.DeleteByOwner(p1);
            Assert.Equal(2, deleted);
            Assert.Equal(1L, homes.Count());
        });

        runner.Test("9. Schema Migrations: Migrate() adds missing columns & runs custom steps", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            db.Execute("CREATE TABLE wasi_audit_logs (id INTEGER PRIMARY KEY AUTOINCREMENT, action TEXT NOT NULL);");
            db.Execute("INSERT INTO wasi_audit_logs (action) VALUES ('LEGACY');");

            var logs = db.AuditLogEntitys();
            logs.Migrate(targetVersion: 2, step =>
            {
                if (step.FromVersion < 2)
                {
                    step.ExecuteSql("UPDATE wasi_audit_logs SET timestamp = 999 WHERE timestamp = 0;");
                }
            });

            var row = logs.Find(1L);
            Assert.True(row is not null);
            Assert.Equal("LEGACY", row!.Action);
            Assert.Equal(999L, row.Timestamp);
        });

        return runner.RunAll();
    }
}

public readonly record struct PlayerRef(Guid Id, string Name);

public sealed class PlayerRefConverter : IValueConverter<PlayerRef, string>
{
    public string ToProvider(PlayerRef model) => $"{model.Id:N}:{model.Name}";

    public PlayerRef FromProvider(string provider)
    {
        var sep = provider.IndexOf(':');
        return sep < 0
            ? new PlayerRef(Guid.Parse(provider), string.Empty)
            : new PlayerRef(Guid.Parse(provider.Substring(0, sep)), provider.Substring(sep + 1));
    }
}

public readonly record struct WorldId(string Value);

[DefaultValueConverter]
public sealed class WorldIdConverter : IValueConverter<WorldId, string>
{
    public string ToProvider(WorldId model) => model.Value;
    public WorldId FromProvider(string provider) => new(provider);
}

public readonly record struct BlockPos(int X, int Y, int Z);

public sealed class WasiTestJsonContext : JsonSerializerContext
{
    public static WasiTestJsonContext Default { get; } = new();

    private JsonTypeInfo<string>? _stringInfo;
    private JsonTypeInfo<List<string>>? _stringList;

    public WasiTestJsonContext() : base(new JsonSerializerOptions()) { }

    protected override JsonSerializerOptions? GeneratedSerializerOptions => Options;

    public override JsonTypeInfo? GetTypeInfo(Type type)
    {
        if (type == typeof(string))
        {
            return _stringInfo ??= JsonMetadataServices.CreateValueInfo<string>(
                Options,
                JsonMetadataServices.StringConverter);
        }

        if (type == typeof(List<string>))
        {
            var stringInfo = (JsonTypeInfo<string>)GetTypeInfo(typeof(string))!;
            return _stringList ??= JsonMetadataServices.CreateListInfo<List<string>, string>(
                Options,
                new JsonCollectionInfoValues<List<string>>
                {
                    ObjectCreator = static () => [],
                    ElementInfo = stringInfo
                });
        }

        return null;
    }
}

[DataEntity("wasi_users")]
public sealed record UserEntity(
    [property: PrimaryKey] Guid Id,
    [property: Index(IsUnique = true)] string Username,
    [property: Column("user_age")] int Age,
    double Balance,
    bool IsActive,
    DateTimeOffset CreatedAt,
    byte[] Avatar,
    string? Bio,
    [property: Ignore] string? TransientNote = null
);

[DataEntity("wasi_audit_logs")]
public sealed record AuditLogEntity(
    [property: PrimaryKey(AutoIncrement = true)] long Id,
    string Action,
    long Timestamp
);

[DataEntity("wasi_player_homes")]
[ValueConverter(typeof(PlayerRefConverter))]
public sealed record PlayerHomeEntity(
    [property: PrimaryKey(AutoIncrement = true)] long Id,
    [property: Index] PlayerRef Owner,
    [property: Index] WorldId World,
    [property: Index(IsUnique = true)] string HomeName,
    [property: Flatten] BlockPos Pos,
    [property: Flatten(Prefix = "bed")] BlockPos? BedPos,
    [property: JsonColumn(typeof(WasiTestJsonContext))] List<string> Guests,
    [property: OrderBy(Descending = true)] int Visits
);