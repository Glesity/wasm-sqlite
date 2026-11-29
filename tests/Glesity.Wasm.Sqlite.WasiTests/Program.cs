using Glesity.Wasm.Data.Abstractions;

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

        return runner.RunAll();
    }
}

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