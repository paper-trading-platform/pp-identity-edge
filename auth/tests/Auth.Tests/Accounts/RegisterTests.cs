using System.Security.Cryptography;
using System.Text.Json;
using Auth.Tests.Persistence;
using Npgsql;

namespace Auth.Tests.Accounts;

// POST /register against the real application and a real PostgreSQL (docs/wp/E1.2.md). Passwords are made at run time, never committed.
[Collection(PostgresCollection.Name)]
public class RegisterTests(PostgresFixture pg)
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

    [Fact]
    public async Task Register_creates_a_trader()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (status, body, contentType) = await env.PostJsonAsync("/register", Body("trader@example.test", NewPassword()));
        Assert.Equal(201, status);
        Assert.Equal("application/json", contentType);
        Assert.Equal(["email", "permissions", "roles", "userId"], body.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal("trader@example.test", body.GetProperty("email").GetString());
        Assert.Equal(["trader"], body.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray());
        Assert.Equal(["orders:write"], body.GetProperty("permissions").EnumerateArray().Select(r => r.GetString()!).ToArray());
        var id = body.GetProperty("userId").GetGuid();
        Assert.Equal("trader", await ScalarAsync<string>(env.ConnectionString, "SELECT role FROM user_roles WHERE user_id = @id", ("id", id)));
        Assert.Equal(1L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM user_roles WHERE user_id = @id", ("id", id)));
    }

    [Fact]
    public async Task Register_stores_only_an_argon2id_hash()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = NewPassword();
        await env.PostJsonAsync("/register", Body("hash@example.test", password));
        var stored = await ScalarAsync<string>(env.ConnectionString, "SELECT password_hash FROM users WHERE email = 'hash@example.test'");
        Assert.StartsWith("$argon2id$", stored);
        Assert.DoesNotContain(password, stored);
        // nowhere else in the row either
        var row = await ScalarAsync<string>(env.ConnectionString, "SELECT users::text FROM users WHERE email = 'hash@example.test'");
        Assert.DoesNotContain(password, row);
        Assert.True(Api.Domain.PasswordHasher.Verify(password, stored));
    }

    [Fact]
    public async Task Register_lowercases_and_trims_the_email()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (status, body, _) = await env.PostJsonAsync("/register", Body("  Mixed.Case@Example.TEST  ", NewPassword()));
        Assert.Equal(201, status);
        Assert.Equal("mixed.case@example.test", body.GetProperty("email").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM users WHERE email = 'mixed.case@example.test'"));
    }

    [Theory]
    [InlineData("dup@example.test", "dup@example.test")]
    [InlineData("dup@example.test", "DUP@Example.TEST")]
    [InlineData("dup@example.test", " dup@example.test ")]
    public async Task Register_duplicate_email_is_409_in_any_case(string first, string second)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        Assert.Equal(201, (await env.PostJsonAsync("/register", Body(first, NewPassword()))).Status);
        var (status, body, contentType) = await env.PostJsonAsync("/register", Body(second, NewPassword()));
        Assert.Equal(409, status);
        Assert.Equal("application/problem+json", contentType);
        Assert.Equal("urn:pptrade:problem:email-taken", body.GetProperty("type").GetString());
        Assert.Equal(409, body.GetProperty("status").GetInt32());
        Assert.Equal(1L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM users"));
    }

    [Fact]
    public async Task Register_parallel_same_email_gives_one_201()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => env.PostJsonAsync("/register", Body("race@example.test", NewPassword()))));
        Assert.Equal(1, results.Count(r => r.Status == 201));
        Assert.Equal(11, results.Count(r => r.Status == 409));
        Assert.Equal(1L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM users WHERE email = 'race@example.test'"));
        Assert.Equal(1L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM user_roles"));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(0)]
    [InlineData(129)]
    [InlineData(5000)]
    public async Task Register_rejects_short_and_long_passwords(int length)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var password = new string('p', length);
        var (status, body, contentType) = await env.PostJsonAsync("/register", Body("len@example.test", password));
        Assert.Equal(400, status);
        Assert.Equal("application/problem+json", contentType);
        Assert.Equal("urn:pptrade:problem:validation", body.GetProperty("type").GetString());
        Assert.True(body.GetProperty("errors").TryGetProperty("password", out _));
        if (length > 0) Assert.DoesNotContain(password, body.ToString()); // a 400 never echoes the password
        Assert.Equal(0L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM users"));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(128)]
    public async Task Register_accepts_the_edges_of_the_password_length(int length)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        Assert.Equal(201, (await env.PostJsonAsync("/register", Body("edge@example.test", new string('e', length)))).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-at-sign")]
    [InlineData("@example.test")]
    [InlineData("a@")]
    [InlineData("a@@example.test")]
    [InlineData("a b@example.test")]
    [InlineData("a@example.test\n")]
    [InlineData("a@exa\tmple.test")]
    [InlineData("a@example.test\u0000")]
    public async Task Register_rejects_bad_emails(string email)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (status, body, _) = await env.PostJsonAsync("/register", Body(email, NewPassword()));
        Assert.Equal(400, status);
        Assert.True(body.GetProperty("errors").TryGetProperty("email", out _));
        Assert.Equal(0L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM users"));
    }

    [Fact]
    public async Task Register_rejects_an_email_over_254_characters()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var tooLong = new string('a', 250) + "@x.io";
        Assert.Equal(400, (await env.PostJsonAsync("/register", Body(tooLong, NewPassword()))).Status);
    }

    [Theory]
    [InlineData("""{"email":"x@example.test","password":"0123456789","role":"admin"}""")] // an extra field: never "role"
    [InlineData("""{"email":"x@example.test"}""")]
    [InlineData("""{"password":"0123456789"}""")]
    [InlineData("""{"email":5,"password":"0123456789"}""")]
    [InlineData("""{"email":"x@example.test","password":null}""")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    public async Task Register_rejects_extra_fields_and_bad_json(string json)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (status, body, contentType) = await env.PostJsonAsync("/register", json);
        Assert.Equal(400, status);
        Assert.Equal("application/problem+json", contentType);
        Assert.StartsWith("urn:pptrade:problem:", body.GetProperty("type").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM users"));
    }

    [Fact]
    public async Task Register_never_logs_the_password()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var good = NewPassword();
        var short9 = "s" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)); // 9 characters: a 400
        var password409 = NewPassword();
        string[] responses =
        [
            (await env.PostJsonAsync("/register", Body("log@example.test", good))).Body.ToString(),
            (await env.PostJsonAsync("/register", Body("log2@example.test", short9))).Body.ToString(), // 400
            (await env.PostJsonAsync("/register", Body("log@example.test", password409))).Body.ToString(), // 409
            (await env.PostJsonAsync("/register", $$"""{"email":"x@example.test","password":"{{good}}","role":"admin"}""")).Body.ToString(), // extra field
        ];
        foreach (var secret in new[] { good, short9, password409 })
        {
            Assert.DoesNotContain(env.Logs.Lines, line => line.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(responses, r => r.Contains(secret, StringComparison.Ordinal));
        }
        var hash = await ScalarAsync<string>(env.ConnectionString, "SELECT password_hash FROM users WHERE email = 'log@example.test'");
        Assert.DoesNotContain(env.Logs.Lines, line => line.Contains(hash, StringComparison.Ordinal)); // nor the hash
    }

    [Fact]
    public async Task Register_is_rate_limited()
    {
        await using var env = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_REGISTER_RATE_PER_MINUTE"] = "3" });
        var statuses = new List<int>();
        for (var i = 0; i < 6; i++) statuses.Add((await env.PostJsonAsync("/register", Body($"rate{i}@example.test", NewPassword()))).Status);
        Assert.Equal([201, 201, 201, 429, 429, 429], statuses);
        using var content = new StringContent(Body("rate9@example.test", NewPassword()), System.Text.Encoding.UTF8, "application/json");
        using var response = await env.Client.PostAsync("/register", content);
        Assert.Equal(429, (int)response.StatusCode);
        Assert.True(response.Headers.Contains("Retry-After"));
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(3L, await ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM users"));
    }

    [Fact]
    public async Task Register_responses_validate_against_the_pinned_contract()
    {
        var user = ContractFiles.Schema("contracts/openapi/auth.yaml", "User");
        var problem = ContractFiles.Schema("contracts/openapi/common.yaml", "Problem");
        await using var env = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_REGISTER_RATE_PER_MINUTE"] = "4" });
        var created = await env.PostJsonAsync("/register", Body("contract@example.test", NewPassword()));
        Assert.Equal(201, created.Status);
        ContractFiles.AssertValid(user, created.Body);
        foreach (var attempt in new[] { Body("contract@example.test", NewPassword()), Body("x@example.test", "short") })
        {
            var r = await env.PostJsonAsync("/register", attempt);
            Assert.True(r.Status is 409 or 400);
            ContractFiles.AssertValid(problem, r.Body);
        }
        var limited = await env.PostJsonAsync("/register", Body("again@example.test", NewPassword()));
        Assert.Equal(201, limited.Status);
        var over = await env.PostJsonAsync("/register", Body("over@example.test", NewPassword()));
        Assert.Equal(429, over.Status);
        ContractFiles.AssertValid(problem, over.Body);
    }
}
