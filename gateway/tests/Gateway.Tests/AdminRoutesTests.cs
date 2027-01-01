using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.Tests;

// The admin APIs of docs/wp/E17.3.md: user admin goes to auth and needs `users:manage`, instrument admin goes to market-data-api and needs
// `instruments:manage`. The operations and their permission come from the contracts, so a typo in appsettings.json is a red test, not an open route.
public class AdminRoutesTests
{
    private const string UserId = "3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b";
    private const string Query = "?status=banned&q=a%20b%25&cursor=abc&limit=5";

    private static readonly string[] Files = ["admin-users.yaml", "admin-instruments.yaml"];

    private static string Fill(string path) => path.Replace("{symbol}", "BTCUSDT").Replace("{userId}", UserId);

    private static string BackendOf(string permission) => permission == "perm:users:manage" ? "auth" : "market-data";

    private static string Other(string permission) => permission == "perm:users:manage" ? "instruments:manage" : "users:manage";

    public static IEnumerable<object[]> AdminOperations() =>
        Files.SelectMany(Contracts.OperationsWithAccess).Select(o => new object[] { o.Method, o.Path, o.Access });

    private static async Task<(int Status, string Body)> SendAsync(HttpClient client, string method, string path, string? token)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PUT") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        using var response = await client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public void The_contracts_list_exactly_the_six_admin_operations_and_each_needs_its_own_permission()
    {
        var all = Files.SelectMany(Contracts.OperationsWithAccess).OrderBy(o => o.Path).ThenBy(o => o.Method).ToArray();
        Assert.Equal(
            new[]
            {
                "POST /api/admin/instruments/{symbol}/disable perm:instruments:manage",
                "POST /api/admin/instruments/{symbol}/enable perm:instruments:manage",
                "GET /api/admin/users perm:users:manage",
                "GET /api/admin/users/{userId} perm:users:manage",
                "POST /api/admin/users/{userId}/ban perm:users:manage",
                "POST /api/admin/users/{userId}/unban perm:users:manage",
            }.Order(StringComparer.Ordinal),
            all.Select(o => o.Method + " " + o.Path + " " + o.Access).Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(AdminOperations))]
    public async Task Without_the_permission_the_answer_is_401_or_403_and_no_backend_sees_the_request(string method, string path, string access)
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        var url = Fill(path) + Query;
        var permission = access["perm:".Length..];

        Assert.Equal(401, (await SendAsync(client, method, url, null)).Status);
        Assert.Equal(403, (await SendAsync(client, method, url, Tokens.Create(env.Key, ["orders:write"], ["trader"]))).Status); // a trader
        Assert.Equal(403, (await SendAsync(client, method, url, Tokens.Create(env.Key, ["replay:control"], ["admin"]))).Status); // an admin of another kind
        Assert.Equal(403, (await SendAsync(client, method, url, Tokens.Create(env.Key, [Other(access)], ["admin"]))).Status); // the other admin permission
        Assert.Equal(403, (await SendAsync(client, method, url, Tokens.Create(env.Key, ["orders:write", "replay:control", Other(access)]))).Status); // every permission but this one
        Assert.Equal(403, (await SendAsync(client, method, url, Tokens.Create(env.Key, null, ["trader", "admin"]))).Status); // role names alone grant nothing
        Assert.Equal(403, (await SendAsync(client, method, url, Tokens.Create(env.Key, rawPerms: permission))).Status); // `perms` as a string, not an array
        Assert.Equal(403, (await SendAsync(client, method, url, Tokens.Create(env.Key, [permission.ToUpperInvariant()]))).Status); // permission names are exact
        Assert.Equal(403, (await SendAsync(client, method, url, Tokens.Create(env.Key, [permission + " "]))).Status);
        Assert.Empty(env.Everything());
    }

    [Theory]
    [MemberData(nameof(AdminOperations))]
    public async Task With_the_permission_the_request_reaches_exactly_its_backend_with_the_path_and_query_the_backend_serves(string method, string path, string access)
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        var token = Tokens.Create(env.Key, [access["perm:".Length..]], ["admin"]);
        var answer = await SendAsync(client, method, Fill(path) + Query, token);

        Assert.Equal(200, answer.Status);
        var backend = BackendOf(access);
        Assert.Equal(backend, JsonDocument.Parse(answer.Body).RootElement.GetProperty("backend").GetString());
        var seen = Assert.Single(env.Everything());
        Assert.Single(env.Backends[backend]!.Requests);
        Assert.Equal(method, seen.Method);
        Assert.Equal(Fill(path)["/api".Length..] + Query, seen.PathAndQuery); // `/api` removed, nothing else: auth and market-data-api serve `/admin/...`
        Assert.Equal("Bearer " + token, seen.Authorization);
    }

    [Fact]
    public async Task A_token_with_both_admin_permissions_reaches_both_backends()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        var token = Tokens.Create(env.Key, ["users:manage", "instruments:manage"]);
        Assert.Equal(200, (await SendAsync(client, "POST", "/api/admin/users/" + UserId + "/ban", token)).Status);
        Assert.Equal(200, (await SendAsync(client, "POST", "/api/admin/instruments/BTCUSDT/disable", token)).Status);
        Assert.Equal("/admin/users/" + UserId + "/ban", Assert.Single(env.Backends["auth"]!.Requests).PathAndQuery);
        Assert.Equal("/admin/instruments/BTCUSDT/disable", Assert.Single(env.Backends["market-data"]!.Requests).PathAndQuery);
    }

    [Fact]
    public async Task The_replay_routes_and_the_new_admin_routes_stay_apart()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        using var client = env.Anonymous();
        var replay = Tokens.Create(env.Key, ["replay:control"]);
        var users = Tokens.Create(env.Key, ["users:manage"]);
        Assert.Equal(200, (await SendAsync(client, "POST", "/api/admin/replay/start", replay)).Status);
        Assert.Equal(403, (await SendAsync(client, "POST", "/api/admin/replay/start", users)).Status);
        Assert.Equal(403, (await SendAsync(client, "POST", "/api/admin/users/" + UserId + "/ban", replay)).Status);
        Assert.Single(env.Everything());
    }

    [Fact]
    public async Task The_route_table_gives_each_admin_route_one_exact_path_one_method_and_its_permission()
    {
        await using var env = await GatewayEnv.CreateAsync();
        var config = env.Factory.Services.GetRequiredService<IConfiguration>();
        var admin = config.GetSection("ReverseProxy:Routes").GetChildren()
            .Where(r => r["Match:Path"]!.StartsWith("/api/admin/users", StringComparison.Ordinal) || r["Match:Path"]!.StartsWith("/api/admin/instruments", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(6, admin.Length);
        foreach (var route in admin)
        {
            var path = route["Match:Path"]!;
            Assert.Single(route.GetSection("Match:Methods").GetChildren());
            Assert.DoesNotContain('*', path);
            Assert.Null(route["Match:Hosts"]);
            var expected = path.StartsWith("/api/admin/users", StringComparison.Ordinal) ? ("auth", "perm:users:manage") : ("market-data", "perm:instruments:manage");
            Assert.Equal(expected, (route["ClusterId"]!, route["AuthorizationPolicy"]!));
            Assert.Equal("/api", Assert.Single(route.GetSection("Transforms").GetChildren())["PathRemovePrefix"]);
        }
    }

    public static IEnumerable<object[]> NeverRouted() =>
    [
        ["POST", "/api/admin/users/x/delete"],
        ["POST", "/api/admin/users/" + UserId + "/delete"],
        ["GET", "/api/admin/users/" + UserId + "/ban/extra"],
        ["POST", "/api/admin/users/" + UserId + "/ban/extra"],
        ["POST", "/api/admin/users//ban"],
        ["GET", "/api/admin/users/" + UserId + "/roles"],
        ["GET", "/api/admin/users/%2e%2e/replay/status"],
        ["GET", "/api/admin/users/../replay/status"],
        ["POST", "/api/admin/users/%2e%2e/instruments/BTCUSDT/disable"],
        ["POST", "/api/admin/instruments/%2e%2e/users/" + UserId + "/ban"],
        ["GET", "/api/admin/instruments"],
        ["POST", "/api/admin/instruments"],
        ["GET", "/api/admin/instruments/"],
        ["POST", "/api/admin/instruments/disable"],
        ["GET", "/api/admin/instruments/BTCUSDT"],
        ["POST", "/api/admin/instruments/BTCUSDT"],
        ["POST", "/api/admin/instruments/BTCUSDT/delete"],
        ["POST", "/api/admin/instruments/BTCUSDT/disable/extra"],
        ["GET", "/api/admin"],
        ["GET", "/api/admin/"],
        ["GET", "/api/admin/anything"],
        ["POST", "/api/admin/anything"],
        ["GET", "/api/admin/anything/else"],
        ["GET", "/admin/users"],
        ["GET", "/admin/users/" + UserId],
        ["POST", "/admin/users/" + UserId + "/ban"],
        ["POST", "/admin/instruments/BTCUSDT/disable"],
        ["GET", "/api/auth/admin/users"],
        ["GET", "/api/market/admin/instruments/BTCUSDT/disable"],
        ["POST", "/api/market/admin/instruments/BTCUSDT/disable"],
        ["POST", "/api/ledger/admin/users/" + UserId + "/ban"],
    ];

    [Theory]
    [MemberData(nameof(NeverRouted))]
    public async Task A_path_that_is_not_an_exact_admin_operation_is_refused_even_for_a_token_with_every_permission(string method, string rawPath)
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        var everything = Tokens.Create(env.Key, ["orders:write", "replay:control", "users:manage", "instruments:manage"]);
        var (status, body) = await env.RawAsync(method, rawPath, everything);
        Assert.True(status is 404 or 400, rawPath + " gave " + status);
        Assert.Empty(env.Everything());
        Assert.DoesNotContain("backend", body);

        var (anonymous, _) = await env.RawAsync(method, rawPath, null); // and with no token at all it is refused too, never forwarded
        Assert.True(anonymous is 404 or 400 or 401, rawPath + " gave " + anonymous + " without a token");
        Assert.Empty(env.Everything());
    }

    // ASP.NET routing matches a trailing slash to the same route, as it does for every other route of the gateway: it is the same operation and the same check
    [Theory]
    [InlineData("POST", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b/ban/")]
    [InlineData("GET", "/api/admin/users/")]
    [InlineData("POST", "/api/admin/instruments/BTCUSDT/disable/")]
    public async Task A_trailing_slash_does_not_get_round_the_permission(string method, string path)
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        Assert.Equal(401, (await env.RawAsync(method, path, null)).Status);
        Assert.Equal(403, (await env.RawAsync(method, path, Tokens.Create(env.Key, ["orders:write", "replay:control"]))).Status);
        Assert.Equal(403, (await env.RawAsync(method, path, Tokens.Create(env.Key, [path.Contains("users") ? "instruments:manage" : "users:manage"]))).Status);
        Assert.Empty(env.Everything());
        // with the right permission the same path is forwarded as it is, `/api` removed and the slash kept (the backend checks again)
        var right = Tokens.Create(env.Key, [path.Contains("users") ? "users:manage" : "instruments:manage"]);
        Assert.Equal(200, (await env.RawAsync(method, path, right)).Status);
        Assert.Equal(path["/api".Length..], Assert.Single(env.Everything()).PathAndQuery);
    }

    [Theory]
    [InlineData("POST", "/API/Admin/Users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b/Ban", "/Admin/Users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b/Ban")]
    [InlineData("POST", "/api/ADMIN/instruments/BTCUSDT/DISABLE", "/ADMIN/instruments/BTCUSDT/DISABLE")]
    public async Task A_path_in_another_case_needs_the_same_permission_and_only_api_is_removed(string method, string path, string backendPath)
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        Assert.Equal(401, (await env.RawAsync(method, path, null)).Status);
        Assert.Equal(403, (await env.RawAsync(method, path, Tokens.Create(env.Key, ["orders:write", "replay:control"]))).Status);
        Assert.Empty(env.Everything());
        var right = Tokens.Create(env.Key, [path.Contains("sers", StringComparison.OrdinalIgnoreCase) ? "users:manage" : "instruments:manage"]);
        Assert.Equal(200, (await env.RawAsync(method, path, right)).Status);
        Assert.Equal(backendPath, Assert.Single(env.Everything()).PathAndQuery);
    }

    [Theory]
    [InlineData("PUT", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b/ban")]
    [InlineData("GET", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b/ban")]
    [InlineData("DELETE", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b/ban")]
    [InlineData("GET", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b/unban")]
    [InlineData("PUT", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b/unban")]
    [InlineData("POST", "/api/admin/users")]
    [InlineData("DELETE", "/api/admin/users")]
    [InlineData("PUT", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b")]
    [InlineData("PATCH", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b")]
    [InlineData("DELETE", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b")]
    [InlineData("POST", "/api/admin/users/3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b")]
    [InlineData("GET", "/api/admin/instruments/BTCUSDT/disable")]
    [InlineData("PUT", "/api/admin/instruments/BTCUSDT/disable")]
    [InlineData("DELETE", "/api/admin/instruments/BTCUSDT/disable")]
    [InlineData("GET", "/api/admin/instruments/BTCUSDT/enable")]
    [InlineData("PUT", "/api/admin/instruments/BTCUSDT/enable")]
    public async Task A_method_the_contract_does_not_list_does_not_reach_the_backend_even_with_every_permission(string method, string path)
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        var everything = Tokens.Create(env.Key, ["orders:write", "replay:control", "users:manage", "instruments:manage"]);
        var (status, _) = await env.RawAsync(method, path, everything);
        Assert.True(status is 404 or 405, path + " gave " + status);
        Assert.Empty(env.Everything());
    }
}
