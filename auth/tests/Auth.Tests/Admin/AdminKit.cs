using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace Auth.Tests.Admin;

/// <summary>A signed-in user of a test: the id, the credentials and what login handed out.</summary>
public sealed record Person(Guid Id, string Email, string Password, string Token, string Cookie);

/// <summary>One HTTP answer, already read.</summary>
public sealed record Reply(int Status, string Text, JsonElement Body, HttpResponseMessage Response)
{
    public string? ProblemType => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("type", out var t) ? t.GetString() : null;
}

/// <summary>Helpers shared by the admin tests (E17.2): people, SQL and calls to the admin API.</summary>
public static class AdminKit
{
    public const string AdminSchema = "contracts/openapi/admin-users.yaml";

    public static string NewPassword() => "pw-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10));

    public static async Task ExecAsync(string cs, string sql, params (string, object?)[] args)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<T> ScalarAsync<T>(string cs, string sql, params (string, object?)[] args)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var scalar = (await cmd.ExecuteScalarAsync())!;
        if (typeof(T) == typeof(DateTimeOffset) && scalar is DateTime dt) return (T)(object)new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)); // timestamptz comes back as a UTC DateTime
        return (T)scalar;
    }

    /// <summary>Registers, optionally gives the role admin, and signs in (so the access token carries the role's permissions).</summary>
    public static async Task<Person> SignUpAsync(AuthEnv env, string email, bool admin = false)
    {
        var password = NewPassword();
        var registered = await env.PostJsonAsync("/register", JsonSerializer.Serialize(new { email, password }));
        Assert.Equal(201, registered.Status);
        var id = registered.Body.GetProperty("userId").GetGuid();
        if (admin) await ExecAsync(env.ConnectionString, "INSERT INTO user_roles (user_id, role) VALUES (@id, 'admin')", ("id", id));
        var (token, cookie) = await LoginAsync(env, email, password);
        return new Person(id, email, password, token, cookie);
    }

    public static async Task<(string Token, string Cookie)> LoginAsync(AuthEnv env, string email, string password)
    {
        using var response = await env.PostRawAsync("/login", JsonSerializer.Serialize(new { email, password }));
        Assert.Equal(200, (int)response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("pp_refresh=", StringComparison.Ordinal)).Split(';')[0]["pp_refresh=".Length..];
        return (body.GetProperty("accessToken").GetString()!, cookie);
    }

    public static async Task<Reply> CallAsync(AuthEnv env, HttpMethod method, string url, string? token)
    {
        using var request = new HttpRequestMessage(method, url);
        if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        var response = await env.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        JsonElement body = default;
        if (text.Length > 0)
        {
            try
            {
                body = JsonDocument.Parse(text).RootElement.Clone();
            }
            catch (JsonException)
            {
            }
        }
        return new Reply((int)response.StatusCode, text, body, response);
    }

    public static Task<Reply> GetAsync(AuthEnv env, string url, string? token) => CallAsync(env, HttpMethod.Get, url, token);

    public static Task<Reply> PostAsync(AuthEnv env, string url, string? token) => CallAsync(env, HttpMethod.Post, url, token);

    public static async Task<Reply> RefreshAsync(AuthEnv env, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/refresh");
        request.Headers.TryAddWithoutValidation("Cookie", "pp_refresh=" + cookie);
        var response = await env.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new Reply((int)response.StatusCode, text, text.Length > 0 ? JsonDocument.Parse(text).RootElement.Clone() : default, response);
    }

    public static async Task<Reply> LoginRawAsync(AuthEnv env, string email, string password)
    {
        var response = await env.PostRawAsync("/login", JsonSerializer.Serialize(new { email, password }));
        var text = await response.Content.ReadAsStringAsync();
        return new Reply((int)response.StatusCode, text, text.Length > 0 ? JsonDocument.Parse(text).RootElement.Clone() : default, response);
    }

    public static Task<long> LiveTokensAsync(AuthEnv env, Guid userId) =>
        ScalarAsync<long>(env.ConnectionString, "SELECT count(*) FROM refresh_tokens WHERE user_id = @u AND consumed_at IS NULL AND revoked_at IS NULL", ("u", userId));

    public static string FakeHash() => "$argon2id$v=19$m=19456,t=2,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g";

    public static Task InsertUserAsync(string cs, Guid id, string email, DateTimeOffset createdAt, string status = "active") =>
        ExecAsync(cs,
            "INSERT INTO users (id, email, password_hash, status, created_at, updated_at, banned_at) VALUES (@id, @e, @h, @s, @c, @c, CASE WHEN @s = 'banned' THEN @c END)",
            ("id", id), ("e", email), ("h", FakeHash()), ("s", status), ("c", createdAt));
}
