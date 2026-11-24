using Gateway.Api.Features.Health;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gateway.Tests;

// `Gateway.Api healthcheck`: the image's HEALTHCHECK asks the process itself (docs/wp/E12.4.md).
public class HealthCommandTests
{
    private static async Task<(WebApplication App, int Port)> ServerAsync(int status, TimeSpan? delay = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapGet("/healthz", async () =>
        {
            if (delay is not null) await Task.Delay(delay.Value);
            return Results.StatusCode(status);
        });
        app.MapGet("/health", () => Results.StatusCode(503)); // the backends' aggregate: never what the image asks
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new Uri(address).Port);
    }

    private static Func<string, string?> Env(int port) => name => name == "ASPNETCORE_URLS" ? $"http://+:{port}" : null;

    [Fact]
    public async Task It_is_0_when_healthz_answers_200_even_though_health_would_say_503()
    {
        var (app, port) = await ServerAsync(200);
        await using var _ = app;
        Assert.Equal(0, await HealthCheckCommand.RunAsync(Env(port)));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(404)]
    public async Task It_is_1_for_a_failing_answer(int status)
    {
        var (app, port) = await ServerAsync(status);
        await using var _ = app;
        Assert.Equal(1, await HealthCheckCommand.RunAsync(Env(port)));
    }

    [Fact]
    public async Task It_is_1_when_nothing_listens()
    {
        var (app, port) = await ServerAsync(200);
        await app.StopAsync();
        await app.DisposeAsync();
        Assert.Equal(1, await HealthCheckCommand.RunAsync(Env(port)));
    }

    [Fact]
    public async Task It_is_1_and_does_not_wait_long_for_a_hanging_server()
    {
        var (app, port) = await ServerAsync(200, TimeSpan.FromSeconds(30));
        await using var _ = app;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(1, await HealthCheckCommand.RunAsync(Env(port)));
        Assert.True(clock.Elapsed.TotalSeconds < 8, clock.Elapsed.ToString());
    }

    [Fact]
    public async Task It_prints_nothing()
    {
        var (app, port) = await ServerAsync(500);
        await using var _ = app;
        var original = Console.Out;
        var captured = new StringWriter();
        var originalError = Console.Error;
        Console.SetOut(captured);
        Console.SetError(captured);
        try
        {
            await HealthCheckCommand.RunAsync(Env(port));
        }
        finally
        {
            Console.SetOut(original);
            Console.SetError(originalError);
        }
        Assert.Equal("", captured.ToString());
    }

    [Theory]
    [InlineData("http://+:9090", "9090")]
    [InlineData("http://*:9091", "9091")]
    [InlineData("http://0.0.0.0:9092/", "9092")]
    [InlineData("http://+:9093;http://+:9094", "9093")]
    [InlineData("https://+:8443;http://+:9095", "9095")]
    [InlineData("http://+:-1", "8080")]
    [InlineData("http://+:99999", "8080")]
    [InlineData("http://+:0", "8080")]
    [InlineData("", "8080")]
    [InlineData(null, "8080")]
    public void The_port_comes_from_ASPNETCORE_URLS_with_8080_as_the_default(string? urls, string expected)
    {
        Assert.Equal(expected, HealthCheckCommand.PortOf(urls));
    }
}
