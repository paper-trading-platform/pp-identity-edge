using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Npgsql;

namespace Auth.Tests.Persistence;

// The schema's promises and the admin seed, proved against a real PostgreSQL (docs/wp/E1.1.md).
[Collection(PostgresCollection.Name)]
public class SchemaAndSeedTests(PostgresFixture pg)
{
    private const string CheckViolation = "23514";
    private const string UniqueViolation = "23505";

    // Passwords are made at run time, never committed.
    private static string RandomPassword() => "pw-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));

    private sealed record Run(int Code, string Out, string Err);

    private static async Task<Run> MigrateAsync(string cs, string? email = null, string? password = null)
    {
        var env = new Dictionary<string, string?>
        {
            ["AUTH_DB_CONNECTION"] = cs,
            ["ADMIN_EMAIL"] = email,
            ["ADMIN_PASSWORD"] = password,
        };
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await MigrateCommand.RunAsync(k => env.GetValueOrDefault(k), stdout, stderr);
        return new Run(code, stdout.ToString(), stderr.ToString());
    }

    private async Task<string> MigratedAsync()
    {
        var cs = await pg.NewDatabaseAsync();
        var r = await MigrateAsync(cs); // no admin variables: allowed only when an admin exists, so seed one first
        if (r.Code != 0) r = await MigrateAsync(cs, "seed-admin@example.test", RandomPassword());
        Assert.Equal(0, r.Code);
        return cs;
    }

    private static async Task<int> ExecAsync(string cs, string sql, params (string, object?)[] args)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string cs, string sql, params (string, object?)[] args)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<string> SqlStateOfAsync(Func<Task> action) =>
        (await Assert.ThrowsAsync<PostgresException>(action)).SqlState;

    private static string FakeHash() => "$argon2id$v=19$m=19456,t=2,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g";

    private static Task<int> UserAsync(string cs, Guid id, string email, string? hash = null) => ExecAsync(cs,
        "INSERT INTO users (id, email, password_hash) VALUES (@id, @e, @h)", ("id", id), ("e", email), ("h", hash ?? FakeHash()));

    private static Task<int> TokenAsync(string cs, Guid user, byte[] hash, DateTimeOffset? expires = null) => ExecAsync(cs,
        "INSERT INTO refresh_tokens (id, user_id, token_hash, family_id, issued_at, expires_at) VALUES (@id, @u, @h, @f, @i, @x)",
        ("id", Guid.NewGuid()), ("u", user), ("h", hash), ("f", Guid.NewGuid()), ("i", DateTimeOffset.UtcNow),
        ("x", expires ?? DateTimeOffset.UtcNow.AddDays(7)));

    private static byte[] Hash32() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    private static readonly string[] Tables = ["users", "user_roles", "refresh_tokens"];

    private static async Task<long> TableCountAsync(string cs) => await ScalarAsync<long>(cs,
        "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('users','user_roles','refresh_tokens')");

    [Fact]
    public async Task Migration_AppliesToAnEmptyDatabase_AndAgainChangesNothing()
    {
        var cs = await pg.NewDatabaseAsync();
        var pw = RandomPassword();
        Assert.Equal(0, (await MigrateAsync(cs, "admin@example.test", pw)).Code);
        Assert.Equal(3L, await TableCountAsync(cs));
        var history = await ScalarAsync<string>(cs, "SELECT string_agg(\"MigrationId\", ',' ORDER BY \"MigrationId\") FROM \"__EFMigrationsHistory\"");
        var users = await ScalarAsync<long>(cs, "SELECT count(*) FROM users");

        Assert.Equal(0, (await MigrateAsync(cs, "admin@example.test", pw)).Code); // a second run

        Assert.Equal(history, await ScalarAsync<string>(cs, "SELECT string_agg(\"MigrationId\", ',' ORDER BY \"MigrationId\") FROM \"__EFMigrationsHistory\""));
        Assert.Equal(users, await ScalarAsync<long>(cs, "SELECT count(*) FROM users"));
        Assert.Equal(3L, await TableCountAsync(cs));
    }

    [Fact]
    public async Task Users_EmailIsUniqueIgnoringCase()
    {
        var cs = await MigratedAsync();
        await UserAsync(cs, Guid.NewGuid(), "A@x.io");
        Assert.Equal(UniqueViolation, await SqlStateOfAsync(() => UserAsync(cs, Guid.NewGuid(), "a@x.io")));
        Assert.Equal(UniqueViolation, await SqlStateOfAsync(() => UserAsync(cs, Guid.NewGuid(), "A@X.IO")));

        // two parallel inserts of one new address: exactly one wins
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(async i =>
        {
            try
            {
                await UserAsync(cs, Guid.NewGuid(), i == 0 ? "Race@x.io" : "race@X.io");
                return "ok";
            }
            catch (PostgresException e)
            {
                return e.SqlState;
            }
        }));
        Assert.Equal(1, results.Count(r => r == "ok"));
        Assert.Equal(1, results.Count(r => r == UniqueViolation));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" a@x.io")]
    [InlineData("a@x.io ")]
    [InlineData("ab")]
    [InlineData("a@x.io\n")]
    [InlineData("a\t@x.io")]
    [InlineData("a b@x.io")]
    public async Task Users_EmailMustBeTrimmedAndNotEmpty(string email)
    {
        var cs = await MigratedAsync();
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => UserAsync(cs, Guid.NewGuid(), email)));
    }

    [Fact]
    public async Task Users_PasswordColumnCanOnlyHoldAnArgon2idHash()
    {
        var cs = await MigratedAsync();
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => UserAsync(cs, Guid.NewGuid(), "p@x.io", hash: "hunter2-in-plain-text")));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => UserAsync(cs, Guid.NewGuid(), "q@x.io", hash: "$argon2i$v=19$m=1,t=1,p=1$a$b")));
        Assert.Equal(1, await UserAsync(cs, Guid.NewGuid(), "ok@x.io"));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs, "UPDATE users SET status = 'deleted' WHERE email = 'ok@x.io'")));
        Assert.Equal(1, await ExecAsync(cs, "UPDATE users SET status = 'banned', banned_at = now() WHERE email = 'ok@x.io'"));
    }

    [Fact]
    public async Task UserRoles_OnlyKnownRoles_OncePerUser_AndRemovedWithTheUser()
    {
        var cs = await MigratedAsync();
        var id = Guid.NewGuid();
        await UserAsync(cs, id, "r@x.io");
        Assert.Equal(1, await ExecAsync(cs, "INSERT INTO user_roles (user_id, role) VALUES (@u, 'trader')", ("u", id)));
        Assert.Equal(UniqueViolation, await SqlStateOfAsync(() => ExecAsync(cs, "INSERT INTO user_roles (user_id, role) VALUES (@u, 'trader')", ("u", id))));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs, "INSERT INTO user_roles (user_id, role) VALUES (@u, 'root')", ("u", id))));
        Assert.Equal("23503", await SqlStateOfAsync(() => ExecAsync(cs, "INSERT INTO user_roles (user_id, role) VALUES (@u, 'admin')", ("u", Guid.NewGuid()))));
        await ExecAsync(cs, "DELETE FROM users WHERE id = @u", ("u", id));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM user_roles WHERE user_id = @u", ("u", id)));
    }

    [Fact]
    public async Task RefreshTokens_HashIsUnique_AndNoPlainTokenColumn()
    {
        var cs = await MigratedAsync();
        var user = Guid.NewGuid();
        await UserAsync(cs, user, "t@x.io");
        var hash = Hash32();
        Assert.Equal(1, await TokenAsync(cs, user, hash));
        Assert.Equal(UniqueViolation, await SqlStateOfAsync(() => TokenAsync(cs, user, hash)));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => TokenAsync(cs, user, [1, 2, 3]))); // not a SHA-256 digest
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => TokenAsync(cs, user, Hash32(), DateTimeOffset.UtcNow.AddDays(-1))));

        // only the hash is stored: there is no column that could hold the token itself
        var columns = await ScalarAsync<string>(cs,
            "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'refresh_tokens'");
        Assert.Equal("consumed_at,expires_at,family_id,id,issued_at,replaced_by,revoked_at,token_hash,user_id", columns);
        Assert.Equal("bytea", await ScalarAsync<string>(cs,
            "SELECT data_type FROM information_schema.columns WHERE table_name = 'refresh_tokens' AND column_name = 'token_hash'"));
    }

    [Fact]
    public async Task Users_EmailAndDisplayNameLengthsAreBounded()
    {
        var cs = await MigratedAsync();
        var longLocal = new string('a', 243); // 243 + "@example.io" (11) = 254, the limit
        Assert.Equal(1, await UserAsync(cs, Guid.NewGuid(), longLocal + "@example.io"));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => UserAsync(cs, Guid.NewGuid(), longLocal + "b@example.io")));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs, "UPDATE users SET display_name = '' WHERE char_length(email) = 254")));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs, "UPDATE users SET display_name = @n WHERE char_length(email) = 254", ("n", new string('n', 51)))));
        Assert.Equal(1, await ExecAsync(cs, "UPDATE users SET display_name = @n WHERE char_length(email) = 254", ("n", new string('n', 50))));
    }

    [Fact]
    public async Task RefreshTokens_ReplacementAndTimestampsAreConsistent()
    {
        var cs = await MigratedAsync();
        var user = Guid.NewGuid();
        await UserAsync(cs, user, "c@x.io");
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var issued = DateTimeOffset.UtcNow;
        async Task Insert(Guid id) => await ExecAsync(cs,
            "INSERT INTO refresh_tokens (id, user_id, token_hash, family_id, issued_at, expires_at) VALUES (@id, @u, @h, @f, @i, @x)",
            ("id", id), ("u", user), ("h", Hash32()), ("f", Guid.NewGuid()), ("i", issued), ("x", issued.AddDays(7)));
        await Insert(a);
        await Insert(b);

        // replaced_by only after consumption, never by itself
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs, "UPDATE refresh_tokens SET replaced_by = @b WHERE id = @a", ("a", a), ("b", b))));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "UPDATE refresh_tokens SET consumed_at = @t, replaced_by = id WHERE id = @a", ("a", a), ("t", issued.AddMinutes(1)))));
        Assert.Equal(1, await ExecAsync(cs,
            "UPDATE refresh_tokens SET consumed_at = @t, replaced_by = @b WHERE id = @a", ("a", a), ("b", b), ("t", issued.AddMinutes(1))));
        // nothing happens before the token was issued
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "UPDATE refresh_tokens SET consumed_at = @t WHERE id = @b", ("b", b), ("t", issued.AddMinutes(-1)))));
        Assert.Equal(CheckViolation, await SqlStateOfAsync(() => ExecAsync(cs,
            "UPDATE refresh_tokens SET revoked_at = @t WHERE id = @b", ("b", b), ("t", issued.AddMinutes(-1)))));
        Assert.Equal(1, await ExecAsync(cs, "UPDATE refresh_tokens SET revoked_at = @t WHERE id = @b", ("b", b), ("t", issued.AddMinutes(2))));
    }

    [Fact]
    public async Task Seed_CreatesAdminOnce()
    {
        var cs = await pg.NewDatabaseAsync();
        var pw = RandomPassword();
        var first = await MigrateAsync(cs, "Admin@Example.test", pw);
        Assert.Equal(0, first.Code);
        var second = await MigrateAsync(cs, "Admin@Example.test", pw);
        Assert.Equal(0, second.Code);

        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM users"));
        Assert.Equal("admin,trader", await ScalarAsync<string>(cs, "SELECT string_agg(role, ',' ORDER BY role) FROM user_roles"));
        var hash = await ScalarAsync<string>(cs, "SELECT password_hash FROM users");
        Assert.True(PasswordHasher.Verify(pw, hash));
        Assert.StartsWith("$argon2id$", hash);
    }

    [Fact]
    public async Task Seed_DoesNotTouchAnExistingAdmin_EvenWithANewPassword()
    {
        var cs = await pg.NewDatabaseAsync();
        var pw = RandomPassword();
        await MigrateAsync(cs, "admin@example.test", pw);
        var before = await ScalarAsync<string>(cs, "SELECT password_hash FROM users");

        Assert.Equal(0, (await MigrateAsync(cs, "admin@example.test", RandomPassword())).Code);
        Assert.Equal(0, (await MigrateAsync(cs, "other@example.test", RandomPassword())).Code); // an admin exists: nothing is seeded

        Assert.Equal(before, await ScalarAsync<string>(cs, "SELECT password_hash FROM users"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM users"));
    }

    [Fact]
    public async Task Seed_ConcurrentRuns_LeaveOneAdmin()
    {
        var cs = await pg.NewDatabaseAsync();
        await MigrateAsync(cs, "first@example.test", RandomPassword()); // schema only matters here; remove the admin again
        await ExecAsync(cs, "DELETE FROM users");
        var pw = RandomPassword();
        var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => MigrateAsync(cs, "race-admin@example.test", pw)));
        Assert.All(runs, r => Assert.Equal(0, r.Code));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM users"));
    }

    [Fact]
    public async Task Seed_RefusesAnEmailThatBelongsToAPlainUser()
    {
        var cs = await MigratedAsync();
        await ExecAsync(cs, "DELETE FROM users");
        await UserAsync(cs, Guid.NewGuid(), "taken@example.test");
        var pw = RandomPassword();
        var run = await MigrateAsync(cs, "Taken@example.test", pw);
        Assert.NotEqual(0, run.Code); // never promotes an existing account
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM user_roles"));
        Assert.DoesNotContain(pw, run.Out + run.Err);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("admin@example.test", null)]
    [InlineData(null, "long-enough-password")]
    [InlineData("admin@example.test", "short")]
    [InlineData("not-an-email", "long-enough-password")]
    [InlineData("  ", "long-enough-password")]
    [InlineData("admin@example.test", "          ")] // only spaces
    [InlineData("admin@example.test", "x1234567890x1234567890x1234567890x1234567890x1234567890x1234567890x1234567890x1234567890x1234567890x1234567890x1234567890x1234567890")] // over 128 characters
    public async Task Seed_FailsClearly_WhenTheVariablesAreMissingOrWeak(string? email, string? password)
    {
        var cs = await pg.NewDatabaseAsync();
        var run = await MigrateAsync(cs, email, password);
        Assert.Equal(2, run.Code);
        Assert.Contains("ADMIN_", run.Err);
        var text = run.Out + run.Err;
        if (!string.IsNullOrWhiteSpace(password)) Assert.DoesNotContain(password, text);
        Assert.DoesNotContain(cs, text);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM users")); // nothing half-seeded
    }

    [Fact]
    public async Task Migrate_WithoutADatabaseVariable_ExitsWithTwoAndNamesOnlyTheVariable()
    {
        var stderr = new StringWriter();
        var code = await MigrateCommand.RunAsync(_ => null, new StringWriter(), stderr);
        Assert.Equal(2, code);
        Assert.Contains("AUTH_DB_CONNECTION", stderr.ToString());
    }

    [Fact]
    public async Task Seed_NeverStoresOrLogsThePassword()
    {
        var cs = await pg.NewDatabaseAsync();
        var pw = RandomPassword();
        var password = new NpgsqlConnectionStringBuilder(cs).Password;
        var run = await MigrateAsync(cs, "admin@example.test", pw);
        Assert.Equal(0, run.Code);
        var logged = run.Out + run.Err;
        Assert.DoesNotContain(pw, logged);
        Assert.DoesNotContain(await ScalarAsync<string>(cs, "SELECT password_hash FROM users"), logged); // nor the hash
        if (!string.IsNullOrEmpty(password)) Assert.DoesNotContain(password, logged); // nor the database password
        foreach (var table in Tables)
        {
            var dump = await ScalarAsync<string>(cs, $"SELECT coalesce(string_agg(t::text, ' '), '') FROM {table} t");
            Assert.DoesNotContain(pw, dump);
        }
    }
}
