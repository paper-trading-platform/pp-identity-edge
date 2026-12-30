using System.Security.Cryptography;
using System.Text.Json;
using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Auth.Tests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Auth.Tests.Tokens;

// POST /refresh and POST /logout against the real application and a real PostgreSQL (docs/wp/E1.5.md).
[Collection(PostgresCollection.Name)]
public class RefreshTests(PostgresFixture pg)
{
    private static string NewPassword() => "pw-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10));

    private static async Task<T> ScalarAsync<T>(string cs, string sql, params (string, object)[] args)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecAsync(string cs, string sql, params (string, object)[] args)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed record Session(Guid UserId, string Cookie, string AccessToken);

    private static string CookieValue(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("pp_refresh=", StringComparison.Ordinal)).Split(';')[0]["pp_refresh=".Length..];

    private static async Task<(string Email, string Password)> RegisterAsync(AuthEnv env, string email)
    {
        var password = NewPassword();
        Assert.Equal(201, (await env.PostJsonAsync("/register", JsonSerializer.Serialize(new { email, password }))).Status);
        return (email, password);
    }

    private static async Task<Session> LoginAsync(AuthEnv env, string email, string password)
    {
        using var response = await env.PostRawAsync("/login", JsonSerializer.Serialize(new { email, password }));
        Assert.Equal(200, (int)response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return new Session(body.GetProperty("userId").GetGuid(), CookieValue(response), body.GetProperty("accessToken").GetString()!);
    }

    private static async Task<Session> NewSessionAsync(AuthEnv env, string email)
    {
        var (e, p) = await RegisterAsync(env, email);
        return await LoginAsync(env, e, p);
    }

    private static async Task<HttpResponseMessage> PostAsync(AuthEnv env, string url, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", "pp_refresh=" + cookie);
        return await env.Client.SendAsync(request);
    }

    private static string Fingerprint(HttpResponseMessage r, string body) =>
        string.Join("|", r.Headers.Select(h => h.Key + "=" + string.Join(",", h.Value)).Where(h => !h.StartsWith("Date=", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        + "|" + r.Content.Headers.ContentType + "|" + (int)r.StatusCode + "|" + body;

    private static Task<long> FamilySizeAsync(AuthEnv env, Guid userId) =>
        ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u", ("u", userId));

    private static Task<long> LiveTokensAsync(AuthEnv env, Guid userId) =>
        ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND consumed_at IS NULL AND revoked_at IS NULL", ("u", userId));

    // ---- refresh ----

    [Fact]
    public async Task Refresh_gives_a_new_access_token_and_a_different_cookie_and_consumes_the_old_one()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "rot@example.test");
        using var response = await PostAsync(env, "/refresh", s.Cookie);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(200, (int)response.StatusCode);
        var body = JsonDocument.Parse(text).RootElement;
        var newCookie = CookieValue(response);
        Assert.NotEqual(s.Cookie, newCookie);
        Assert.NotEqual(s.AccessToken, body.GetProperty("accessToken").GetString());
        Assert.DoesNotContain(newCookie, text); // the cookie value is never in the body
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var attributes = response.Headers.GetValues("Set-Cookie").Single().Split(';').Select(a => a.Trim()).ToArray();
        Assert.Equal(["HttpOnly", "Max-Age=604800", "Path=/api/auth", "SameSite=Strict", "Secure"], attributes.Skip(1).Order(StringComparer.Ordinal).ToArray());

        Assert.Equal(2, await FamilySizeAsync(env, s.UserId));
        Assert.Equal(1, await ScalarAsync<long>(env.ConnectionString, "SELECT count(DISTINCT family_id) FROM refresh_tokens WHERE user_id = @u", ("u", s.UserId)));
        Assert.Equal(1, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND consumed_at IS NOT NULL AND replaced_by IS NOT NULL", ("u", s.UserId)));
        // the new access token works, the new cookie refreshes again
        using var me = new HttpRequestMessage(HttpMethod.Get, "/me");
        me.Headers.TryAddWithoutValidation("Authorization", "Bearer " + body.GetProperty("accessToken").GetString());
        Assert.Equal(200, (int)(await env.Client.SendAsync(me)).StatusCode);
        using var again = await PostAsync(env, "/refresh", newCookie);
        Assert.Equal(200, (int)again.StatusCode);
    }

    [Fact]
    public async Task Only_a_hash_of_the_token_is_stored_and_no_log_line_holds_a_cookie_or_token()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "hash@example.test");
        using var response = await PostAsync(env, "/refresh", s.Cookie);
        var fresh = CookieValue(response);
        await PostAsync(env, "/refresh", s.Cookie); // a reuse, which logs the most
        var stored = await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE token_hash = @h", ("h", TokenIssuer.Hash(fresh)));
        Assert.Equal(1, stored);
        Assert.Equal(0, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE encode(token_hash, 'escape') = @v OR encode(token_hash, 'base64') LIKE '%' || @v || '%'", ("v", fresh)));
        foreach (var secret in new[] { s.Cookie, fresh, Convert.ToHexString(TokenIssuer.Hash(fresh)), Convert.ToBase64String(TokenIssuer.Hash(fresh)) })
        {
            Assert.DoesNotContain(env.Logs.Lines, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task A_reused_token_is_401_and_kills_the_whole_family_including_the_new_token()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "reuse@example.test");
        using var first = await PostAsync(env, "/refresh", s.Cookie);
        var newCookie = CookieValue(first);
        using var replay = await PostAsync(env, "/refresh", s.Cookie);
        Assert.Equal(401, (int)replay.StatusCode);
        using var afterwards = await PostAsync(env, "/refresh", newCookie); // the thief's replay also ended the owner's session
        Assert.Equal(401, (int)afterwards.StatusCode);
        Assert.Equal(0, await LiveTokensAsync(env, s.UserId));
        Assert.Equal(1, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND revoked_at IS NOT NULL AND consumed_at IS NULL", ("u", s.UserId))); // the newest token is revoked
    }

    [Fact]
    public async Task Every_kind_of_bad_token_gets_the_same_401_with_a_cleared_cookie()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var expired = await NewSessionAsync(env, "expired@example.test");
        var revoked = await NewSessionAsync(env, "revoked@example.test");
        var reused = await NewSessionAsync(env, "reused@example.test");
        await ExecAsync(env.ConnectionString, "UPDATE refresh_tokens SET issued_at = now() - interval '9 days', expires_at = now() - interval '2 days' WHERE user_id = @u", ("u", expired.UserId));
        await ExecAsync(env.ConnectionString, "UPDATE refresh_tokens SET revoked_at = now() WHERE user_id = @u", ("u", revoked.UserId));
        await PostAsync(env, "/refresh", reused.Cookie);

        var cases = new (string Name, string? Cookie)[]
        {
            ("no cookie", null), ("empty", ""), ("junk", "not-a-token"), ("unknown", Base64Url(RandomNumberGenerator.GetBytes(32))), ("huge", new string('a', 10_000)),
            ("expired", expired.Cookie), ("revoked", revoked.Cookie), ("reused", reused.Cookie),
        };
        string? reference = null;
        foreach (var (name, cookie) in cases)
        {
            using var response = await PostAsync(env, "/refresh", cookie);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == System.Net.HttpStatusCode.Unauthorized, name);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("urn:pptrade:problem:refresh-invalid", JsonDocument.Parse(text).RootElement.GetProperty("type").GetString());
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
            Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("pp_refresh=;", StringComparison.Ordinal) && c.Contains("Max-Age=0"));
            reference ??= Fingerprint(response, text);
            Assert.True(reference == Fingerprint(response, text), name + " differs from the others");
        }
    }

    private static string Base64Url(byte[] bytes) => Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(bytes);

    [Fact]
    public async Task A_banned_or_deleted_user_cannot_refresh_and_the_family_is_revoked()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var banned = await NewSessionAsync(env, "banned@example.test");
        var deleted = await NewSessionAsync(env, "deleted@example.test");
        var fine = await NewSessionAsync(env, "fine@example.test");
        await ExecAsync(env.ConnectionString, "UPDATE users SET status = 'banned', banned_at = now() WHERE id = @u", ("u", banned.UserId));
        await ExecAsync(env.ConnectionString, "DELETE FROM users WHERE id = @u", ("u", deleted.UserId));
        Assert.Equal(401, (int)(await PostAsync(env, "/refresh", banned.Cookie)).StatusCode);
        Assert.Equal(401, (int)(await PostAsync(env, "/refresh", deleted.Cookie)).StatusCode);
        Assert.Equal(200, (int)(await PostAsync(env, "/refresh", fine.Cookie)).StatusCode);
        Assert.Equal(0, await LiveTokensAsync(env, banned.UserId));
        Assert.Equal(await FamilySizeAsync(env, banned.UserId), await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND (revoked_at IS NOT NULL OR consumed_at IS NOT NULL)", ("u", banned.UserId)));
        Assert.Equal(1, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND revoked_at IS NOT NULL", ("u", banned.UserId)));
    }

    [Fact]
    public async Task The_new_access_token_has_the_current_roles_and_permissions()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "promoted@example.test");
        await ExecAsync(env.ConnectionString, "INSERT INTO user_roles (user_id, role) VALUES (@u, 'admin')", ("u", s.UserId));
        using var response = await PostAsync(env, "/refresh", s.Cookie);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["instruments:manage", "orders:write", "replay:control", "users:manage"], body.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).ToArray());
        var jwt = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(body.GetProperty("accessToken").GetString());
        Assert.Contains("replay:control", jwt.GetPayloadValue<string[]>("perms"));
    }

    [Fact]
    public async Task Twenty_parallel_refreshes_with_one_cookie_give_exactly_one_success()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "race@example.test");
        var gate = new TaskCompletionSource();
        var calls = Enumerable.Range(0, 20).Select(async _ =>
        {
            await gate.Task;
            using var r = await PostAsync(env, "/refresh", s.Cookie);
            return (int)r.StatusCode;
        }).ToArray();
        gate.SetResult();
        var statuses = await Task.WhenAll(calls);
        Assert.Equal(1, statuses.Count(x => x == 200));
        Assert.Equal(19, statuses.Count(x => x == 401));
        Assert.Equal(2, await FamilySizeAsync(env, s.UserId)); // one new row, not several
        Assert.Equal(1, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND consumed_at IS NOT NULL", ("u", s.UserId)));
        Assert.Equal(0, await LiveTokensAsync(env, s.UserId)); // the losers looked like a replay: the family is dead, the winner's new token too
    }

    [Fact]
    public async Task A_refresh_token_is_not_an_access_token()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "asbearer@example.test");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + s.Cookie);
        Assert.Equal(401, (int)(await env.Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Refresh_is_rate_limited_per_address()
    {
        await using var env = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_REFRESH_RATE_PER_MINUTE"] = "3" });
        var statuses = new List<int>();
        for (var i = 0; i < 5; i++) statuses.Add((int)(await PostAsync(env, "/refresh", null)).StatusCode);
        Assert.Equal([401, 401, 401, 429, 429], statuses);
        using var limited = await PostAsync(env, "/refresh", null);
        Assert.Contains("no-store", limited.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Responses_validate_against_the_pinned_contract()
    {
        var tokens = ContractFiles.Schema("contracts/openapi/auth.yaml", "TokenResponse");
        var problem = ContractFiles.Schema("contracts/openapi/common.yaml", "Problem");
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "contract2@example.test");
        using var ok = await PostAsync(env, "/refresh", s.Cookie);
        ContractFiles.AssertValid(tokens, JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement);
        using var bad = await PostAsync(env, "/refresh", s.Cookie);
        ContractFiles.AssertValid(problem, JsonDocument.Parse(await bad.Content.ReadAsStringAsync()).RootElement);
    }

    // ---- logout ----

    [Fact]
    public async Task Logout_is_204_clears_the_cookie_and_kills_the_session()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "bye@example.test");
        using var refreshed = await PostAsync(env, "/refresh", s.Cookie); // a family of two tokens
        var current = CookieValue(refreshed);
        using var response = await PostAsync(env, "/logout", current);
        Assert.Equal(204, (int)response.StatusCode);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("pp_refresh=;", StringComparison.Ordinal) && c.Contains("Max-Age=0") && c.Contains("Path=/api/auth"));
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(401, (int)(await PostAsync(env, "/refresh", current)).StatusCode);
        Assert.Equal(401, (int)(await PostAsync(env, "/refresh", s.Cookie)).StatusCode);
        Assert.Equal(0, await LiveTokensAsync(env, s.UserId));
    }

    [Fact]
    public async Task Logout_always_answers_the_same_204_and_leaves_another_session_of_the_user_alone()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (email, password) = await RegisterAsync(env, "twice@example.test");
        var phone = await LoginAsync(env, email, password);
        var laptop = await LoginAsync(env, email, password);
        var answers = new List<string>();
        foreach (var cookie in new string?[] { phone.Cookie, phone.Cookie, null, "", "junk", Base64Url(RandomNumberGenerator.GetBytes(32)) })
        {
            using var r = await PostAsync(env, "/logout", cookie);
            Assert.Equal(204, (int)r.StatusCode);
            answers.Add(Fingerprint(r, await r.Content.ReadAsStringAsync()));
        }
        Assert.Single(answers.Distinct());
        Assert.Equal(200, (int)(await PostAsync(env, "/refresh", laptop.Cookie)).StatusCode); // another family is alive
        Assert.Equal(401, (int)(await PostAsync(env, "/refresh", phone.Cookie)).StatusCode);
    }

    [Fact]
    public async Task Logout_is_rate_limited_per_address()
    {
        await using var env = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_LOGOUT_RATE_PER_MINUTE"] = "2" });
        var statuses = new List<int>();
        for (var i = 0; i < 4; i++) statuses.Add((int)(await PostAsync(env, "/logout", null)).StatusCode);
        Assert.Equal([204, 204, 429, 429], statuses);
    }

    // ---- pruning ----

    [Fact]
    public async Task The_pruner_deletes_only_rows_that_expired_more_than_a_day_ago()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "prune@example.test");
        var family = Guid.NewGuid();
        async Task InsertAsync(string name, string issued, string expires, bool consumed)
        {
            var id = Guid.NewGuid();
            await ExecAsync(env.ConnectionString,
                $"INSERT INTO refresh_tokens (id, user_id, token_hash, family_id, issued_at, expires_at, consumed_at) VALUES (@id, @u, @h, @f, now() - interval '{issued}', now() - interval '{expires}', {(consumed ? "now() - interval '" + issued + "' + interval '1 second'" : "NULL")})",
                ("id", id), ("u", s.UserId), ("h", SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name))), ("f", family));
        }
        await InsertAsync("old", "10 days", "3 days", false);
        await InsertAsync("old-consumed", "10 days", "2 days", true);
        await InsertAsync("recent", "8 days", "1 hour", false);
        await InsertAsync("recent-consumed", "8 days", "2 hours", true);
        var live = await FamilySizeAsync(env, s.UserId);

        await using var scope = env.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        var deleted = await RefreshTokenPruner.PruneAsync(db, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(2, deleted);
        Assert.Equal(live - 2, await FamilySizeAsync(env, s.UserId));
        Assert.Equal(0, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND expires_at < now() - interval '1 day'", ("u", s.UserId)));
        Assert.Equal(200, (int)(await PostAsync(env, "/refresh", s.Cookie)).StatusCode); // the live session survived
    }

    // ---- found by the fresh-context review of E1.5 ----

    [Fact]
    public async Task A_logout_that_overlaps_a_refresh_in_flight_still_leaves_no_live_token()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var s = await NewSessionAsync(env, "overlap@example.test");
        var hash = TokenIssuer.Hash(s.Cookie);

        // a refresh that has consumed the old token and stored the new one, but not committed yet
        await using var refreshScope = env.Services.CreateAsyncScope();
        var refreshDb = refreshScope.ServiceProvider.GetRequiredService<AuthDbContext>();
        await using var tx = await refreshDb.Database.BeginTransactionAsync();
        var family = await refreshDb.RefreshTokens.AsNoTracking().Where(t => t.TokenHash == hash).Select(t => t.FamilyId).SingleAsync();
        await refreshDb.Database.ExecuteSqlInterpolatedAsync($"UPDATE refresh_tokens SET consumed_at = GREATEST(now(), issued_at) WHERE token_hash = {hash}");
        refreshDb.RefreshTokens.Add(new RefreshTokenRow
        {
            Id = Guid.NewGuid(),
            UserId = s.UserId,
            TokenHash = TokenIssuer.Hash("the-new-token"),
            FamilyId = family,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
        });
        await refreshDb.SaveChangesAsync();

        // the logout starts now and has to wait for the refresh
        await using var logoutScope = env.Services.CreateAsyncScope();
        var logout = Task.Run(() => RefreshSessions.RevokeFamilyAsync(logoutScope.ServiceProvider.GetRequiredService<AuthDbContext>(), family, DateTimeOffset.UtcNow, CancellationToken.None));
        await Task.Delay(500);
        Assert.False(logout.IsCompleted); // it is blocked on the row the refresh holds
        await tx.CommitAsync();
        await logout;

        Assert.Equal(0, await LiveTokensAsync(env, s.UserId)); // the token the refresh stored while the logout ran is revoked too
        Assert.Equal(0, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND revoked_at IS NULL AND consumed_at IS NULL", ("u", s.UserId)));
    }
}
