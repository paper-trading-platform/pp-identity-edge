using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Gateway.Tests;

public class HealthTests
{
    [Fact]
    public async Task Healthz_says_the_gateway_is_alive_without_asking_any_backend()
    {
        await using var env = await GatewayEnv.CreateAsync(absent: ["auth", "market-data", "ledger", "ingestion"]);
        using var response = await env.Client.GetAsync("/healthz");
        Assert.Equal(200, (int)response.StatusCode);
    }

    [Fact]
    public async Task Health_is_200_when_every_backend_is_up_and_asks_the_right_path()
    {
        await using var env = await GatewayEnv.CreateAsync();
        using var response = await env.Client.GetAsync("/health");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal("ok", body.GetProperty("status").GetString());
        foreach (var name in GatewayEnv.Clusters) Assert.Equal("up", body.GetProperty("backends").GetProperty(name).GetString());
        Assert.Equal("/healthz", Assert.Single(env.Backends["auth"]!.Requests).PathAndQuery);
        Assert.Equal("/healthz", Assert.Single(env.IngestionOps!.Requests).PathAndQuery); // the ops port: the control API needs a token on every route (E2.7)
        Assert.Empty(env.Backends["ingestion"]!.Requests);
    }

    [Fact]
    public async Task Health_is_503_and_names_the_backend_that_is_down_without_an_address()
    {
        await using var env = await GatewayEnv.CreateAsync(absent: ["ledger"]);
        env.Backends["market-data"]!.Status = 503; // answers, but unhealthy
        using var response = await env.Client.GetAsync("/health");
        var text = await response.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(503, (int)response.StatusCode);
        Assert.Equal("degraded", body.GetProperty("status").GetString());
        Assert.Equal("down", body.GetProperty("backends").GetProperty("ledger").GetString());
        Assert.Equal("down", body.GetProperty("backends").GetProperty("market-data").GetString());
        Assert.Equal("up", body.GetProperty("backends").GetProperty("auth").GetString());
        Assert.DoesNotContain("127.0.0.1", text);
        Assert.DoesNotContain("http", text);
        Assert.DoesNotContain("backend\":\"", text); // none of a backend's own answer
    }

    [Fact]
    public async Task A_hanging_backend_does_not_hold_the_health_answer_for_long()
    {
        await using var env = await GatewayEnv.CreateAsync();
        env.Backends["auth"]!.Delay = TimeSpan.FromSeconds(20);
        var clock = Stopwatch.StartNew();
        using var response = await env.Client.GetAsync("/health");
        clock.Stop();
        Assert.Equal(503, (int)response.StatusCode);
        Assert.InRange(clock.Elapsed.TotalSeconds, 1.5, 4);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("down", body.GetProperty("backends").GetProperty("auth").GetString());
        Assert.Equal("up", body.GetProperty("backends").GetProperty("ledger").GetString());
    }

    [Fact]
    public async Task The_backends_are_asked_at_the_same_time()
    {
        await using var env = await GatewayEnv.CreateAsync();
        foreach (var backend in env.Backends.Values.Append(env.IngestionOps)) backend!.Delay = TimeSpan.FromSeconds(1);
        var clock = Stopwatch.StartNew();
        using var response = await env.Client.GetAsync("/health");
        clock.Stop();
        Assert.Equal(200, (int)response.StatusCode);
        Assert.True(clock.Elapsed.TotalSeconds < 2.5, clock.Elapsed.ToString()); // four backends of 1 s each, in parallel
    }

    [Fact]
    public async Task Ingestion_is_up_although_its_control_api_refuses_a_request_without_a_token()
    {
        await using var env = await GatewayEnv.CreateAsync();
        env.Backends["ingestion"]!.Status = 401; // what the real control API answers since E2.7
        var (status, ingestion) = await IngestionHealthAsync(env);
        Assert.Equal(200, status);
        Assert.Equal("up", ingestion);
    }

    [Theory]
    [InlineData(true)] // the ops port answers 503 (ingestion cannot reach Kafka)
    [InlineData(false)] // nothing listens on the ops port
    public async Task Ingestion_is_down_when_its_ops_port_says_so_even_if_the_control_api_answers(bool answers)
    {
        var settings = answers ? null : new Dictionary<string, string?> { [IngestionHealthAddress] = "http://127.0.0.1:1" };
        await using var env = await GatewayEnv.CreateAsync(settings: settings);
        env.IngestionOps!.Status = 503;
        var (status, ingestion) = await IngestionHealthAsync(env);
        Assert.Equal(503, status);
        Assert.Equal("down", ingestion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_blank_health_address_means_the_proxied_address(string blank)
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?> { [IngestionHealthAddress] = blank });
        var (status, ingestion) = await IngestionHealthAsync(env);
        Assert.Equal(200, status);
        Assert.Equal("up", ingestion);
        Assert.Equal("/healthz", Assert.Single(env.Backends["ingestion"]!.Requests).PathAndQuery);
        Assert.Empty(env.IngestionOps!.Requests);
    }

    [Fact]
    public async Task The_health_address_is_never_used_for_real_requests()
    {
        await using var env = await GatewayEnv.CreateAsync();
        using var response = await env.Client.GetAsync("/api/admin/replay/status");
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal("/status", Assert.Single(env.Backends["ingestion"]!.Requests).PathAndQuery);
        Assert.Empty(env.IngestionOps!.Requests);
    }

    [Fact]
    public void The_shipped_settings_ask_ingestions_ops_port_and_proxy_to_its_control_api()
    {
        // the file itself: the test environment overrides these addresses
        var clusters = new ConfigurationBuilder().AddJsonFile(Contracts.Find("src/Gateway.Api/appsettings.json")).Build().GetSection("ReverseProxy:Clusters");
        Assert.Equal("http://ingestion:8081", clusters["ingestion:Destinations:d1:Address"]);
        Assert.Equal("http://ingestion:9101", clusters["ingestion:Metadata:HealthAddress"]);
        Assert.Equal("/healthz", clusters["ingestion:Metadata:HealthPath"]);
        foreach (var name in GatewayEnv.Clusters.Where(n => n != "ingestion")) Assert.Null(clusters[name + ":Metadata:HealthAddress"]);
    }

    private const string IngestionHealthAddress = "ReverseProxy:Clusters:ingestion:Metadata:HealthAddress";

    private static async Task<(int Status, string? Ingestion)> IngestionHealthAsync(GatewayEnv env)
    {
        using var response = await env.Client.GetAsync("/health");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return ((int)response.StatusCode, body.GetProperty("backends").GetProperty("ingestion").GetString());
    }
}
