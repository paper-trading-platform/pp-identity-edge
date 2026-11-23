using System.Diagnostics;
using System.Text.Json;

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
        Assert.Equal("/status", Assert.Single(env.Backends["ingestion"]!.Requests).PathAndQuery); // the replay control API has no /healthz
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
        foreach (var backend in env.Backends.Values) backend!.Delay = TimeSpan.FromSeconds(1);
        var clock = Stopwatch.StartNew();
        using var response = await env.Client.GetAsync("/health");
        clock.Stop();
        Assert.Equal(200, (int)response.StatusCode);
        Assert.True(clock.Elapsed.TotalSeconds < 2.5, clock.Elapsed.ToString()); // four backends of 1 s each, in parallel
    }
}
