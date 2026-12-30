using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Auth.Api.Infrastructure;
using Auth.Tests.Persistence;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;
using StackExchange.Redis;

namespace Auth.Tests.Tokens;

/// <summary>One real Valkey for the whole test run (started by the first test that needs it; the Testcontainers reaper removes it).</summary>
public static class SharedValkey
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static IContainer? _container;

    public static async Task<string> AddressAsync()
    {
        await Gate.WaitAsync();
        try
        {
            _container ??= await StartAsync();
            return "127.0.0.1:" + _container.GetMappedPublicPort(6379);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<IContainer> StartAsync()
    {
        var container = new ContainerBuilder("valkey/valkey:8.0.2-alpine")
            .WithPortBinding(6379, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
            .Build();
        await container.StartAsync();
        return container;
    }
}

// POST /stream-ticket against the real application, a real PostgreSQL and a real Valkey (docs/wp/E1.6.md).
[Collection(PostgresCollection.Name)]
public partial class StreamTicketTests(PostgresFixture pg)
{
    [GeneratedRegex("^tk_[A-Za-z0-9]{32}$")]
    private static partial Regex TicketPattern();

    private static string NewPassword() => "pw-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10));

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
        Assert.Equal(201, (await env.PostJsonAsync("/register", JsonSerializer.Serialize(new { email, password }))).Status);
        var login = await env.PostJsonAsync("/login", JsonSerializer.Serialize(new { email, password }));
        return (login.Body.GetProperty("userId").GetGuid(), login.Body.GetProperty("accessToken").GetString()!);
    }

    private static async Task<(Guid Id, string First, string Second)> SignInTwiceAsync(AuthEnv env, string email)
    {
        var password = NewPassword();
        Assert.Equal(201, (await env.PostJsonAsync("/register", JsonSerializer.Serialize(new { email, password }))).Status);
        var a = await env.PostJsonAsync("/login", JsonSerializer.Serialize(new { email, password }));
        var b = await env.PostJsonAsync("/login", JsonSerializer.Serialize(new { email, password }));
        return (a.Body.GetProperty("userId").GetGuid(), a.Body.GetProperty("accessToken").GetString()!, b.Body.GetProperty("accessToken").GetString()!);
    }

    private static async Task<HttpResponseMessage> PostTicketAsync(AuthEnv env, string? bearer, string? body = null, IDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/stream-ticket");
        if (bearer is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(k, v);
        if (body is not null) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        return await env.Client.SendAsync(request);
    }

    private static async Task<IDatabase> ValkeyAsync(string address) => (await ConnectionMultiplexer.ConnectAsync(address)).GetDatabase();

    private async Task<(AuthEnv Env, IDatabase Redis)> StartAsync(IDictionary<string, string?>? extra = null)
    {
        var address = await SharedValkey.AddressAsync();
        var settings = new Dictionary<string, string?> { ["AUTH_REDIS_ADDR"] = address };
        foreach (var (k, v) in extra ?? new Dictionary<string, string?>()) settings[k] = v;
        return (await AuthEnv.CreateAsync(pg, settings), await ValkeyAsync(address));
    }

    [Fact]
    public async Task A_signed_in_user_gets_a_ticket_that_is_stored_for_30_seconds_with_their_id()
    {
        var (env, redis) = await StartAsync();
        await using var _ = env;
        var (id, token) = await SignInAsync(env, "ticket@example.test");
        using var response = await PostTicketAsync(env, token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(201, (int)response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var body = JsonDocument.Parse(text).RootElement;
        var ticket = body.GetProperty("ticket").GetString()!;
        Assert.Matches(TicketPattern(), ticket);
        Assert.Equal(30, body.GetProperty("expiresIn").GetInt32());
        var expiresAt = body.GetProperty("expiresAt").GetDateTimeOffset();
        Assert.InRange((expiresAt - DateTimeOffset.UtcNow).TotalSeconds, 25, 31);

        Assert.Equal(id.ToString(), (string?)await redis.StringGetAsync("stream-ticket:" + ticket));
        var ttl = await redis.KeyTimeToLiveAsync("stream-ticket:" + ticket);
        Assert.NotNull(ttl);
        Assert.InRange(ttl!.Value.TotalSeconds, 1, 30);
        // one use: the stream gateway takes it with GETDEL, and a second take finds nothing
        Assert.Equal(id.ToString(), (string?)await redis.StringGetDeleteAsync("stream-ticket:" + ticket));
        Assert.True((await redis.StringGetDeleteAsync("stream-ticket:" + ticket)).IsNull);
    }

    [Fact]
    public async Task Tickets_differ_and_all_match_the_contract_pattern()
    {
        var (env, _) = await StartAsync(new Dictionary<string, string?> { ["AUTH_TICKET_RATE_PER_MINUTE"] = "1000" });
        await using var __ = env;
        var (_, token) = await SignInAsync(env, "many@example.test");
        var tickets = new HashSet<string>();
        for (var i = 0; i < 200; i++)
        {
            using var response = await PostTicketAsync(env, token);
            var ticket = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("ticket").GetString()!;
            Assert.Matches(TicketPattern(), ticket);
            tickets.Add(ticket);
        }
        Assert.Equal(200, tickets.Count);
    }

    [Fact]
    public async Task The_ticket_belongs_to_the_token_never_to_anything_else_in_the_request()
    {
        var (env, redis) = await StartAsync();
        await using var _ = env;
        var (alice, aliceToken) = await SignInAsync(env, "alice@example.test");
        var (bob, _) = await SignInAsync(env, "bob@example.test");
        using var response = await PostTicketAsync(env, aliceToken, body: JsonSerializer.Serialize(new { userId = bob, sub = bob }),
            headers: new Dictionary<string, string> { ["X-User-Id"] = bob.ToString(), ["X-Forwarded-User"] = bob.ToString() });
        var ticket = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("ticket").GetString()!;
        Assert.Equal(alice.ToString(), (string?)await redis.StringGetAsync("stream-ticket:" + ticket));
    }

    [Fact]
    public async Task No_token_a_bad_token_or_a_banned_user_gets_a_401_and_no_ticket_is_stored()
    {
        var (env, redis) = await StartAsync();
        await using var _ = env;
        var (id, token) = await SignInAsync(env, "banned2@example.test");
        var before = (await ConnectionMultiplexer.ConnectAsync(await SharedValkey.AddressAsync())).GetServer(await SharedValkey.AddressAsync()).Keys(pattern: "stream-ticket:*").Count();
        Assert.Equal(401, (int)(await PostTicketAsync(env, null)).StatusCode);
        Assert.Equal(401, (int)(await PostTicketAsync(env, "garbage")).StatusCode);
        Assert.Equal(401, (int)(await PostTicketAsync(env, token + "x")).StatusCode);
        await ExecAsync(env.ConnectionString, "UPDATE users SET status = 'banned', banned_at = now() WHERE id = @u", ("u", id));
        using var banned = await PostTicketAsync(env, token);
        Assert.Equal(401, (int)banned.StatusCode);
        Assert.Equal("application/problem+json", banned.Content.Headers.ContentType?.MediaType);
        var after = (await ConnectionMultiplexer.ConnectAsync(await SharedValkey.AddressAsync())).GetServer(await SharedValkey.AddressAsync()).Keys(pattern: "stream-ticket:*").Count();
        Assert.Equal(before, after);
        Assert.NotNull(redis);
    }

    [Fact]
    public async Task The_limit_is_per_user_with_a_429_that_stores_nothing()
    {
        var (env, redis) = await StartAsync(new Dictionary<string, string?> { ["AUTH_TICKET_RATE_PER_MINUTE"] = "3" });
        await using var _ = env;
        var (firstId, first) = await SignInAsync(env, "limit1@example.test");
        var (_, second) = await SignInAsync(env, "limit2@example.test");
        var statuses = new List<int>();
        for (var i = 0; i < 5; i++) statuses.Add((int)(await PostTicketAsync(env, first)).StatusCode);
        Assert.Equal([201, 201, 201, 429, 429], statuses);
        using var limited = await PostTicketAsync(env, first);
        Assert.Equal("application/problem+json", limited.Content.Headers.ContentType?.MediaType);
        Assert.True(limited.Headers.RetryAfter is not null);
        Assert.DoesNotContain("tk_", await limited.Content.ReadAsStringAsync());
        Assert.Equal(201, (int)(await PostTicketAsync(env, second)).StatusCode); // another user is not limited by the first
        Assert.Contains("no-store", limited.Headers.CacheControl?.ToString());
        // the denied requests stored nothing: exactly the three allowed tickets belong to the first user
        var server = (await ConnectionMultiplexer.ConnectAsync(await SharedValkey.AddressAsync())).GetServer(await SharedValkey.AddressAsync());
        var mine = 0;
        foreach (var key in server.Keys(pattern: "stream-ticket:*")) if ((string?)await redis.StringGetAsync(key) == firstId.ToString()) mine++;
        Assert.Equal(3, mine);
        // the counter has an expiry (a script that lost its EXPIRE would lock users out for good) and it does not grow with denied requests
        var ttl = await redis.KeyTimeToLiveAsync("rl:stream-ticket:" + firstId);
        Assert.NotNull(ttl);
        Assert.InRange(ttl!.Value.TotalSeconds, 1, 60);
        // a second token of the same user shares the counter
        var (twiceId, t1, t2) = await SignInTwiceAsync(env, "limit3@example.test");
        for (var i = 0; i < 3; i++) Assert.Equal(201, (int)(await PostTicketAsync(env, i % 2 == 0 ? t1 : t2)).StatusCode);
        Assert.Equal(429, (int)(await PostTicketAsync(env, t2)).StatusCode); // two tokens of one user, one counter
        Assert.NotEqual(Guid.Empty, twiceId);
    }

    [Fact]
    public void Ticket_characters_are_evenly_spread_over_the_62_letters_and_digits()
    {
        var counts = new Dictionary<char, int>();
        for (var i = 0; i < 4000; i++)
        {
            foreach (var c in TicketStore.NewTicket()[3..]) counts[c] = counts.GetValueOrDefault(c) + 1;
        }
        Assert.Equal(62, counts.Count);
        var expected = 4000 * 32 / 62.0;
        var chi = counts.Values.Sum(n => (n - expected) * (n - expected) / expected);
        Assert.True(chi < 100, "chi-square " + chi); // 61 degrees of freedom: about 61 on average, a skewed alphabet gives several hundred
    }

    [Fact]
    public async Task Without_a_reachable_valkey_the_answer_is_a_500_and_never_a_ticket()
    {
        await using var env = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_REDIS_ADDR"] = "127.0.0.1:1" }); // nothing listens there
        var (_, token) = await SignInAsync(env, "down@example.test");
        using var response = await PostTicketAsync(env, token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(500, (int)response.StatusCode);
        Assert.DoesNotContain("tk_", text);
        Assert.DoesNotContain("127.0.0.1", text);
    }

    [Fact]
    public async Task Without_a_configured_valkey_the_answer_is_a_500_and_never_a_ticket()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var (_, token) = await SignInAsync(env, "unset@example.test");
        using var response = await PostTicketAsync(env, token);
        Assert.Equal(500, (int)response.StatusCode);
        Assert.DoesNotContain("tk_", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task No_log_line_holds_a_ticket_and_the_responses_match_the_contract()
    {
        var tickets = ContractFiles.Schema("contracts/openapi/auth.yaml", "StreamTicket");
        var problem = ContractFiles.Schema("contracts/openapi/common.yaml", "Problem");
        var (env, _) = await StartAsync(new Dictionary<string, string?> { ["AUTH_TICKET_RATE_PER_MINUTE"] = "1" });
        await using var __ = env;
        var (_, token) = await SignInAsync(env, "contract3@example.test");
        using var ok = await PostTicketAsync(env, token);
        var okText = await ok.Content.ReadAsStringAsync();
        ContractFiles.AssertValid(tickets, JsonDocument.Parse(okText).RootElement);
        using var limited = await PostTicketAsync(env, token);
        ContractFiles.AssertValid(problem, JsonDocument.Parse(await limited.Content.ReadAsStringAsync()).RootElement);
        using var unauthorized = await PostTicketAsync(env, null);
        ContractFiles.AssertValid(problem, JsonDocument.Parse(await unauthorized.Content.ReadAsStringAsync()).RootElement);
        var ticket = JsonDocument.Parse(okText).RootElement.GetProperty("ticket").GetString()!;
        Assert.DoesNotContain(env.Logs.Lines, line => line.Contains(ticket, StringComparison.Ordinal));
    }
}
