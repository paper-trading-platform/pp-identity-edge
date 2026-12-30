using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Auth.Api.Domain;
using Auth.Tests.Persistence;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Auth.Tests.Tokens;

// GET /.well-known/jwks.json and GET /me against the real application and a real PostgreSQL (docs/wp/E1.4.md).

/// <summary>Makes access tokens the way a hostile or sloppy client might: any algorithm, key, audience, issuer, claims and lifetime.</summary>
public static class TestTokens
{
    public static string Create(
        Guid sub, string[]? perms, string[]? roles = null, RSA? key = null, string alg = SecurityAlgorithms.RsaSha256,
        string issuer = "pptrade-auth", string audience = "pptrade", TimeSpan? age = null, TimeSpan? lifetime = null, string? kid = null)
    {
        var now = DateTime.UtcNow - (age ?? TimeSpan.Zero);
        var claims = new Dictionary<string, object> { ["sub"] = sub.ToString(), ["jti"] = Guid.NewGuid().ToString() };
        if (perms is not null) claims["perms"] = perms;
        if (roles is not null) claims["roles"] = roles;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now + (lifetime ?? TimeSpan.FromMinutes(15)),
            Claims = claims,
        };
        if (alg == SecurityAlgorithms.RsaSha256)
        {
            var rsaKey = new RsaSecurityKey(key ?? TestKeys.Rsa) { KeyId = kid ?? Api.Infrastructure.JwtKeys.TryLoad(TestKeys.PrivatePem, out _)!.Kid };
            descriptor.SigningCredentials = new SigningCredentials(rsaKey, SecurityAlgorithms.RsaSha256);
        }
        else if (alg == SecurityAlgorithms.HmacSha256)
        {
            // algorithm confusion: signed with the PUBLIC key bytes as an HMAC secret
            var secret = new SymmetricSecurityKey(TestKeys.Rsa.ExportRSAPublicKey()) { KeyId = kid ?? "x" };
            descriptor.SigningCredentials = new SigningCredentials(secret, SecurityAlgorithms.HmacSha256);
        }
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public static string AlgNone(Guid sub, string[] perms)
    {
        var header = Base64UrlEncoder.Encode("""{"alg":"none","typ":"JWT"}""");
        var payload = Base64UrlEncoder.Encode(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["sub"] = sub.ToString(),
            ["perms"] = perms,
            ["iss"] = "pptrade-auth",
            ["aud"] = "pptrade",
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds(),
        }));
        return header + "." + payload + ".";
    }
}

[Collection(PostgresCollection.Name)]
public class KeysAndMeTests(PostgresFixture pg)
{
    private static string NewPassword() => "pw-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10));

    private static string Body(string email, string password) => JsonSerializer.Serialize(new { email, password });

    private static async Task ExecAsync(string cs, string sql, params (string, object)[] args)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<(Guid Id, string Token)> SignInAsync(AuthEnv env, string email)
    {
        var password = NewPassword();
        Assert.Equal(201, (await env.PostJsonAsync("/register", Body(email, password))).Status);
        var login = await env.PostJsonAsync("/login", Body(email, password));
        return (login.Body.GetProperty("userId").GetGuid(), login.Body.GetProperty("accessToken").GetString()!);
    }

    private static async Task<HttpResponseMessage> GetAsync(AuthEnv env, string url, string? bearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (bearer is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        return await env.Client.SendAsync(request);
    }

    // ---- the key set ----

    [Fact]
    public async Task Jwks_publishes_the_current_public_key_and_nothing_private()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        using var response = await GetAsync(env, "/.well-known/jwks.json");
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("max-age=300", response.Headers.CacheControl?.ToString());
        Assert.Contains("public", response.Headers.CacheControl?.ToString());
        var text = await response.Content.ReadAsStringAsync();
        var keys = JsonDocument.Parse(text).RootElement.GetProperty("keys").EnumerateArray().ToArray();
        var key = Assert.Single(keys);
        Assert.Equal(["alg", "e", "kid", "kty", "n", "use"], key.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("RSA", key.GetProperty("kty").GetString());
        Assert.Equal("sig", key.GetProperty("use").GetString());
        Assert.Equal("RS256", key.GetProperty("alg").GetString());
        Assert.Equal(Api.Infrastructure.JwtKeys.TryLoad(TestKeys.PrivatePem, out _)!.Kid, key.GetProperty("kid").GetString());
        foreach (var privateMember in new[] { "\"d\"", "\"p\"", "\"q\"", "\"dp\"", "\"dq\"", "\"qi\"", "\"oth\"", "\"k\"" })
        {
            Assert.DoesNotContain(privateMember, text);
        }
    }

    [Fact]
    public async Task Jwks_key_verifies_a_token_from_login_when_rebuilt_from_n_and_e()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (_, token) = await SignInAsync(env, "verify@example.test");
        var jwks = JsonDocument.Parse(await (await GetAsync(env, "/.well-known/jwks.json")).Content.ReadAsStringAsync()).RootElement;
        var jwk = jwks.GetProperty("keys")[0];
        var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters { Modulus = Base64UrlEncoder.DecodeBytes(jwk.GetProperty("n").GetString()), Exponent = Base64UrlEncoder.DecodeBytes(jwk.GetProperty("e").GetString()) });
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            IssuerSigningKey = new RsaSecurityKey(rsa) { KeyId = jwk.GetProperty("kid").GetString() },
            ValidIssuer = "pptrade-auth",
            ValidAudience = "pptrade",
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
        });
        Assert.True(result.IsValid, result.Exception?.Message);
        Assert.Equal(jwk.GetProperty("kid").GetString(), new JsonWebToken(token).Kid);
    }

    [Fact]
    public async Task Jwks_also_publishes_the_previous_key_when_one_is_configured()
    {
        using var previous = RSA.Create(2048);
        await using var env = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM"] = previous.ExportSubjectPublicKeyInfoPem() });
        var keys = JsonDocument.Parse(await (await GetAsync(env, "/.well-known/jwks.json")).Content.ReadAsStringAsync()).RootElement.GetProperty("keys").EnumerateArray().ToArray();
        Assert.Equal(2, keys.Length);
        Assert.Equal(2, keys.Select(k => k.GetProperty("kid").GetString()).Distinct().Count());
        Assert.DoesNotContain(keys, k => k.TryGetProperty("d", out _));
        // a token signed with the previous private key is still accepted while its public key is published
        var user = await SignInAsync(env, "rotated@example.test");
        var old = TestTokens.Create(user.Id, ["orders:write"], ["trader"], key: previous, kid: "previous");
        using var response = await GetAsync(env, "/me", old);
        Assert.Equal(200, (int)response.StatusCode);
    }

    [Fact]
    public async Task Jwks_is_rate_limited_per_address()
    {
        await using var env = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_JWKS_RATE_PER_MINUTE"] = "3" });
        var statuses = new List<int>();
        for (var i = 0; i < 5; i++) statuses.Add((int)(await GetAsync(env, "/.well-known/jwks.json")).StatusCode);
        Assert.Equal([200, 200, 200, 429, 429], statuses);
    }

    // ---- /me ----

    [Fact]
    public async Task Me_returns_the_signed_in_user_from_the_database()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (id, token) = await SignInAsync(env, "me@example.test");
        using var response = await GetAsync(env, "/me", token);
        Assert.Equal(200, (int)response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["email", "permissions", "roles", "userId"], body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(id, body.GetProperty("userId").GetGuid());
        Assert.Equal("me@example.test", body.GetProperty("email").GetString());
        Assert.Equal(["trader"], body.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray());
        Assert.Equal(["orders:write"], body.GetProperty("permissions").EnumerateArray().Select(r => r.GetString()!).ToArray());
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Me_shows_the_current_roles_while_the_token_keeps_its_perms_until_it_expires()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (id, token) = await SignInAsync(env, "role@example.test");
        await ExecAsync(env.ConnectionString, "INSERT INTO user_roles (user_id, role) VALUES (@id, 'admin')", ("id", id));
        var body = JsonDocument.Parse(await (await GetAsync(env, "/me", token)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["admin", "trader"], body.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["instruments:manage", "orders:write", "replay:control", "users:manage"], body.GetProperty("permissions").EnumerateArray().Select(r => r.GetString()!).ToArray());
    }

    public static IEnumerable<object[]> BadTokens()
    {
        var id = Guid.NewGuid();
        using var other = RSA.Create(2048);
        yield return ["none", ""]; // placeholder replaced below
        yield return ["tampered", "tampered"];
        yield return ["expired", TestTokens.Create(id, ["orders:write"], age: TimeSpan.FromHours(2), lifetime: TimeSpan.FromMinutes(15))];
        yield return ["wrong audience", TestTokens.Create(id, ["orders:write"], audience: "someone-else")];
        yield return ["wrong issuer", TestTokens.Create(id, ["orders:write"], issuer: "someone-else")];
        yield return ["another key", TestTokens.Create(id, ["orders:write"], key: other)];
        yield return ["alg none", TestTokens.AlgNone(id, ["orders:write", "replay:control"])];
        yield return ["hs256 with the public key as secret", TestTokens.Create(id, ["orders:write", "replay:control"], alg: SecurityAlgorithms.HmacSha256)];
        yield return ["not a jwt", "abc.def"];
        yield return ["empty", " "];
    }

    [Theory]
    [MemberData(nameof(BadTokens))]
    public async Task Me_rejects_every_bad_token_with_the_same_401(string name, string token)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (id, good) = await SignInAsync(env, "bad@example.test");
        if (name == "tampered") token = good[..^6] + (good[^6..] == "AAAAAA" ? "BBBBBB" : "AAAAAA");
        if (name is "expired" or "wrong audience" or "wrong issuer" or "another key" or "alg none" or "hs256 with the public key as secret")
        {
            // the same claims for a real user, so that only the thing that is wrong can be the reason for the 401
            token = name switch
            {
                "expired" => TestTokens.Create(id, ["orders:write"], age: TimeSpan.FromHours(2)),
                "wrong audience" => TestTokens.Create(id, ["orders:write"], audience: "someone-else"),
                "wrong issuer" => TestTokens.Create(id, ["orders:write"], issuer: "someone-else"),
                "another key" => TestTokens.Create(id, ["orders:write"], key: RSA.Create(2048)),
                "alg none" => TestTokens.AlgNone(id, ["orders:write", "replay:control"]),
                _ => TestTokens.Create(id, ["orders:write", "replay:control"], alg: SecurityAlgorithms.HmacSha256),
            };
        }
        using var reference = await GetAsync(env, "/me");
        using var response = await GetAsync(env, "/me", name == "none" ? null : token);
        Assert.Equal(401, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
        Assert.Equal(await reference.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync()); // the body never says what was wrong
        Assert.Equal("urn:pptrade:problem:unauthorized", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Me_rejects_a_valid_token_of_a_banned_or_deleted_user()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var banned = await SignInAsync(env, "banned@example.test");
        var deleted = await SignInAsync(env, "deleted@example.test");
        var active = await SignInAsync(env, "active@example.test");
        await ExecAsync(env.ConnectionString, "UPDATE users SET status = 'banned', banned_at = now() WHERE id = @id", ("id", banned.Id));
        await ExecAsync(env.ConnectionString, "DELETE FROM users WHERE id = @id", ("id", deleted.Id));
        Assert.Equal(401, (int)(await GetAsync(env, "/me", banned.Token)).StatusCode);
        Assert.Equal(401, (int)(await GetAsync(env, "/me", deleted.Token)).StatusCode);
        Assert.Equal(200, (int)(await GetAsync(env, "/me", active.Token)).StatusCode);
    }

    [Fact]
    public async Task Me_logs_nothing_secret()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (_, token) = await SignInAsync(env, "logme@example.test");
        await GetAsync(env, "/me", token);
        await GetAsync(env, "/me", token + "x");
        Assert.DoesNotContain(env.Logs.Lines, line => line.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Responses_validate_against_the_pinned_contract()
    {
        var jwks = ContractFiles.Schema("contracts/openapi/auth.yaml", "Jwks");
        var user = ContractFiles.Schema("contracts/openapi/auth.yaml", "User");
        var problem = ContractFiles.Schema("contracts/openapi/common.yaml", "Problem");
        await using var env = await AuthEnv.CreateAsync(pg);
        var (_, token) = await SignInAsync(env, "contract@example.test");
        ContractFiles.AssertValid(jwks, JsonDocument.Parse(await (await GetAsync(env, "/.well-known/jwks.json")).Content.ReadAsStringAsync()).RootElement);
        ContractFiles.AssertValid(user, JsonDocument.Parse(await (await GetAsync(env, "/me", token)).Content.ReadAsStringAsync()).RootElement);
        ContractFiles.AssertValid(problem, JsonDocument.Parse(await (await GetAsync(env, "/me")).Content.ReadAsStringAsync()).RootElement);
    }

    [Fact]
    public async Task Deny_by_default_every_endpoint_is_either_public_on_purpose_or_protected()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var unmarked = env.Endpoints().Where(e => !e.Public && !e.Protected).Select(e => e.Pattern).ToArray();
        Assert.Empty(unmarked);
        var publicOnes = env.Endpoints().Where(e => e.Public).Select(e => e.Pattern).Order(StringComparer.Ordinal).ToArray();
        // the public list of docs/wp/E1.4.md (E1.5's refresh and logout join it: they use the cookie, not a token)
        Assert.Equal(["/.well-known/jwks.json", "/healthz", "/login", "/logout", "/refresh", "/register"], publicOnes);
        // the admin user API of E17.2 is protected too (each needs the permission users:manage; its own tests prove it)
        Assert.Equal(["/admin/users", "/admin/users/{userId}", "/admin/users/{userId}/ban", "/admin/users/{userId}/unban", "/me", "/stream-ticket"], env.Endpoints().Where(e => e.Protected).Select(e => e.Pattern).Order(StringComparer.Ordinal).ToArray());
    }
}
