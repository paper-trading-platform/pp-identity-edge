using System.Net;
using System.Text.Json;
using Auth.Tests.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Auth.Tests.Infrastructure;

/// <summary>Sets the peer address of a request from a test header (a test server has none), before everything else runs.</summary>
public sealed class PeerFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, continueWith) =>
        {
            if (context.Request.Headers.TryGetValue("X-Test-Peer", out var peer)) context.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());
            return continueWith();
        });
        next(app);
    };
}

// AUTH_TRUSTED_PROXIES as the rate limits see it (docs/wp/E1.7.md): who can choose their own bucket with X-Forwarded-For.
[Collection(PostgresCollection.Name)]
public class TrustedProxiesWiringTests(PostgresFixture pg)
{
    private static readonly Action<IWebHostBuilder> WithPeer = b => b.ConfigureServices(s => s.AddTransient<IStartupFilter, PeerFilter>());

    private async Task<List<int>> LoginsAsync(string? trusted, string peer, int count = 6)
    {
        var settings = new Dictionary<string, string?> { ["AUTH_LOGIN_RATE_PER_MINUTE"] = "3" };
        if (trusted is not null) settings["AUTH_TRUSTED_PROXIES"] = trusted;
        await using var env = await AuthEnv.CreateAsync(pg, settings, WithPeer);
        var statuses = new List<int>();
        for (var i = 0; i < count; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { email = $"user{i}@example.test", password = "not-the-password-" + i }), System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-Test-Peer", peer);
            request.Headers.Add("X-Forwarded-For", $"203.0.113.{i + 1}"); // a different client every time
            statuses.Add((int)(await env.Client.SendAsync(request)).StatusCode);
        }
        return statuses;
    }

    [Fact]
    public async Task A_peer_inside_a_trusted_network_is_believed_so_each_client_gets_its_own_bucket()
    {
        Assert.All(await LoginsAsync("172.16.0.0/12", "172.20.0.5"), s => Assert.Equal(401, s));
    }

    [Fact]
    public async Task A_peer_outside_the_trusted_networks_is_not_believed_and_everybody_shares_the_peers_bucket()
    {
        Assert.Equal([401, 401, 401, 429, 429, 429], await LoginsAsync("172.16.0.0/12", "8.8.8.8"));
    }

    [Fact]
    public async Task With_nothing_configured_the_header_is_ignored()
    {
        Assert.Equal([401, 401, 401, 429, 429, 429], await LoginsAsync(null, "172.20.0.5"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_value_trusts_nobody(string blank)
    {
        Assert.Equal([401, 401, 401, 429, 429, 429], await LoginsAsync(blank, "172.20.0.5"));
    }
}
