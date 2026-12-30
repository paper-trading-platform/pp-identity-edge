using System.Diagnostics;
using Auth.Tests.Persistence;
using Npgsql;
using static Auth.Tests.Admin.AdminKit;

namespace Auth.Tests.Admin;

// A ban cannot leave a live refresh token behind (docs/wp/E17.2.md part 5). The race is made deterministic with the database itself:
// a trigger on refresh_tokens (installed in the test database only) makes the INSERT of one user's new token wait for an advisory lock
// that the test holds. So a refresh or a login is frozen INSIDE its transaction, after it read the user's status and before it stored its
// token, while the test starts the ban. Nothing in the application is changed or hooked for this.
[Collection(PostgresCollection.Name)]
public class BanRaceTests(PostgresFixture pg)
{
    private const long LockKey = 7001;

    private static async Task<NpgsqlConnection> OpenAsync(string cs)
    {
        var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        return c;
    }

    /// <summary>From now on, storing a new refresh token for this user waits for the advisory lock (the trigger asks for it and lets it go at once).</summary>
    private static Task FreezeInsertsOfAsync(string cs, Guid userId) => ExecAsync(cs,
        $$"""
        CREATE FUNCTION freeze_insert() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
          IF NEW.user_id = '{{userId}}' THEN PERFORM pg_advisory_lock({{LockKey}}); PERFORM pg_advisory_unlock({{LockKey}}); END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER freeze_insert BEFORE INSERT ON refresh_tokens FOR EACH ROW EXECUTE FUNCTION freeze_insert();
        """);

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, int seconds = 15)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            if (await condition()) return true;
            await Task.Delay(20);
        }
        return false;
    }

    private static async Task<bool> InsertIsFrozenAsync(string cs) => await ScalarAsync<long>(cs,
        "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())") > 0;

    private static async Task<bool> BanIsWaitingForARowLockAsync(string cs) => await ScalarAsync<long>(cs,
        "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query ILIKE '%FOR NO KEY UPDATE%'") > 0;

    [Fact]
    public async Task A_refresh_frozen_after_it_read_the_status_has_its_new_token_revoked_when_the_ban_returns()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "race-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "race-victim@example.test");
        await FreezeInsertsOfAsync(env.ConnectionString, victim.Id);
        await using var holder = await OpenAsync(env.ConnectionString);
        await ExecOnAsync(holder, $"SELECT pg_advisory_lock({LockKey})");

        var refresh = RefreshAsync(env, victim.Cookie); // reads the status (active), consumes the old token, then waits to store the new one
        Assert.True(await WaitUntilAsync(() => InsertIsFrozenAsync(env.ConnectionString)), "the refresh never reached its insert: " + await ActivityAsync(env.ConnectionString) + " refresh done=" + refresh.IsCompleted + (refresh.IsCompleted ? " " + (await refresh).Status + (await refresh).Text : ""));

        var ban = PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token);
        // with the share lock the ban's lock request on the user row has to wait for the frozen transaction (5 s at most, so a missing lock fails fast)
        var banWaitsOnTheUserRow = await WaitUntilAsync(() => BanIsWaitingForARowLockAsync(env.ConnectionString), 5);
        var banReturnedEarly = ban.IsCompleted;
        var activity = await ActivityAsync(env.ConnectionString); // only for the failure message

        await ExecOnAsync(holder, $"SELECT pg_advisory_unlock({LockKey})"); // let the refresh store its token and commit
        var refreshed = await refresh;
        var banned = await ban;

        Assert.Equal(200, banned.Status);
        Assert.Equal(200, refreshed.Status); // it read "active" before the ban: a legitimate success
        var newCookie = refreshed.Response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("pp_refresh=", StringComparison.Ordinal)).Split(';')[0]["pp_refresh=".Length..];
        // the point: the token the refresh stored in that window is dead by the time the ban has returned
        Assert.Equal(0, await LiveTokensAsync(env, victim.Id));
        Assert.Equal(401, (await RefreshAsync(env, newCookie)).Status);
        // and the ban waited for the refresh (it could not slip in between the status read and the insert)
        Assert.True(banWaitsOnTheUserRow, "the ban did not wait for the user row lock held by the refresh transaction that had read the status. Database: " + activity);
        Assert.False(banReturnedEarly);
    }

    [Fact]
    public async Task A_login_frozen_after_it_read_the_status_has_its_new_token_revoked_when_the_ban_returns()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "lrace-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "lrace-victim@example.test");
        await FreezeInsertsOfAsync(env.ConnectionString, victim.Id);
        await using var holder = await OpenAsync(env.ConnectionString);
        await ExecOnAsync(holder, $"SELECT pg_advisory_lock({LockKey})");

        var login = LoginRawAsync(env, victim.Email, victim.Password);
        Assert.True(await WaitUntilAsync(() => InsertIsFrozenAsync(env.ConnectionString)), "the login never reached its insert");
        var ban = PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token);
        var banWaitsOnTheUserRow = await WaitUntilAsync(() => BanIsWaitingForARowLockAsync(env.ConnectionString), 5);
        var banReturnedEarly = ban.IsCompleted;
        var activity = await ActivityAsync(env.ConnectionString); // only for the failure message

        await ExecOnAsync(holder, $"SELECT pg_advisory_unlock({LockKey})");
        var loggedIn = await login;
        var banned = await ban;

        Assert.Equal(200, banned.Status);
        Assert.Equal(200, loggedIn.Status);
        Assert.Equal(0, await LiveTokensAsync(env, victim.Id));
        Assert.True(banWaitsOnTheUserRow, "the ban did not wait for the user row lock held by the login transaction that had read the status. Database: " + activity);
        Assert.False(banReturnedEarly);
    }

    [Fact]
    public async Task A_refresh_that_starts_after_the_ban_committed_sees_banned_and_stores_nothing()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "after-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "after-victim@example.test");
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token)).Status);
        var before = await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u", ("u", victim.Id));
        Assert.Equal(401, (await RefreshAsync(env, victim.Cookie)).Status);
        Assert.Equal(401, (await LoginRawAsync(env, victim.Email, victim.Password)).Status);
        Assert.Equal(before, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u", ("u", victim.Id)));
    }

    [Fact]
    public async Task Bans_racing_a_stream_of_refreshes_never_leave_a_live_token()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "storm-admin@example.test", admin: true);
        for (var round = 0; round < 8; round++)
        {
            var victim = await SignUpAsync(env, $"storm-{round}@example.test");
            var cookie = victim.Cookie;
            var refreshes = Task.Run(async () =>
            {
                for (var i = 0; i < 40; i++)
                {
                    var reply = await RefreshAsync(env, cookie);
                    if (reply.Status != 200) return;
                    cookie = reply.Response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("pp_refresh=", StringComparison.Ordinal)).Split(';')[0]["pp_refresh=".Length..];
                }
            });
            await Task.Delay(round * 4);
            Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token)).Status);
            await refreshes;
            Assert.Equal(0, await LiveTokensAsync(env, victim.Id));
        }
    }

    private static async Task<string> ActivityAsync(string cs) => await ScalarAsync<string>(cs,
        "SELECT coalesce(string_agg(coalesce(wait_event_type,'-') || '/' || coalesce(wait_event,'-') || ': ' || left(query, 80), ' | '), 'none') FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()");

    [Fact]
    public async Task An_admin_banned_while_their_own_ban_waits_is_refused_and_their_target_stays_active()
    {
        // Two admins ban each other: B's ban of A has passed the caller check and waits for the rows; meanwhile A's ban of B commits
        // (played here by the holder). B's ban must then see that B is no longer active and answer 403, so A stays an active admin.
        await using var env = await AuthEnv.CreateAsync(pg);
        var a = await SignUpAsync(env, "mutual-a@example.test", admin: true);
        var b = await SignUpAsync(env, "mutual-b@example.test", admin: true);
        await using var holder = await OpenAsync(env.ConnectionString);
        await ExecOnAsync(holder, "BEGIN");
        await ExecOnAsync(holder, $"SELECT 1 FROM users WHERE id IN ('{a.Id}', '{b.Id}') FOR NO KEY UPDATE");
        var banning = PostAsync(env, $"/admin/users/{a.Id}/ban", b.Token);
        Assert.True(await WaitUntilAsync(() => BanIsWaitingForARowLockAsync(env.ConnectionString)), await ActivityAsync(env.ConnectionString));
        await ExecOnAsync(holder, $"UPDATE users SET status = 'banned', banned_at = now() WHERE id = '{b.Id}'");
        await ExecOnAsync(holder, "COMMIT");
        var reply = await banning;
        Assert.Equal(403, reply.Status);
        Assert.Equal("active", await ScalarAsync<string>(env.ConnectionString, "SELECT status FROM users WHERE id = @id", ("id", a.Id)));
    }

    private static async Task ExecOnAsync(NpgsqlConnection c, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteScalarAsync();
    }
}
