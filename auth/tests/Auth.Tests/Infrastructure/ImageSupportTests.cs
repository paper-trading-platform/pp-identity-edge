using System.Net;
using Auth.Api.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Auth.Tests.Infrastructure;

// The pieces the container image needs (docs/wp/E1.7.md): its own health command and the trusted-proxy list that accepts networks.
public class ImageSupportTests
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
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new Uri(address).Port);
    }

    private static Func<string, string?> Env(int port) => name => name == "ASPNETCORE_URLS" ? $"http://+:{port}" : null;

    [Fact]
    public async Task The_health_command_is_0_when_healthz_answers_200()
    {
        var (app, port) = await ServerAsync(200);
        await using var _ = app;
        Assert.Equal(0, await HealthCheckCommand.RunAsync(Env(port)));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(404)]
    public async Task The_health_command_is_1_for_a_failing_answer(int status)
    {
        var (app, port) = await ServerAsync(status);
        await using var _ = app;
        Assert.Equal(1, await HealthCheckCommand.RunAsync(Env(port)));
    }

    [Fact]
    public async Task The_health_command_is_1_when_nothing_listens()
    {
        var (app, port) = await ServerAsync(200);
        await app.StopAsync();
        await app.DisposeAsync();
        Assert.Equal(1, await HealthCheckCommand.RunAsync(Env(port)));
    }

    [Fact]
    public async Task The_health_command_is_1_and_does_not_wait_long_for_a_hanging_server()
    {
        var (app, port) = await ServerAsync(200, TimeSpan.FromSeconds(30));
        await using var _ = app;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(1, await HealthCheckCommand.RunAsync(Env(port)));
        Assert.True(clock.Elapsed.TotalSeconds < 8, clock.Elapsed.ToString());
    }

    [Fact]
    public async Task The_health_command_prints_nothing()
    {
        var (app, port) = await ServerAsync(500);
        await using var _ = app;
        var original = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        Console.SetError(captured);
        try
        {
            await HealthCheckCommand.RunAsync(Env(port));
        }
        finally
        {
            Console.SetOut(original);
        }
        Assert.Equal("", captured.ToString());
    }

    // ---- AUTH_TRUSTED_PROXIES ----

    [Fact]
    public void An_unset_or_empty_list_trusts_nobody()
    {
        foreach (var value in new string?[] { null, "", "  ", " , ,, " })
        {
            Assert.True(TrustedProxies.TryParse(value, out var proxies, out var error), value);
            Assert.Null(error);
            Assert.Empty(proxies!.Addresses);
            Assert.Empty(proxies.Networks);
        }
    }

    [Fact]
    public void Single_addresses_and_networks_of_both_families_are_read()
    {
        Assert.True(TrustedProxies.TryParse("10.1.2.3, 172.16.0.0/12 ,::1,fd00::/8,,192.168.0.0/16", out var proxies, out _));
        Assert.Equal([IPAddress.Parse("10.1.2.3"), IPAddress.IPv6Loopback], proxies!.Addresses);
        Assert.Equal(3, proxies.Networks.Count);
        Assert.Contains(proxies.Networks, n => n.Contains(IPAddress.Parse("172.20.0.5")));
        Assert.Contains(proxies.Networks, n => n.Contains(IPAddress.Parse("fd12::1")));
        Assert.DoesNotContain(proxies.Networks, n => n.Contains(IPAddress.Parse("172.32.0.1")));
        Assert.DoesNotContain(proxies.Networks, n => n.Contains(IPAddress.Parse("8.8.8.8")));
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.1/33")]
    [InlineData("10.0.0.1/-1")]
    [InlineData("10.0.0.1/abc")]
    [InlineData("::1/129")]
    [InlineData("10.0.0.0/8/8")]
    [InlineData("http://10.0.0.1/path")]
    [InlineData("10.0.0.1, evil-host.example")]
    [InlineData("*")]
    [InlineData("0.0.0.0/0x")]
    public void Anything_else_is_refused_and_the_message_names_the_variable_not_the_value(string value)
    {
        Assert.False(TrustedProxies.TryParse(value, out var proxies, out var error));
        Assert.Null(proxies);
        Assert.Contains("AUTH_TRUSTED_PROXIES", error);
        Assert.DoesNotContain("evil-host", error);
        Assert.DoesNotContain("not-an-address", error);
        Assert.DoesNotContain("path", error);
    }

    [Fact]
    public void A_host_bits_set_network_is_accepted_as_the_network_it_names()
    {
        // `172.20.0.5/12` is how people write "the network of this address": it must still contain its neighbours, not be refused
        Assert.True(TrustedProxies.TryParse("172.20.0.5/12", out var proxies, out _));
        Assert.Contains(proxies!.Networks, n => n.Contains(IPAddress.Parse("172.16.9.9")));
    }
}
