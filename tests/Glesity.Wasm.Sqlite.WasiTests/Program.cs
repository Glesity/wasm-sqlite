using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Glesity.Wasm.Data.Abstractions;

[assembly: ValueConverter(typeof(Glesity.Wasm.Sqlite.WasiTests.HostPlayerConverter))]
[assembly: ValueConverter(typeof(Glesity.Wasm.Sqlite.WasiTests.HostWorldConverter))]

namespace Glesity.Wasm.Sqlite.WasiTests;

public static class Program
{
    public static int Main(string[] args)
    {
        Directory.CreateDirectory("/data");
        var runner = new TestRunner();

        runner.Test("1. Native version check (3.54.1)", () =>
        {
            var version = SqliteInfo.GetVersion();
            Assert.Equal("3.54.1", version);
        });

        runner.Test("2. WASI VFS persistence, BLOB, NULL, UTF-8 & ReadOnly mode", () =>
        {
            const string dbPath = "/data/full_feature_test.db";
            if (File.Exists(dbPath)) File.Delete(dbPath);

            var rawBytes = new byte[] { 0x00, 0x7F, 0x80, 0xFF, 0x42 };

            using (var db = SqliteDatabase.Open(dbPath))
            {
                db.Execute("""
                    CREATE TABLE raw_items (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        title TEXT NOT NULL,
                        subtitle TEXT,
                        payload BLOB NOT NULL
                    );
                    """);

                using var insert = db.Prepare(
                    "INSERT INTO raw_items (title, subtitle, payload) VALUES (?1, ?2, ?3);");

                insert.Bind(1, "Excalibur Sword ⚔️")
                      .BindNull(2)
                      .Bind(3, rawBytes)
                      .ExecuteNonQuery();

                Assert.Equal(1L, db.LastInsertRowId());
                Assert.Equal(1, db.Changes());

                insert.Reset(clearBindings: true);
                insert.Bind(1, "Aegis Shield")
                      .Bind(2, "Rare artifact")
                      .Bind(3, Array.Empty<byte>())
                      .ExecuteNonQuery();

                Assert.Equal(2L, db.LastInsertRowId());
            }

            using (var roDb = SqliteDatabase.Open(dbPath, readOnly: true))
            {
                using var select = roDb.Prepare(
                    "SELECT title, subtitle, payload FROM raw_items ORDER BY id ASC;");

                Assert.True(select.Step(), "First row must exist");
                Assert.Equal("Excalibur Sword ⚔️", select.GetString(0));
                Assert.True(select.IsNull(1), "Subtitle must be NULL");
                Assert.SequenceEqual(rawBytes, select.GetBlob(2)!);

                Assert.True(select.Step(), "Second row must exist");
                Assert.Equal("Aegis Shield", select.GetString(0));
                Assert.Equal("Rare artifact", select.GetString(1));
                Assert.Equal(0, select.GetBlob(2)!.Length);

                Assert.True(!select.Step(), "No more rows expected");

                Assert.Throws<SqliteException>(() =>
                    roDb.Execute("DELETE FROM raw_items;"));
            }
        });

        runner.Test("3. Transactions (Commit with return value & Rollback on error)", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            db.Execute("CREATE TABLE ledger (id INTEGER PRIMARY KEY, amount INTEGER NOT NULL);");

            var insertedSum = db.InTransaction(() =>
            {
                db.Execute("INSERT INTO ledger VALUES (1, 100);");
                db.Execute("INSERT INTO ledger VALUES (2, 250);");
                return 350;
            });
            Assert.Equal(350, insertedSum);

            Assert.Throws<InvalidOperationException>(() =>
            {
                db.InTransaction(() =>
                {
                    db.Execute("INSERT INTO ledger VALUES (3, 999);");
                    throw new InvalidOperationException("Simulated failure");
                });
            });

            using var countStmt = db.Prepare("SELECT COUNT(*), SUM(amount) FROM ledger;");
            Assert.True(countStmt.Step());
            Assert.Equal(2L, countStmt.GetInt64(0));
            Assert.Equal(350L, countStmt.GetInt64(1));
        });

        runner.Test("4. SqliteException on syntax and constraint violations", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            db.Execute("CREATE TABLE users (id INTEGER PRIMARY KEY, email TEXT UNIQUE NOT NULL);");
            db.Execute("INSERT INTO users VALUES (1, 'a@example.com');");

            Assert.Throws<WasmDataConstraintException>(() =>
                db.Execute("INSERT INTO users VALUES (2, 'a@example.com');"));

            Assert.Throws<SqliteException>(() =>
                db.Execute("SELECT * FROM missing_table;"));
        });

        runner.Test("5. Source Generator: all types, custom columns, ignored props & full CRUD", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            var heroes = db.HeroProfiles();
            heroes.EnsureCreated();

            var id1 = Guid.NewGuid();
            var id2 = Guid.NewGuid();
            var id3 = Guid.NewGuid();
            var now = DateTimeOffset.FromUnixTimeMilliseconds(1795852800000);
            var avatar = new byte[] { 10, 20, 30 };

            heroes.InsertRange([
                new HeroProfile(id1, "Arthur", 50, true, 99.5, now, avatar, "Optional note") { CachedTitle = "King Arthur" },
                new HeroProfile(id2, "Merlin", 99, true, 150.25, now, null, null),
                new HeroProfile(id3, "Lancelot", 45, false, 80.0, now, avatar, "Knight")
            ]);

            Assert.Equal(3L, heroes.Count());

            heroes.InsertIgnore(new HeroProfile(id1, "FakeArthur", 1, false, 0.0, now, null, null));
            Assert.Equal("Arthur", heroes.FindByHeroUuid(id1)!.Nickname);

            heroes.Upsert(new HeroProfile(id1, "Arthur Pendragon", 60, true, 120.75, now, avatar, "Updated"));
            var updated = heroes.FindByHeroUuid(id1)!;
            Assert.Equal("Arthur Pendragon", updated.Nickname);
            Assert.Equal(60, updated.Level);
            Assert.Equal(120.75, updated.Rating);
            Assert.Equal(true, updated.IsOnline);
            Assert.Equal(now, updated.LastLogin);
            Assert.SequenceEqual(avatar, updated.AvatarBytes!);
            Assert.Equal("Updated", updated.Bio);
            Assert.Equal(string.Empty, updated.CachedTitle); // [SqlIgnore] was not persisted to DB

            var firstHighLevel = heroes.All().Where(h => h.Level >= 60).Take(1).ToList();
            Assert.Equal(1, firstHighLevel.Count);

            Assert.True(heroes.DeleteByHeroUuid(id2));
            Assert.True(!heroes.DeleteByHeroUuid(id2)); // Subsequent deletion returns false
            Assert.Equal(2L, heroes.Count());
            Assert.True(heroes.FindByHeroUuid(id2) is null);
        });

        runner.Test("6. Source Generator: AutoIncrement primary key table", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            var logs = db.AuditLogs();
            logs.EnsureCreated();

            logs.Insert(new AuditLog(0, "LOGIN", DateTimeOffset.UtcNow));
            logs.Insert(new AuditLog(0, "LOGOUT", DateTimeOffset.UtcNow));

            Assert.Equal(2L, logs.Count());
            var second = logs.FindById(2L);
            Assert.True(second is not null);
            Assert.Equal("LOGOUT", second!.Action);
        });

        runner.Test("7. Source Generator: ValueConverter (Player/World), Flatten & JsonColumn", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            var homes = db.PlayerHomes();
            homes.EnsureCreated();

            var p1 = new FakePlayer(Guid.NewGuid(), "Steve");
            var p2 = new FakePlayer(Guid.NewGuid(), "Alex");
            var overworld = new FakeWorld("minecraft:overworld");
            var nether = new FakeWorld("minecraft:the_nether");

            homes.Insert(new PlayerHome(
                0,
                p1,
                overworld,
                "steve-base",
                new BlockPos(100, 64, -250),
                new BlockPos(102, 65, -248),
                ["main", "storage"],
                1500));

            homes.Insert(new PlayerHome(
                0,
                p1,
                nether,
                "blaze-farm",
                new BlockPos(-40, 58, 120),
                null,
                ["xp", "farm"],
                3200));

            homes.Insert(new PlayerHome(
                0,
                p2,
                overworld,
                "alex-castle",
                new BlockPos(500, 80, 500),
                new BlockPos(505, 80, 505),
                ["build"],
                4800));

            var byCode = homes.FindByInviteCode("steve-base");
            Assert.True(byCode is not null, "Home must be found by unique InviteCode");
            Assert.Equal(p1.Uuid, byCode!.Owner.Uuid);
            Assert.Equal("minecraft:overworld", byCode.World.Id);
            Assert.Equal(new BlockPos(100, 64, -250), byCode.Pos);
            Assert.Equal(new BlockPos(102, 65, -248), byCode.BedPos);
            Assert.SequenceEqual(["main", "storage"], byCode.Tags.ToArray());

            var netherHome = homes.FindByInviteCode("blaze-farm")!;
            Assert.True(netherHome.BedPos is null, "Nullable flattened struct must be null");

            var steveHomes = homes.ListByOwner(p1);
            Assert.Equal(2, steveHomes.Count);

            var overworldHomes = homes.ListByWorld(overworld);
            Assert.Equal(2, overworldHomes.Count);

            var deletedCount = homes.DeleteByOwner(p1);
            Assert.Equal(2, deletedCount);
            Assert.Equal(1L, homes.Count());
        });

        runner.Test("8. Source Generator: TopBy leaderboard & property-level ValueConverter", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");
            var scores = db.PlayerScores();
            scores.EnsureCreated();

            scores.Insert(new PlayerScore(new CustomSlug("bronze"), 100));
            scores.Insert(new PlayerScore(new CustomSlug("gold"), 950));
            scores.Insert(new PlayerScore(new CustomSlug("silver"), 450));

            var top2 = scores.TopByPoints(2);
            Assert.Equal(2, top2.Count);
            Assert.Equal("gold", top2[0].Slug.Value);
            Assert.Equal(950L, top2[0].Points);
            Assert.Equal("silver", top2[1].Slug.Value);

            var found = scores.Find(new CustomSlug("silver"));
            Assert.True(found is not null);
            Assert.Equal(450L, found!.Points);
        });

        runner.Test("9. Schema Migrations: Migrate() adds missing columns & runs custom steps", () =>
        {
            using var db = SqliteDatabase.Open(":memory:");

            // Имитируем старую версию таблицы (v1) без колонки bonus_points
            db.Execute("""
                CREATE TABLE player_scores (
                    slug TEXT PRIMARY KEY,
                    points INTEGER NOT NULL
                );
                INSERT INTO player_scores (slug, points) VALUES ('legacy_user', 777);
                """);

            var customStepExecuted = false;
            var scores = db.PlayerScores();
            scores.Migrate(targetVersion: 2, step =>
            {
                Assert.Equal(0, step.FromVersion);
                Assert.Equal(2, step.ToVersion);
                customStepExecuted = true;
            });

            Assert.True(customStepExecuted, "Custom migration callback must run");

            var migrated = scores.Find(new CustomSlug("legacy_user"));
            Assert.True(migrated is not null);
            Assert.Equal(777L, migrated!.Points);
            Assert.Equal(0, migrated.BonusPoints);

            var ranAgain = false;
            scores.Migrate(targetVersion: 2, _ => ranAgain = true);
            Assert.True(!ranAgain, "Migration must be idempotent when already at targetVersion");
        });

        return runner.RunAll();
    }
}

public sealed record FakePlayer(Guid Uuid, string Name);
public sealed record FakeWorld(string Id);
public readonly record struct BlockPos(int X, int Y, int Z);
public readonly record struct CustomSlug(string Value);

public readonly struct HostPlayerConverter : IValueConverter<FakePlayer, Guid>
{
    public Guid ToProvider(FakePlayer value) => value.Uuid;
    public FakePlayer FromProvider(Guid value) => new(value, "Restored");
}

public readonly struct HostWorldConverter : IValueConverter<FakeWorld, string>
{
    public string ToProvider(FakeWorld value) => value.Id;
    public FakeWorld FromProvider(string value) => new(value);
}

public readonly struct CustomSlugConverter : IValueConverter<CustomSlug, string>
{
    public string ToProvider(CustomSlug value) => value.Value;
    public CustomSlug FromProvider(string value) => new(value);
}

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

[DataEntity("player_homes")]
public record PlayerHome(
    [property: PrimaryKey(AutoIncrement = true)] long Id,
    [property: Index] FakePlayer Owner,
    [property: Index] FakeWorld World,
    [property: Index(IsUnique = true)] string InviteCode,
    [property: Flatten] BlockPos Pos,
    [property: Flatten(Prefix = "bed")] BlockPos? BedPos,
    [property: JsonColumn(typeof(WasiTestJsonContext))] List<string> Tags,
    [property: OrderBy(Descending = true)] long Rating
);

[DataEntity("player_scores")]
public record PlayerScore(
    [property: PrimaryKey, ValueConverter(typeof(CustomSlugConverter))] CustomSlug Slug,
    [property: OrderBy(Descending = true)] long Points,
    int BonusPoints = 0
);

[DataEntity("hero_profiles")]
public record HeroProfile(
    [property: PrimaryKey] Guid HeroUuid,
    [property: Column("hero_name")] string Nickname,
    int Level,
    bool IsOnline,
    double Rating,
    DateTimeOffset LastLogin,
    byte[]? AvatarBytes,
    string? Bio
)
{
    [Ignore]
    public string CachedTitle { get; init; } = string.Empty;
}

[DataEntity("audit_logs")]
public record AuditLog(
    [property: PrimaryKey(AutoIncrement = true)] long Id,
    string Action,
    DateTimeOffset CreatedAt
);