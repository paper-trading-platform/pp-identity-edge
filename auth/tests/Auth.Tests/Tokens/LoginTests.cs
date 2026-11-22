using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Auth.Api.Domain;
using Auth.Tests.Persistence;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Auth.Tests.Tokens;

// POST /login against the real application and a real PostgreSQL (docs/wp/E1.3.md). Passwords are made at run time, never committed.
[Collection(PostgresCollection.Name)]
public class LoginTests(PostgresFixture pg)
{
    private static string NewPassword() => "pw-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10));

    private static string Body(string email, string password) => JsonSerializer.Serialize(new { email, password });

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

    private static async Task<string> RegisterAsync(AuthEnv env, string email, string? password = null)
    {
        password ??= NewPassword();
        Assert.Equal(201, (await env.PostJsonAsync("/register", Body(email, password))).Status);
        return password;
    }

    private static async Task<(int Status, string Text, HttpResponseMessage Response)> LoginAsync(AuthEnv env, string email, string password)
    {
        var response = await env.PostRawAsync("/login", Body(email, password));
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    private static string RefreshCookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("pp_refresh=", StringComparison.Ordinal));

    private static async Task<TokenValidationResult> ValidateAsync(string token, SecurityKey key) =>
        await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            IssuerSigningKey = key,
            ValidIssuer = "pptrade-auth",
            ValidAudience = "pptrade",
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.Zero,
        });

    [Fact]
    public async Task Login_returns_a_15_minute_RS256_token_with_perms_roles_and_sub()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = await RegisterAsync(env, "login@example.test");
        var (status, text, response) = await LoginAsync(env, "login@example.test", password);
        Assert.Equal(200, status);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["accessToken", "expiresIn", "permissions", "roles", "tokenType", "userId"], body.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal("Bearer", body.GetProperty("tokenType").GetString());
        Assert.Equal(900, body.GetProperty("expiresIn").GetInt32());
        Assert.Equal(["trader"], body.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray());
        Assert.Equal(["orders:write"], body.GetProperty("permissions").EnumerateArray().Select(r => r.GetString()!).ToArray());

        var token = body.GetProperty("accessToken").GetString()!;
        var result = await ValidateAsync(token, TestKeys.PublicKey());
        Assert.True(result.IsValid, result.Exception?.Message);
        var jwt = new JsonWebToken(token);
        Assert.Equal("RS256", jwt.Alg);
        Assert.Equal("JWT", jwt.Typ);
        Assert.False(string.IsNullOrEmpty(jwt.Kid));
        Assert.Equal(body.GetProperty("userId").GetString(), jwt.Subject);
        Assert.Equal(900, new DateTimeOffset(jwt.ValidTo).ToUnixTimeSeconds() - new DateTimeOffset(jwt.IssuedAt).ToUnixTimeSeconds());
        Assert.Equal(["orders:write"], jwt.GetPayloadValue<string[]>("perms"));
        Assert.Equal(["trader"], jwt.GetPayloadValue<string[]>("roles"));
        Assert.False(string.IsNullOrEmpty(jwt.Id));
    }

    [Fact]
    public async Task Login_token_does_not_verify_after_a_change_with_another_key_or_with_alg_none()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = await RegisterAsync(env, "tamper@example.test");
        var (_, text, _) = await LoginAsync(env, "tamper@example.test", password);
        var token = JsonDocument.Parse(text).RootElement.GetProperty("accessToken").GetString()!;
        var parts = token.Split('.');

        // a changed byte in the signature
        var sig = parts[2].ToCharArray();
        sig[10] = sig[10] == 'A' ? 'B' : 'A';
        Assert.False((await ValidateAsync(parts[0] + "." + parts[1] + "." + new string(sig), TestKeys.PublicKey())).IsValid);
        // another key
        Assert.False((await ValidateAsync(token, new RsaSecurityKey(RSA.Create(2048)))).IsValid);
        // a changed payload (perms widened) with the old signature
        var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Base64UrlEncoder.Decode(parts[1]))!;
        var widened = JsonSerializer.Serialize(payload.ToDictionary(p => p.Key, p => p.Key == "perms" ? JsonSerializer.SerializeToElement(new[] { "orders:write", "replay:control" }) : p.Value));
        Assert.False((await ValidateAsync(parts[0] + "." + Base64UrlEncoder.Encode(widened) + "." + parts[2], TestKeys.PublicKey())).IsValid);
        // alg none
        var none = Base64UrlEncoder.Encode("""{"alg":"none","typ":"JWT"}""") + "." + parts[1] + ".";
        Assert.False((await ValidateAsync(none, TestKeys.PublicKey())).IsValid);
    }

    [Fact]
    public async Task Login_sets_the_refresh_cookie_with_every_flag_and_stores_only_its_hash()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = await RegisterAsync(env, "cookie@example.test");
        var (_, text, response) = await LoginAsync(env, "cookie@example.test", password);
        var cookie = RefreshCookie(response);
        var attributes = cookie.Split(';').Select(a => a.Trim()).ToArray();
        Assert.Contains("HttpOnly", attributes);
        Assert.Contains("Secure", attributes);
        Assert.Contains("SameSite=Strict", attributes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Path=/api/auth", attributes);
        Assert.Contains("Max-Age=604800", attributes);
        var value = attributes[0]["pp_refresh=".Length..];
        Assert.True(value.Length >= 43, "a 32-byte token in base64url is at least 43 characters");
        Assert.DoesNotContain(value, text); // never in the body

        Assert.Equal(1L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens"));
        var stored = await ScalarAsync<byte[]>(env.ConnectionString, "SELECT token_hash FROM refresh_tokens");
        Assert.Equal(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)), stored);
        var row = await ScalarAsync<string>(env.ConnectionString, "SELECT refresh_tokens::text FROM refresh_tokens");
        Assert.DoesNotContain(value, row);
        var days = await ScalarAsync<decimal>(env.ConnectionString, "SELECT extract(epoch FROM expires_at - issued_at) / 86400 FROM refresh_tokens");
        Assert.Equal(7.0, (double)days, 3);
        Assert.True(await ScalarAsync<bool>(env.ConnectionString, "SELECT consumed_at IS NULL AND revoked_at IS NULL AND replaced_by IS NULL FROM refresh_tokens"));
    }

    [Fact]
    public async Task Login_two_logins_make_two_families()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = await RegisterAsync(env, "family@example.test");
        await LoginAsync(env, "family@example.test", password);
        await LoginAsync(env, "family@example.test", password);
        Assert.Equal(2L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(DISTINCT family_id) FROM refresh_tokens"));
        Assert.Equal(2L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(DISTINCT token_hash) FROM refresh_tokens"));
    }

    [Fact]
    public async Task Login_failures_are_byte_identical_for_every_reason()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = await RegisterAsync(env, "known@example.test");
        var bannedPassword = await RegisterAsync(env, "banned@example.test");
        await ExecAsync(env.ConnectionString, "UPDATE users SET status = 'banned' WHERE email = 'banned@example.test'");

        var wrong = await LoginAsync(env, "known@example.test", "not-the-password-0");
        var unknown = await LoginAsync(env, "nobody@example.test", password);
        var banned = await LoginAsync(env, "banned@example.test", bannedPassword);
        var shortPw = await LoginAsync(env, "known@example.test", "short");
        var emptyPw = await LoginAsync(env, "known@example.test", "");
        foreach (var r in new[] { wrong, unknown, banned, shortPw, emptyPw })
        {
            Assert.Equal(401, r.Status);
            Assert.Equal("application/problem+json", r.Response.Content.Headers.ContentType?.MediaType);
            Assert.False(r.Response.Headers.Contains("Set-Cookie"));
        }
        Assert.Equal(wrong.Text, unknown.Text);
        Assert.Equal(wrong.Text, banned.Text);
        Assert.Equal(wrong.Text, shortPw.Text);
        Assert.Equal(wrong.Text, emptyPw.Text);
        var problem = JsonDocument.Parse(wrong.Text).RootElement;
        Assert.Equal("urn:pptrade:problem:invalid-credentials", problem.GetProperty("type").GetString());
        Assert.DoesNotContain("known", wrong.Text); // no part of the input, no hint which half was wrong
        Assert.Equal(0L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens"));
    }

    [Fact]
    public async Task Login_takes_about_the_same_time_for_an_unknown_email_and_a_wrong_password()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        await RegisterAsync(env, "timing@example.test");
        await RegisterAsync(env, "timingbanned@example.test", "banned-password-1");
        await ExecAsync(env.ConnectionString, "UPDATE users SET status = 'banned' WHERE email = 'timingbanned@example.test'");
        await LoginAsync(env, "timing@example.test", "warm-up-password-1"); // load everything once

        async Task<double> MedianMsAsync(string email, string password)
        {
            var times = new List<double>();
            for (var i = 0; i < 9; i++)
            {
                var sw = Stopwatch.StartNew();
                await LoginAsync(env, email, password);
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            return times[4];
        }

        var wrong = await MedianMsAsync("timing@example.test", "wrong-password-123");
        var unknown = await MedianMsAsync("nobody@example.test", "wrong-password-123");
        var banned = await MedianMsAsync("timingbanned@example.test", "banned-password-1");
        Assert.InRange(unknown / wrong, 0.5, 2.0); // without the dummy hash an unknown email costs a few milliseconds, a wrong password about 50
        Assert.InRange(banned / wrong, 0.5, 2.0);
    }

    [Theory]
    [InlineData("LOGIN@EXAMPLE.TEST")]
    [InlineData("  login@example.test  ")]
    public async Task Login_email_case_and_padding_do_not_matter(string email)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = await RegisterAsync(env, "login@example.test");
        Assert.Equal(200, (await LoginAsync(env, email, password)).Status);
    }

    [Fact]
    public async Task Login_treats_a_password_typed_in_another_unicode_form_as_the_same_password()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var decomposed = "cafe" + (char)0x0301 + "-password-1";
        var composed = "caf" + (char)0x00E9 + "-password-1";
        await RegisterAsync(env, "nfc@example.test", decomposed);
        Assert.Equal(200, (await LoginAsync(env, "nfc@example.test", composed)).Status);
        Assert.Equal(200, (await LoginAsync(env, "nfc@example.test", decomposed)).Status);
    }

    [Fact]
    public async Task Login_gives_the_seeded_admin_both_roles_and_their_permissions()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = NewPassword();
        var id = Guid.NewGuid();
        await ExecAsync(env.ConnectionString, "INSERT INTO users (id, email, password_hash) VALUES (@id, 'admin@example.test', @h)", ("id", id), ("h", PasswordHasher.Hash(password)));
        await ExecAsync(env.ConnectionString, "INSERT INTO user_roles (user_id, role) VALUES (@id, 'trader'), (@id, 'admin')", ("id", id));
        var (status, text, _) = await LoginAsync(env, "admin@example.test", password);
        Assert.Equal(200, status);
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["admin", "trader"], body.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).Order().ToArray());
        Assert.Equal(["orders:write", "replay:control"], body.GetProperty("permissions").EnumerateArray().Select(r => r.GetString()!).ToArray());
        var jwt = new JsonWebToken(body.GetProperty("accessToken").GetString()!);
        Assert.Equal(["orders:write", "replay:control"], jwt.GetPayloadValue<string[]>("perms"));
    }

    [Theory]
    [InlineData("""{"email":"x@example.test","password":"0123456789","role":"admin"}""")]
    [InlineData("""{"email":"x@example.test"}""")]
    [InlineData("""{"password":"0123456789"}""")]
    [InlineData("""{"email":5,"password":"0123456789"}""")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    public async Task Login_rejects_malformed_bodies_with_a_problem(string json)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var response = await env.PostRawAsync("/login", json);
        Assert.Equal(400, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Login_never_logs_a_password_a_token_a_refresh_token_or_a_hash()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = await RegisterAsync(env, "logs@example.test");
        var wrongPassword = NewPassword();
        var ok = await LoginAsync(env, "logs@example.test", password);
        await LoginAsync(env, "logs@example.test", wrongPassword);
        await LoginAsync(env, "nobody@example.test", wrongPassword);
        var accessToken = JsonDocument.Parse(ok.Text).RootElement.GetProperty("accessToken").GetString()!;
        var refreshValue = RefreshCookie(ok.Response).Split(';')[0]["pp_refresh=".Length..];
        var hash = await ScalarAsync<string>(env.ConnectionString, "SELECT password_hash FROM users WHERE email = 'logs@example.test'");
        foreach (var secret in new[] { password, wrongPassword, accessToken, refreshValue, hash, TestKeys.PrivatePem.Split('\n')[1] })
        {
            Assert.DoesNotContain(env.Logs.Lines, line => line.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Login_is_rate_limited_per_address_and_per_email()
    {
        await using (var env = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_LOGIN_RATE_PER_MINUTE"] = "4" }))
        {
            var statuses = new List<int>();
            for (var i = 0; i < 6; i++) statuses.Add((await LoginAsync(env, $"user{i}@example.test", "whatever-password")).Status);
            Assert.Equal([401, 401, 401, 401, 429, 429], statuses);
            var limited = await LoginAsync(env, "user9@example.test", "whatever-password");
            Assert.Equal(429, limited.Status);
            Assert.True(limited.Response.Headers.Contains("Retry-After"));
            Assert.Equal("application/problem+json", limited.Response.Content.Headers.ContentType?.MediaType);
        }
        await using var env2 = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_LOGIN_RATE_PER_EMAIL_PER_MINUTE"] = "3" });
        var perEmail = new List<int>();
        for (var i = 0; i < 5; i++) perEmail.Add((await LoginAsync(env2, "victim@example.test", "guess-number-" + i)).Status);
        Assert.Equal([401, 401, 401, 429, 429], perEmail);
        Assert.Equal(401, (await LoginAsync(env2, "someone-else@example.test", "guess-number-1")).Status); // another email is not affected
    }

    [Fact]
    public async Task Login_responses_validate_against_the_pinned_contract()
    {
        var token = ContractFiles.Schema("contracts/openapi/auth.yaml", "TokenResponse");
        var problem = ContractFiles.Schema("contracts/openapi/common.yaml", "Problem");
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = await RegisterAsync(env, "contract@example.test");
        var ok = await LoginAsync(env, "contract@example.test", password);
        ContractFiles.AssertValid(token, JsonDocument.Parse(ok.Text).RootElement);
        foreach (var text in new[] { (await LoginAsync(env, "contract@example.test", "wrong-password-1")).Text, await (await env.PostRawAsync("/login", "{}")).Content.ReadAsStringAsync() })
        {
            ContractFiles.AssertValid(problem, JsonDocument.Parse(text).RootElement);
        }
    }
}
