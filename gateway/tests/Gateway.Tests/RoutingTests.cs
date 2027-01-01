using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.Tests;

// The route table of docs/wp/E12.1.md against in-process fake backends.
public class RoutingTests
{
    private static readonly string[] Files = ["auth.yaml", "market-data.yaml", "ledger.yaml", "admin-replay.yaml", "admin-users.yaml", "admin-instruments.yaml"];

    private static string ClusterFor(string path) => path switch
    {
        _ when path.StartsWith("/api/auth/", StringComparison.Ordinal) => "auth",
        _ when path.StartsWith("/api/market/", StringComparison.Ordinal) => "market-data",
        _ when path.StartsWith("/api/ledger/", StringComparison.Ordinal) => "ledger",
        _ when path.StartsWith("/api/admin/replay/", StringComparison.Ordinal) => "ingestion",
        _ when path.StartsWith("/api/admin/users", StringComparison.Ordinal) => "auth",
        _ when path.StartsWith("/api/admin/instruments/", StringComparison.Ordinal) => "market-data",
        _ => throw new InvalidOperationException(path),
    };

    // what the gateway removes: the whole API prefix for replay; for the two user and instrument admin APIs only `/api` (the backends serve `/admin/...`, E17.3 D1)
    private static string Prefix(string path) => path.StartsWith("/api/admin/replay/", StringComparison.Ordinal) ? "/api/admin/replay"
        : path.StartsWith("/api/admin/users", StringComparison.Ordinal) || path.StartsWith("/api/admin/instruments/", StringComparison.Ordinal) ? "/api"
        : path[..path.IndexOf('/', 5)];

    private static string Fill(string path) => path.Replace("{symbol}", "BTCUSDT").Replace("{id}", "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d").Replace("{userId}", "3f1e2d4c-5b6a-4978-8a9b-0c1d2e3f4a5b");

    public static IEnumerable<object[]> ContractOperations() =>
        Files.SelectMany(Contracts.Operations).Select(o => new object[] { o.Method, o.Path });

    [Theory]
    [MemberData(nameof(ContractOperations))]
    public async Task Every_contract_operation_reaches_its_own_backend_with_the_prefix_removed(string method, string path)
    {
        await using var env = await GatewayEnv.CreateAsync();
        var concrete = Fill(path);
        using var request = new HttpRequestMessage(new HttpMethod(method), concrete);
        if (method is "POST" or "PUT") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await env.Client.SendAsync(request);

        Assert.Equal(200, (int)response.StatusCode);
        var cluster = ClusterFor(path);
        Assert.Equal(cluster, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("backend").GetString());
        var seen = Assert.Single(env.Everything()); // exactly one request reached any backend
        Assert.Equal(method, seen.Method);
        Assert.Equal(concrete[Prefix(path).Length..], seen.PathAndQuery);
        Assert.Single(env.Backends[cluster]!.Requests);
    }

    [Fact]
    public async Task Query_string_body_and_authorization_header_pass_through_unchanged()
    {
        await using var env = await GatewayEnv.CreateAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ledger/orders?dryRun=false&x=a%20b")
        {
            Content = new StringContent("{\"symbol\":\"BTCUSDT\",\"qty\":\"1\"}", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + env.DefaultToken);
        using var response = await env.Client.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
        var seen = Assert.Single(env.Backends["ledger"]!.Requests);
        Assert.Equal("/orders?dryRun=false&x=a%20b", seen.PathAndQuery);
        Assert.Equal("{\"symbol\":\"BTCUSDT\",\"qty\":\"1\"}", seen.Body);
        Assert.Equal("Bearer " + env.DefaultToken, seen.Authorization);
    }

    [Fact]
    public async Task The_route_table_is_exactly_the_contracts_and_nothing_more()
    {
        await using var env = await GatewayEnv.CreateAsync();
        var config = env.Factory.Services.GetRequiredService<IConfiguration>();
        var routes = config.GetSection("ReverseProxy:Routes").GetChildren()
            .Select(r => (Method: r.GetSection("Match:Methods").GetChildren().Single().Value!, Path: r["Match:Path"]!))
            .Order().ToArray();
        var contract = Files.SelectMany(Contracts.Operations).Order().ToArray();
        Assert.Equal(contract.Select(c => c.Method + " " + c.Path), routes.Select(r => r.Method + " " + r.Path));
        Assert.DoesNotContain(routes, r => r.Path.Contains('*') || r.Path.Contains("{**", StringComparison.Ordinal)); // an allow-list, never a catch-all
    }

    public static IEnumerable<object[]> NeverRouted() =>
    [
        ["GET", "/"],
        ["GET", "/api"],
        ["GET", "/api/ledger"],
        ["GET", "/api/ledger/internal/orders/open"],
        ["POST", "/api/ledger/internal/orders/0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d/fill"],
        ["POST", "/internal/orders/0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d/fill"],
        ["GET", "/internal/orders/open"],
        ["GET", "//api/ledger/internal/orders/open"],
        ["GET", "/api/ledger//internal/orders/open"],
        ["GET", "/api/ledger/orders/../internal/orders/open"],
        ["GET", "/api/ledger/orders/%2e%2e/internal/orders/open"],
        ["GET", "/api/ledger/internal%2forders/open"],
        ["GET", "/api/ledger/internal%5corders/open"],
        ["GET", "/api/ledger/orders/.."],
        ["GET", "/api/ledger/orders/%2e%2e"],
        ["GET", "/api/ledger/orders/."],
        ["GET", "/api/market/instruments/.."],
        ["GET", "/api/market/healthz"],
        ["GET", "/api/market/metrics"],
        ["GET", "/api/admin/replay/metrics"],
        ["GET", "/api/admin/replay/healthz"],
        ["GET", "/api/auth/.well-known/jwks.json"],
        ["GET", "/.well-known/jwks.json"],
        ["GET", "/stream"],
        ["GET", "/metrics"],
        ["GET", "/swagger"],
    ];

    [Theory]
    [MemberData(nameof(NeverRouted))]
    public async Task A_path_that_is_not_in_the_allow_list_is_refused_and_no_backend_sees_it(string method, string rawPath)
    {
        await using var env = await GatewayEnv.CreateAsync();
        var (status, body) = await env.RawAsync(method, rawPath);
        Assert.True(status is 404 or 400, rawPath + " gave " + status);
        Assert.Empty(env.Everything());
        Assert.DoesNotContain("backend", body);
    }

    [Theory]
    [InlineData("DELETE", "/api/ledger/orders")]
    [InlineData("PUT", "/api/ledger/orders/0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d")]
    [InlineData("GET", "/api/auth/login")]
    [InlineData("POST", "/api/market/instruments")]
    [InlineData("GET", "/api/admin/replay/start")]
    [InlineData("PATCH", "/api/market/watchlists/0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d")]
    public async Task A_method_the_contract_does_not_list_does_not_reach_the_backend(string method, string path)
    {
        await using var env = await GatewayEnv.CreateAsync();
        var (status, _) = await env.RawAsync(method, path);
        Assert.True(status is 404 or 405, path + " gave " + status);
        Assert.Empty(env.Everything());
    }

    [Fact]
    public async Task A_backend_error_passes_through_and_a_dead_backend_is_a_plain_502_that_says_nothing_about_it()
    {
        await using var env = await GatewayEnv.CreateAsync(absent: ["ledger"]);
        env.Backends["market-data"]!.Status = 500;
        using var failing = await env.Client.GetAsync("/api/market/instruments");
        Assert.Equal(500, (int)failing.StatusCode);
        Assert.Contains("market-data", await failing.Content.ReadAsStringAsync());

        using var dead = await env.Client.GetAsync("/api/ledger/account");
        var text = await dead.Content.ReadAsStringAsync();
        Assert.Equal(502, (int)dead.StatusCode);
        Assert.Equal("application/problem+json", dead.Content.Headers.ContentType?.MediaType);
        Assert.Equal("urn:pptrade:problem:bad-gateway", JsonDocument.Parse(text).RootElement.GetProperty("type").GetString());
        Assert.DoesNotContain("127.0.0.1", text);
        Assert.DoesNotContain("ledger", text);
    }

    [Fact]
    public async Task The_address_of_a_backend_comes_from_configuration()
    {
        await using var env = await GatewayEnv.CreateAsync();
        var config = env.Factory.Services.GetRequiredService<IConfiguration>();
        Assert.Equal(env.Backends["auth"]!.Address, config["ReverseProxy:Clusters:auth:Destinations:d1:Address"]);
    }
}
