using Auth.Api.Domain;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;

namespace Auth.Api.Infrastructure;

/// <summary>
/// `Auth.Api migrate`: applies the migrations, then seeds the admin user when no admin exists yet. Everything comes
/// from the environment: AUTH_DB_CONNECTION (an Npgsql connection string), ADMIN_EMAIL and ADMIN_PASSWORD. Nothing
/// printed here ever contains a secret: not the password, not its hash, not the connection string.
/// Exit codes: 0 done, 1 failed, 2 missing or weak configuration.
/// </summary>
public static class MigrateCommand
{
    private const int MinPasswordLength = 10;

    public static async Task<int> RunAsync(Func<string, string?> getenv, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        var connection = getenv("AUTH_DB_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection))
        {
            await stderr.WriteLineAsync("error: AUTH_DB_CONNECTION is not set (an Npgsql connection string)");
            return 2;
        }
        try
        {
            var options = new DbContextOptionsBuilder<AuthDbContext>().UseNpgsql(connection).Options;
            await using (var db = new AuthDbContext(options))
            {
                await db.Database.MigrateAsync(ct);
            }
            await stdout.WriteLineAsync("auth database: migrations applied");
            return await SeedAdminAsync(connection, getenv, stdout, stderr, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The type name only: messages from the driver can carry host names, and nothing here may carry a secret.
            await stderr.WriteLineAsync($"error: migrating the auth database failed: {e.GetType().Name}");
            return 1;
        }
    }

    private static async Task<int> SeedAdminAsync(string connection, Func<string, string?> getenv, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync(ct);

        if (await AdminExistsAsync(conn, null, ct))
        {
            // Note: any admin counts, even a banned one; a lost admin is recovered in the database, not by seeding again.
            await stdout.WriteLineAsync("admin user: already exists, left untouched (ADMIN_EMAIL and ADMIN_PASSWORD are ignored)");
            return 0;
        }

        var email = getenv("ADMIN_EMAIL")?.Trim();
        var password = getenv("ADMIN_PASSWORD");
        if (!ValidEmail(email) || password is null || password.Length < MinPasswordLength || password.Length > PasswordHasher.MaxPasswordLength
            || string.IsNullOrWhiteSpace(password))
        {
            await stderr.WriteLineAsync(
                $"error: no admin user exists yet: set ADMIN_EMAIL (an email address) and ADMIN_PASSWORD (at least {MinPasswordLength} and at most {PasswordHasher.MaxPasswordLength} characters, not only spaces)");
            return 2;
        }

        var hash = PasswordHasher.Hash(password); // before the lock: it takes tens of milliseconds
        await using var tx = await conn.BeginTransactionAsync(ct);
        // One seeder at a time, so that parallel runs (several replicas starting together) leave exactly one admin.
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('auth-admin-seed'))", conn, tx))
        {
            await lockCmd.ExecuteNonQueryAsync(ct);
        }
        if (await AdminExistsAsync(conn, tx, ct))
        {
            await stdout.WriteLineAsync("admin user: already exists, left untouched");
            return 0;
        }

        var id = Guid.CreateVersion7();
        try
        {
            await using (var insert = new NpgsqlCommand("INSERT INTO users (id, email, password_hash) VALUES (@id, @email, @hash)", conn, tx))
            {
                insert.Parameters.AddWithValue("id", id);
                insert.Parameters.AddWithValue("email", email!);
                insert.Parameters.AddWithValue("hash", hash);
                await insert.ExecuteNonQueryAsync(ct);
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // An ordinary account already has this address. Seeding must never promote it.
            await stderr.WriteLineAsync("error: ADMIN_EMAIL belongs to an existing non-admin account; refusing to promote it");
            return 1;
        }
        foreach (var role in new[] { "trader", "admin" }) // ADR-016: the seeded admin can also trade in demos
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO user_roles (user_id, role) VALUES (@id, @role)", conn, tx);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("role", role);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        await stdout.WriteLineAsync("admin user: created");
        return 0;
    }

    private static async Task<bool> AdminExistsAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM user_roles WHERE role = 'admin')", conn, tx);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static bool ValidEmail(string? email) =>
        email is { Length: >= 3 and <= 254 } && !email.Any(char.IsWhiteSpace)
        && email.IndexOf('@') is > 0 and var at && at < email.Length - 1 && email.IndexOf('@', at + 1) < 0;
}

/// <summary>For `dotnet ef migrations add`. The connection string is a placeholder; nothing connects at design time.</summary>
public sealed class AuthDbContextFactory : IDesignTimeDbContextFactory<AuthDbContext>
{
    public AuthDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AuthDbContext>().UseNpgsql("Host=design-time-only").Options);
}
