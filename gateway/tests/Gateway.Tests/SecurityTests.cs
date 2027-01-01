using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Gateway.Tests;

// Token and permission checks of the gateway (docs/wp/E12.2.md), against real tokens and fake backends.
public class SecurityTests
{
    private static readonly string[] Files = ["auth.yaml", "market-data.yaml", "ledger.yaml", "admin-replay.yaml", "admin-users.yaml", "admin-instruments.yaml"];

    private static string Fill(string path) => path.Replace("{symbol}", "BTCUSDT").Replace("{id}", "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d").Replace("{userId}", "3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b");

    private static HttpRequestMessage Request(string method, string path, string? token = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), Fill(path));
        if (method is "POST" or "PUT") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        return request;
    }

    private static async Task<(int Status, string Body, string Headers)> SendAsync(HttpClient client, HttpRequestMessage request)
    {
        using var response = await client.SendAsync(request);
        var headers = string.Join("|", response.Headers.Select(h => h.Key + "=" + string.Join(",", h.Value)).Where(h => !h.StartsWith("X-Request-Id", StringComparison.Ordinal) && !h.StartsWith("Date", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), headers);
    }

    public static IEnumerable<object[]> Operations() =>
        Files.SelectMany(Contracts.OperationsWithAccess).Select(o => new object[] { o.Method, o.Path, o.Access });

    // ---- every contract operation: what the contract says is what the gateway enforces ----

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task The_access_the_contract_states_is_what_the_gateway_enforces(string method, string path, string access)
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        var trader = Tokens.Create(env.Key, ["orders:write"], ["trader"]);
        var admin = Tokens.Create(env.Key, ["replay:control"], ["admin"]);
        var rolesOnly = Tokens.Create(env.Key, null, ["trader", "admin"]);

        var none = await SendAsync(client, Request(method, path));
        var asTrader = await SendAsync(client, Request(method, path, trader));
        var asAdmin = await SendAsync(client, Request(method, path, admin));
        var asRolesOnly = await SendAsync(client, Request(method, path, rolesOnly));

        switch (access)
        {
            case "anonymous":
                Assert.Equal([200, 200, 200, 200], [none.Status, asTrader.Status, asAdmin.Status, asRolesOnly.Status]);
                break;
            case "authenticated":
                Assert.Equal([401, 200, 200, 200], [none.Status, asTrader.Status, asAdmin.Status, asRolesOnly.Status]);
                break;
            case "perm:orders:write":
                Assert.Equal([401, 200, 403, 403], [none.Status, asTrader.Status, asAdmin.Status, asRolesOnly.Status]);
                break;
            case "perm:replay:control":
                Assert.Equal([401, 403, 200, 403], [none.Status, asTrader.Status, asAdmin.Status, asRolesOnly.Status]);
                break;
            case "perm:users:manage":
            case "perm:instruments:manage":
                // an admin token with only replay:control is not enough, and nor is a trader's (the full matrix is in AdminRoutesTests)
                Assert.Equal([401, 403, 403, 403], [none.Status, asTrader.Status, asAdmin.Status, asRolesOnly.Status]);
                break;
            default:
                Assert.Fail("unknown access " + access);
                break;
        }
        // a refused request never reached a backend: only the allowed calls did
        var allowed = new[] { none, asTrader, asAdmin, asRolesOnly }.Count(r => r.Status == 200);
        Assert.Equal(allowed, env.Everything().Count());
    }

    [Fact]
    public async Task The_route_table_has_the_policy_each_contract_operation_needs_and_a_route_without_one_is_refused()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:rogue:ClusterId"] = "ledger",
            ["ReverseProxy:Routes:rogue:Match:Path"] = "/api/ledger/rogue",
            ["ReverseProxy:Routes:rogue:Match:Methods:0"] = "GET",
        });
        var config = env.Factory.Services.GetRequiredService<IConfiguration>();
        var policies = config.GetSection("ReverseProxy:Routes").GetChildren()
            .Where(r => r.Key != "rogue")
            .ToDictionary(r => r.GetSection("Match:Methods").GetChildren().Single().Value + " " + r["Match:Path"], r => r["AuthorizationPolicy"]);
        foreach (var (method, path, access) in Files.SelectMany(Contracts.OperationsWithAccess)) Assert.Equal(access, policies[method + " " + path]);
        Assert.Equal(policies.Count, Files.SelectMany(Contracts.OperationsWithAccess).Count());

        // the rogue route has no policy: refused for everybody, even a token with every permission, and never forwarded
        using var anonymous = env.Anonymous();
        Assert.Equal(401, (await SendAsync(anonymous, Request("GET", "/api/ledger/rogue"))).Status);
        Assert.Equal(403, (await SendAsync(env.Client, Request("GET", "/api/ledger/rogue"))).Status);
        Assert.Empty(env.Everything());
    }

    // ---- bad tokens ----

    public static IEnumerable<object[]> BadTokenNames() =>
        new[] { "tampered", "expired", "not yet valid", "wrong audience", "wrong issuer", "another key", "unknown kid", "alg none", "hs256 with the public key", "rs384", "ps256",
         "no exp", "sub not a guid", "empty sub", "very long", "refresh cookie value", "not a jwt", "two dots", "bearer only", "tampered payload" }.Select(n => new object[] { n });

    private static string BadToken(string name, GatewayEnv env)
    {
        using var other = new TestKey();
        var perms = new[] { "orders:write", "replay:control" };
        return name switch
        {
            "tampered" => Tampered(Tokens.Create(env.Key, perms)),
            "expired" => Tokens.Create(env.Key, perms, age: TimeSpan.FromHours(2)),
            "not yet valid" => Tokens.Create(env.Key, perms, age: TimeSpan.FromMinutes(-10)),
            "wrong audience" => Tokens.Create(env.Key, perms, audience: "someone-else"),
            "wrong issuer" => Tokens.Create(env.Key, perms, issuer: "someone-else"),
            "another key" => Tokens.Create(other, perms, kid: env.Key.Kid), // the real kid, a key the gateway never heard of
            "unknown kid" => Tokens.Create(other, perms),
            "alg none" => Tokens.AlgNone(env.Key, perms),
            "hs256 with the public key" => Tokens.Create(env.Key, perms, alg: SecurityAlgorithms.HmacSha256),
            "rs384" => Tokens.Create(env.Key, perms, alg: SecurityAlgorithms.RsaSha384),
            "ps256" => Tokens.Create(env.Key, perms, alg: SecurityAlgorithms.RsaSsaPssSha256),
            "no exp" => Tokens.WithoutExp(env.Key, perms),
            "sub not a guid" => Tokens.Create(env.Key, perms, sub: "not-a-guid"),
            "empty sub" => Tokens.Create(env.Key, perms, sub: Guid.Empty.ToString()),
            "tampered payload" => TamperedPayload(Tokens.Create(env.Key, ["orders:write"])),
            "very long" => new string('a', 20_000),
            "refresh cookie value" => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)),
            "not a jwt" => "abc",
            "two dots" => "a.b.c",
            _ => "",
        };
    }

    // the signature of a token that grants one permission, under a payload that grants the other
    private static string TamperedPayload(string token)
    {
        var parts = token.Split('.');
        var payload = JsonDocument.Parse(Base64UrlEncoder.Decode(parts[1])).RootElement;
        var changed = payload.GetRawText().Replace("orders:write", "replay:control", StringComparison.Ordinal);
        return parts[0] + "." + Base64UrlEncoder.Encode(changed) + "." + parts[2];
    }

    private static string Tampered(string token) => token[..^6] + (token[^6..] == "AAAAAA" ? "BBBBBB" : "AAAAAA");

    [Theory]
    [MemberData(nameof(BadTokenNames))]
    public async Task Every_kind_of_bad_token_gets_the_same_401_and_never_reaches_a_backend(string name)
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        var reference = await SendAsync(client, Request("POST", "/api/admin/replay/start")); // no token at all
        Assert.Equal(401, reference.Status);
        var bad = BadToken(name, env);
        foreach (var (method, path) in new[] { ("POST", "/api/admin/replay/start"), ("GET", "/api/ledger/account"), ("POST", "/api/ledger/orders") })
        {
            var request = Request(method, path);
            if (bad.Length > 0) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bad);
            else request.Headers.TryAddWithoutValidation("Authorization", "Bearer");
            var answer = await SendAsync(client, request);
            Assert.Equal(401, answer.Status);
            Assert.Contains("Bearer", answer.Headers);
            Assert.Equal("urn:pptrade:problem:unauthorized", JsonDocument.Parse(answer.Body).RootElement.GetProperty("type").GetString());
            Assert.Equal(JsonDocument.Parse(reference.Body).RootElement.GetProperty("title").GetString(), JsonDocument.Parse(answer.Body).RootElement.GetProperty("title").GetString());
        }
        Assert.Empty(env.Everything());
    }

    [Fact]
    public async Task A_bad_token_on_a_public_route_is_ignored_because_the_route_is_public()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        var answer = await SendAsync(client, Request("GET", "/api/market/instruments", "garbage"));
        Assert.Equal(200, answer.Status);
    }

    [Theory]
    [InlineData("string")]
    [InlineData("number")]
    [InlineData("object")]
    [InlineData("mixed")]
    [InlineData("empty strings")]
    public async Task A_perms_claim_that_is_not_an_array_of_strings_grants_nothing(string shape)
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        object raw = shape switch
        {
            "string" => "replay:control",
            "number" => 7,
            "object" => new Dictionary<string, string> { ["replay:control"] = "yes" },
            "mixed" => new object[] { 1, null!, true },
            _ => new[] { "", "" },
        };
        var token = Tokens.Create(env.Key, rawPerms: raw);
        Assert.Equal(403, (await SendAsync(client, Request("POST", "/api/admin/replay/start", token))).Status);
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status); // still a valid token: authenticated routes work
        Assert.Single(env.Everything());
    }

    [Fact]
    public async Task A_mixed_array_keeps_only_its_real_permission_strings()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        var token = Tokens.Create(env.Key, rawPerms: new object[] { 1, "replay:control", null! });
        Assert.Equal(200, (await SendAsync(client, Request("POST", "/api/admin/replay/start", token))).Status);
    }

    [Fact]
    public async Task The_token_goes_to_the_backend_unchanged_and_the_gateway_adds_no_identity_headers()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        var token = Tokens.Create(env.Key, ["orders:write"]);
        using var request = Request("POST", "/api/ledger/orders", token);
        request.Headers.TryAddWithoutValidation("X-User-Id", "someone-else");
        Assert.Equal(200, (await SendAsync(client, request)).Status);
        Assert.Equal("Bearer " + token, Assert.Single(env.Backends["ledger"]!.Requests).Authorization);
    }

    [Fact]
    public async Task Preflights_health_and_unknown_paths_do_not_need_a_token()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false, settings: new Dictionary<string, string?> { ["Cors:DashboardOrigin"] = "http://localhost:4200" });
        using var client = env.Anonymous();
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/ledger/orders");
        preflight.Headers.TryAddWithoutValidation("Origin", "http://localhost:4200");
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
        Assert.Equal(204, (await SendAsync(client, preflight)).Status);
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/health"))).Status);
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/healthz"))).Status);
        Assert.Equal(404, (await SendAsync(client, Request("GET", "/nothing"))).Status);
    }

    // ---- the key set ----

    [Fact]
    public async Task A_token_signed_with_a_new_key_is_accepted_after_a_rotation_without_a_restart()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", Tokens.Create(env.Key, ["orders:write"])))).Status);
        Assert.Equal(1, env.Jwks.Fetches);

        using var next = new TestKey();
        env.Jwks.Keys = [next.Jwk(), env.Key.Jwk()]; // auth publishes the new key and keeps the old one
        await Task.Delay(1200); // the minimum interval between two fetches (1 s in the tests)
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", Tokens.Create(next, ["orders:write"])))).Status);
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", Tokens.Create(env.Key, ["orders:write"])))).Status); // the old key still works while it is published
        Assert.Equal(2, env.Jwks.Fetches);
    }

    [Fact]
    public async Task A_flood_of_unknown_key_ids_causes_at_most_one_extra_fetch()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false, settings: new Dictionary<string, string?> { ["Auth:JwksMinRefreshSeconds"] = "30" });
        using var client = env.Anonymous();
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", Tokens.Create(env.Key, ["orders:write"])))).Status);
        using var stranger = new TestKey();
        for (var i = 0; i < 40; i++) Assert.Equal(401, (await SendAsync(client, Request("GET", "/api/ledger/account", Tokens.Create(stranger, ["orders:write"], kid: "random-" + i)))).Status);
        Assert.True(env.Jwks.Fetches <= 2, "fetches: " + env.Jwks.Fetches);
    }

    [Fact]
    public async Task When_auth_cannot_be_reached_protected_routes_are_401_and_public_ones_still_work()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        env.Jwks.Failing = true;
        using var client = env.Anonymous();
        var token = Tokens.Create(env.Key, ["orders:write"]);
        Assert.Equal(401, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status);
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/market/instruments"))).Status);
        env.Jwks.Failing = false;
        await Task.Delay(1200);
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status); // and it recovers by itself
    }

    [Fact]
    public async Task The_cache_is_not_kept_forever_a_removed_key_stops_working_after_the_cache_lifetime()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false, settings: new Dictionary<string, string?> { ["Auth:JwksCacheSeconds"] = "2" });
        using var client = env.Anonymous();
        var token = Tokens.Create(env.Key, ["orders:write"]);
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status);
        using var replacement = new TestKey();
        env.Jwks.Keys = [replacement.Jwk()]; // the old key was withdrawn
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status); // still cached
        await Task.Delay(2200);
        Assert.Equal(401, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status);
    }

    [Fact]
    public async Task A_weak_or_private_key_in_the_key_set_is_not_used()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var weak = new TestKey(1024);
        env.Jwks.Keys = [weak.Jwk()];
        using var client = env.Anonymous();
        Assert.Equal(401, (await SendAsync(client, Request("GET", "/api/ledger/account", Tokens.Create(weak, ["orders:write"])))).Status);
    }

    // ---- found by the fresh-context review of E12.2 ----

    [Fact]
    public async Task Requests_that_arrive_while_the_key_set_is_being_fetched_all_wait_for_it_and_are_judged_with_the_new_keys()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        env.Jwks.Delay = TimeSpan.FromMilliseconds(600); // a slow auth at the first fetch: a cold start
        using var client = env.Anonymous();
        var token = Tokens.Create(env.Key, ["orders:write"]);
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SendAsync(client, Request("GET", "/api/ledger/account", token))));
        Assert.All(answers, a => Assert.Equal(200, a.Status));
        Assert.Equal(1, env.Jwks.Fetches);
    }

    [Fact]
    public async Task Requests_during_a_rotation_are_all_accepted_with_one_fetch()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", Tokens.Create(env.Key, ["orders:write"])))).Status);
        using var next = new TestKey();
        env.Jwks.Keys = [next.Jwk(), env.Key.Jwk()];
        env.Jwks.Delay = TimeSpan.FromMilliseconds(500);
        await Task.Delay(1200);
        var token = Tokens.Create(next, ["orders:write"]);
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SendAsync(client, Request("GET", "/api/ledger/account", token))));
        Assert.All(answers, a => Assert.Equal(200, a.Status));
        Assert.Equal(2, env.Jwks.Fetches);
    }

    [Fact]
    public async Task A_client_that_leaves_during_the_fetch_does_not_cancel_it_or_use_up_the_throttle()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false, settings: new Dictionary<string, string?> { ["Auth:JwksMinRefreshSeconds"] = "30" });
        env.Jwks.Delay = TimeSpan.FromMilliseconds(800);
        using var client = env.Anonymous();
        var token = Tokens.Create(env.Key, ["orders:write"]);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await client.SendAsync(Request("GET", "/api/ledger/account", token), cancel.Token));
        await Task.Delay(1200); // the fetch finished on its own
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status); // and the next request needs no second fetch
        Assert.Equal(1, env.Jwks.Fetches);
    }

    [Fact]
    public async Task A_key_set_that_never_finishes_is_cut_off_and_does_not_hold_the_other_requests()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false, settings: new Dictionary<string, string?> { ["Auth:JwksFetchTimeoutSeconds"] = "1" });
        env.Jwks.Delay = TimeSpan.FromSeconds(4);
        using var client = env.Anonymous();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var answer = await SendAsync(client, Request("GET", "/api/ledger/account", Tokens.Create(env.Key, ["orders:write"])));
        Assert.Equal(401, answer.Status);
        Assert.True(clock.Elapsed.TotalSeconds < 3, clock.Elapsed.ToString());
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/market/instruments"))).Status); // public routes never wait
    }

    [Fact]
    public async Task Old_keys_serve_for_one_more_cache_lifetime_while_auth_is_down_and_then_nothing_does()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false, settings: new Dictionary<string, string?> { ["Auth:JwksCacheSeconds"] = "2" });
        using var client = env.Anonymous();
        var token = Tokens.Create(env.Key, ["orders:write"]);
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status);
        env.Jwks.Failing = true;
        await Task.Delay(2300); // the cache has run out, auth is down: the old keys still serve during the grace
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status);
        await Task.Delay(2300); // beyond two cache lifetimes with no fresh keys
        Assert.Equal(401, (await SendAsync(client, Request("GET", "/api/ledger/account", token))).Status);
    }

    [Fact]
    public async Task A_public_route_never_waits_for_or_triggers_a_key_fetch()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        env.Jwks.Delay = TimeSpan.FromSeconds(3);
        using var client = env.Anonymous();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(200, (await SendAsync(client, Request("GET", "/api/market/instruments", Tokens.Create(env.Key, ["orders:write"], kid: "unknown")))).Status);
        Assert.True(clock.Elapsed.TotalSeconds < 2, clock.Elapsed.ToString());
        Assert.Equal(0, env.Jwks.Fetches);
    }

    [Fact]
    public async Task What_a_client_claims_about_identity_never_reaches_a_backend_and_the_forwarded_address_is_the_gateways_own()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        using var request = Request("GET", "/api/ledger/account", Tokens.Create(env.Key, ["orders:write"]));
        request.Headers.TryAddWithoutValidation("X-User-Id", "someone-else");
        request.Headers.TryAddWithoutValidation("X-User-Role", "admin");
        request.Headers.TryAddWithoutValidation("X-Auth-Subject", "someone-else");
        request.Headers.TryAddWithoutValidation("X-Internal-Token", "secret-service-token");
        request.Headers.TryAddWithoutValidation("Forwarded", "for=6.6.6.6");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "6.6.6.6");
        Assert.Equal(200, (await SendAsync(client, request)).Status);
        var seen = Assert.Single(env.Backends["ledger"]!.Requests);
        Assert.DoesNotContain(seen.Headers, h => h.Key.StartsWith("X-User-", StringComparison.OrdinalIgnoreCase) || h.Key.StartsWith("X-Auth-", StringComparison.OrdinalIgnoreCase)
            || h.Key.Equals("X-Internal-Token", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("6.6.6.6", seen.Headers.FirstOrDefault(h => h.Key.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase)).Value ?? "");
    }

    [Fact]
    public async Task A_key_with_a_tiny_exponent_is_not_used()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        var p = env.Key.Rsa.ExportParameters(false);
        env.Jwks.Keys = [new { kty = "RSA", use = "sig", alg = "RS256", kid = env.Key.Kid, n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(new byte[] { 3 }) }];
        using var client = env.Anonymous();
        Assert.Equal(401, (await SendAsync(client, Request("GET", "/api/ledger/account", Tokens.Create(env.Key, ["orders:write"])))).Status);
    }
}
