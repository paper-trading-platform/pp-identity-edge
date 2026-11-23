using System.Text.RegularExpressions;

namespace Gateway.Tests;

public partial class CorsAndRequestIdTests
{
    private const string Dashboard = "http://localhost:4200";

    private static readonly Dictionary<string, string?> WithCors = new() { ["Cors:DashboardOrigin"] = Dashboard };

    [GeneratedRegex("^[A-Za-z0-9._-]{8,64}$")]
    private static partial Regex IdPattern();

    private static HttpRequestMessage Request(HttpMethod method, string url, string? origin = null, string? requestId = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
        if (requestId is not null) request.Headers.TryAddWithoutValidation("X-Request-Id", requestId);
        return request;
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    // ---- CORS ----

    [Fact]
    public async Task The_dashboard_origin_gets_its_own_origin_back_with_credentials_and_vary()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: WithCors);
        using var response = await env.Client.SendAsync(Request(HttpMethod.Get, "/api/market/instruments", Dashboard));
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(Dashboard, Header(response, "Access-Control-Allow-Origin"));
        Assert.Equal("true", Header(response, "Access-Control-Allow-Credentials"));
        Assert.Contains("Origin", Header(response, "Vary") ?? "");
        Assert.Contains("X-Request-Id", Header(response, "Access-Control-Expose-Headers") ?? "");
        Assert.Contains("Retry-After", Header(response, "Access-Control-Expose-Headers") ?? "");
    }

    [Fact]
    public async Task A_preflight_is_answered_by_the_gateway_and_never_reaches_a_backend()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: WithCors);
        foreach (var path in new[] { "/api/ledger/orders", "/api/auth/login", "/api/admin/replay/start", "/not/a/route" })
        {
            using var request = Request(HttpMethod.Options, path, Dashboard);
            request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
            request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "authorization,content-type,idempotency-key");
            using var response = await env.Client.SendAsync(request);
            Assert.Equal(204, (int)response.StatusCode);
            Assert.Equal(Dashboard, Header(response, "Access-Control-Allow-Origin"));
            Assert.Equal("true", Header(response, "Access-Control-Allow-Credentials"));
            var methods = Header(response, "Access-Control-Allow-Methods") ?? "";
            foreach (var m in new[] { "GET", "POST", "PUT", "DELETE" }) Assert.Contains(m, methods);
            var headers = (Header(response, "Access-Control-Allow-Headers") ?? "").ToLowerInvariant();
            foreach (var h in new[] { "authorization", "content-type", "idempotency-key", "x-request-id" }) Assert.Contains(h, headers);
            Assert.Equal("600", Header(response, "Access-Control-Max-Age"));
        }
        Assert.Empty(env.Everything());
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("null")]
    [InlineData("http://localhost:4200.evil.test")]
    [InlineData("http://localhost:4201")]
    [InlineData("https://localhost:4200")]
    [InlineData("http://LOCALHOST.evil.test")]
    [InlineData("http://localhost:4200/")]
    [InlineData("*")]
    public async Task Any_other_origin_gets_no_cors_headers_not_even_on_a_preflight(string origin)
    {
        await using var env = await GatewayEnv.CreateAsync(settings: WithCors);
        using var simple = await env.Client.SendAsync(Request(HttpMethod.Get, "/api/market/instruments", origin));
        Assert.Null(Header(simple, "Access-Control-Allow-Origin"));
        Assert.Null(Header(simple, "Access-Control-Allow-Credentials"));

        using var preflight = Request(HttpMethod.Options, "/api/ledger/orders", origin);
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
        using var answer = await env.Client.SendAsync(preflight);
        Assert.Null(Header(answer, "Access-Control-Allow-Origin"));
        Assert.Null(Header(answer, "Access-Control-Allow-Methods"));
    }

    [Fact]
    public async Task Without_a_configured_origin_no_origin_is_allowed()
    {
        await using var env = await GatewayEnv.CreateAsync();
        using var response = await env.Client.SendAsync(Request(HttpMethod.Get, "/api/market/instruments", Dashboard));
        Assert.Null(Header(response, "Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("localhost:4200")]
    [InlineData("http://localhost:4200/path")]
    [InlineData("http://localhost:4200?x=1")]
    [InlineData("ftp://localhost")]
    [InlineData("http://*.example.test")]
    [InlineData("http://a.test,http://b.test")]
    public async Task A_bad_origin_setting_stops_the_start_and_names_only_the_setting(string value)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?> { ["Cors:DashboardOrigin"] = value });
        });
        var text = error.ToString();
        Assert.Contains("Cors:DashboardOrigin", text);
    }

    // ---- request id ----

    [Fact]
    public async Task A_good_request_id_is_kept_and_reaches_the_backend_and_the_response()
    {
        await using var env = await GatewayEnv.CreateAsync();
        using var response = await env.Client.SendAsync(Request(HttpMethod.Get, "/api/market/instruments", requestId: "req-1234.abcd_EF"));
        Assert.Equal("req-1234.abcd_EF", Header(response, "X-Request-Id"));
        Assert.Equal("req-1234.abcd_EF", Assert.Single(env.Backends["market-data"]!.Requests).RequestId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("has space in it")]
    [InlineData("quote\"inside-it")]
    [InlineData("semi;colon;inside")]
    [InlineData("ünïcödé-request-id")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123456789")]
    public async Task A_missing_or_odd_request_id_is_replaced_and_the_odd_value_goes_nowhere(string? supplied)
    {
        await using var env = await GatewayEnv.CreateAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/market/instruments");
        if (supplied is not null) request.Headers.TryAddWithoutValidation("X-Request-Id", supplied);
        using var response = await env.Client.SendAsync(request);
        var id = Header(response, "X-Request-Id");
        Assert.NotNull(id);
        Assert.Matches(IdPattern(), id);
        if (!string.IsNullOrEmpty(supplied)) Assert.NotEqual(supplied, id);
        Assert.Equal(id, Assert.Single(env.Backends["market-data"]!.Requests).RequestId);
    }

    [Fact]
    public async Task Two_requests_get_two_different_ids()
    {
        await using var env = await GatewayEnv.CreateAsync();
        var ids = new HashSet<string?>();
        for (var i = 0; i < 20; i++)
        {
            using var response = await env.Client.GetAsync("/api/market/instruments");
            ids.Add(Header(response, "X-Request-Id"));
        }
        Assert.Equal(20, ids.Count);
    }

    [Fact]
    public async Task The_id_is_on_errors_preflights_and_the_health_answer_too()
    {
        await using var env = await GatewayEnv.CreateAsync(absent: ["ledger"], settings: WithCors);
        foreach (var (method, path) in new[] { ("GET", "/nothing"), ("GET", "/api/ledger/orders/.."), ("GET", "/api/ledger/account"), ("GET", "/health"), ("GET", "/healthz") })
        {
            using var response = await env.Client.SendAsync(Request(new HttpMethod(method), path));
            Assert.True(IdPattern().IsMatch(Header(response, "X-Request-Id") ?? ""), path);
        }
        using var preflight = Request(HttpMethod.Options, "/api/ledger/orders", Dashboard);
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
        using var answer = await env.Client.SendAsync(preflight);
        Assert.Matches(IdPattern(), Header(answer, "X-Request-Id") ?? "");
    }
}
