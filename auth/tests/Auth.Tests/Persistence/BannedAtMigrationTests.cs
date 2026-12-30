using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using static Auth.Tests.Admin.AdminKit;

namespace Auth.Tests.Persistence;

// users.banned_at (E17.2): the migration back-fills banned rows, and the constraint ties banned_at to the status.
[Collection(PostgresCollection.Name)]
public class BannedAtMigrationTests(PostgresFixture pg)
{
    private const string CheckViolation = "23514";

    private static AuthDbContext Context(string cs) => new(new DbContextOptionsBuilder<AuthDbContext>().UseNpgsql(cs).Options);

    [Fact]
    public async Task The_migration_gives_users_already_banned_a_banned_at_equal_to_updated_at_and_leaves_the_rest_null()
    {
        var cs = await pg.NewDatabaseAsync();
        await using (var db = Context(cs)) await db.GetService<IMigrator>().MigrateAsync("Initial");
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM information_schema.columns WHERE table_name = 'users' AND column_name = 'banned_at'"));
        var bannedId = Guid.NewGuid();
        var activeId = Guid.NewGuid();
        var updated = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero).AddTicks(1230);
        await ExecAsync(cs, "INSERT INTO users (id, email, password_hash, status, updated_at) VALUES (@id, 'old-banned@example.test', @h, 'banned', @u)", ("id", bannedId), ("h", FakeHash()), ("u", updated));
        await ExecAsync(cs, "INSERT INTO users (id, email, password_hash) VALUES (@id, 'old-active@example.test', @h)", ("id", activeId), ("h", FakeHash()));

        await using (var db = Context(cs)) await db.Database.MigrateAsync();

        Assert.Equal(updated, await ScalarAsync<DateTimeOffset>(cs, "SELECT banned_at FROM users WHERE id = @id", ("id", bannedId)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT banned_at IS NULL FROM users WHERE id = @id", ("id", activeId)));
        Assert.Equal("timestamp with time zone", await ScalarAsync<string>(cs, "SELECT data_type FROM information_schema.columns WHERE table_name = 'users' AND column_name = 'banned_at'"));
        Assert.Equal("YES", await ScalarAsync<string>(cs, "SELECT is_nullable FROM information_schema.columns WHERE table_name = 'users' AND column_name = 'banned_at'"));
    }

    [Fact]
    public async Task The_constraint_requires_banned_at_exactly_when_the_status_is_banned()
    {
        var cs = await pg.NewDatabaseAsync();
        await using (var db = Context(cs)) await db.Database.MigrateAsync();
        Task<int> Insert(string email, string status, DateTimeOffset? bannedAt) => InsertRawAsync(cs, email, status, bannedAt);

        await Insert("ok-active@example.test", "active", null);
        await Insert("ok-banned@example.test", "banned", DateTimeOffset.UtcNow);
        Assert.Equal(CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Insert("bad1@example.test", "banned", null))).SqlState);
        Assert.Equal(CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => Insert("bad2@example.test", "active", DateTimeOffset.UtcNow))).SqlState);
        Assert.Equal(CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(cs, "UPDATE users SET status = 'banned' WHERE email = 'ok-active@example.test'"))).SqlState); // a ban without a time
        Assert.Equal(CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(cs, "UPDATE users SET status = 'active' WHERE email = 'ok-banned@example.test'"))).SqlState); // an unban that forgot to clear it
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_constraint WHERE conname = 'ck_users_banned_at_matches_status'"));
    }

    private static Task<int> InsertRawAsync(string cs, string email, string status, DateTimeOffset? bannedAt) => Task.Run(async () =>
    {
        await ExecAsync(cs, "INSERT INTO users (id, email, password_hash, status, banned_at) VALUES (@id, @e, @h, @s, @b)",
            ("id", Guid.NewGuid()), ("e", email), ("h", FakeHash()), ("s", status), ("b", bannedAt));
        return 1;
    });
}
