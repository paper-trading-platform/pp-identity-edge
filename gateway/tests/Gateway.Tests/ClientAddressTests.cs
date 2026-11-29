using System.Net;
using Gateway.Api.Features.Forwarding;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace Gateway.Tests;

/// <summary>E12.5: who the gateway says the client is.</summary>
public class ClientAddressTests
{
    private static TrustedProxies Trust(string value)
    {
        Assert.True(TrustedProxies.TryParse(value, out var proxies, out _));
        return proxies!;
    }

    private static string? Resolve(string? peer, string trusted, params string[] header) =>
        ClientAddress.Resolve(peer is null ? null : IPAddress.Parse(peer), header, Trust(trusted))?.ToString();

    [Theory]
    [InlineData("203.0.113.9", "10.0.0.0/8", "6.6.6.6", "203.0.113.9")] // untrusted peer: the header is never believed
    [InlineData("203.0.113.9", "", "6.6.6.6", "203.0.113.9")] // nobody trusted
    [InlineData("10.0.0.2", "10.0.0.0/8", "198.51.100.7", "198.51.100.7")] // the trusted proxy says who the client is
    [InlineData("10.0.0.2", "10.0.0.0/8", "6.6.6.6, 198.51.100.7", "198.51.100.7")] // a forged first entry, a real last one: the last untrusted
    [InlineData("10.0.0.2", "10.0.0.0/8", "198.51.100.7, 10.0.0.9", "198.51.100.7")] // a second trusted proxy in the chain is skipped
    [InlineData("10.0.0.2", "10.0.0.0/8", "10.0.0.5, 10.0.0.9", "10.0.0.5")] // every entry trusted: the leftmost
    [InlineData("10.0.0.2", "10.0.0.0/8", "2001:db8::7", "2001:db8::7")] // IPv6 clients
    [InlineData("10.0.0.2", "10.0.0.0/8", "::ffff:198.51.100.7", "198.51.100.7")] // mapped addresses are the IPv4 address
    [InlineData("::ffff:10.0.0.2", "10.0.0.0/8", "198.51.100.7", "198.51.100.7")] // a mapped peer is the IPv4 peer
    [InlineData("10.0.0.2", "10.0.0.2", "198.51.100.7", "198.51.100.7")] // a single address as the list
    [InlineData("10.0.0.2", "192.168.0.0/16, 10.0.0.0/8", "198.51.100.7", "198.51.100.7")] // several entries in the list
    public void The_client_is_the_right_most_address_that_is_not_a_trusted_proxy(string peer, string trusted, string header, string expected) =>
        Assert.Equal(expected, Resolve(peer, trusted, header));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-ip")]
    [InlineData("198.51.100.7:4711")] // a port
    [InlineData("example.com")]
    [InlineData("198.51.100.7, garbage")] // one bad entry spoils the whole header
    [InlineData("198.51.100.7,")]
    [InlineData("1.1.1.1, 2.2.2.2, 3.3.3.3, 4.4.4.4, 5.5.5.5, 6.6.6.6, 7.7.7.7, 8.8.8.8, 9.9.9.9, 10.1.1.1, 11.1.1.1, 12.1.1.1, 13.1.1.1, 14.1.1.1, 15.1.1.1, 16.1.1.1, 17.1.1.1, 18.1.1.1, 19.1.1.1, 20.1.1.1, 21.1.1.1")] // 21 entries
    public void A_header_that_cannot_be_trusted_whole_is_ignored_and_the_peer_is_the_client(string header) =>
        Assert.Equal("10.0.0.2", Resolve("10.0.0.2", "10.0.0.0/8", header));

    [Fact]
    public void A_huge_header_is_refused_before_it_is_taken_apart()
    {
        Assert.Equal("10.0.0.2", Resolve("10.0.0.2", "10.0.0.0/8", new string('1', 100_000) + ",1.1.1.1"));
        Assert.Equal("10.0.0.2", Resolve("10.0.0.2", "10.0.0.0/8", string.Join(",", Enumerable.Repeat("1.1.1.1", 5000))));
    }

    [Fact]
    public void No_header_means_the_peer()
    {
        Assert.Equal("10.0.0.2", Resolve("10.0.0.2", "10.0.0.0/8"));
    }

    [Fact]
    public void Several_header_lines_are_one_list()
    {
        Assert.Equal("198.51.100.7", Resolve("10.0.0.2", "10.0.0.0/8", "6.6.6.6", "198.51.100.7"));
    }

    [Fact]
    public void A_connection_without_an_address_is_never_trusted_and_has_no_client_address()
    {
        Assert.Null(ClientAddress.Resolve(null, ["6.6.6.6"], Trust("10.0.0.0/8")));
    }

    [Theory]
    [InlineData("0.0.0.0/0")] // everybody is not a proxy
    [InlineData("::/0")]
    [InlineData("10.0.0.0/7")] // wider than a /8
    [InlineData("fd00::/15")] // wider than a /16
    [InlineData(",")] // names nothing: a typo that would silently trust nobody
    [InlineData(" , ,")]
    [InlineData("0x7f.0.0.1")] // not four plain decimal parts
    [InlineData("10.0.0.1/ 8")]
    public void A_list_that_trusts_everybody_or_nobody_by_mistake_is_refused(string value) =>
        Assert.False(TrustedProxies.TryParse(value, out _, out _));

    [Fact]
    public void Host_bits_are_cleared_like_auth_does_so_one_value_serves_both_services()
    {
        Assert.Equal("198.51.100.7", Resolve("10.9.9.9", "10.0.0.1/8", "198.51.100.7")); // 10.9.9.9 is in 10.0.0.0/8
        Assert.Equal("10.9.9.9", Resolve("10.9.9.9", "172.30.0.5/16", "198.51.100.7")); // not in 172.30.0.0/16: the peer
        Assert.Equal("198.51.100.7", Resolve("fd00::5", "fd00::1/16", "198.51.100.7"));
    }

    [Theory]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/-1")]
    [InlineData("nonsense")]
    [InlineData("10.0.0.0/8, nonsense")]
    [InlineData("10.0.0.1/")]
    public void A_bad_list_is_refused_without_quoting_it(string value)
    {
        Assert.False(TrustedProxies.TryParse(value, out _, out var error));
        Assert.Contains("Gateway:TrustedProxies", error);
        Assert.DoesNotContain(value, error);
    }
}

/// <summary>E12.5 through the real gateway: what the auth backend gets.</summary>
public class ClientAddressGatewayTests
{
    private static readonly IReadOnlyDictionary<string, string?> Trusting = new Dictionary<string, string?> { ["Gateway:TrustedProxies"] = "10.0.0.0/8" };

    /// <summary>One request from a peer with this address, with these X-Forwarded-For lines, as the gateway's own server sees it.</summary>
    private static async Task<(int Status, IReadOnlyList<string> Forwarded)> SendAsync(GatewayEnv env, string peer, params string[] header)
    {
        var context = await env.Factory.Server.SendAsync(c =>
        {
            c.Request.Method = "POST";
            c.Request.Path = "/api/auth/login";
            c.Request.ContentType = "application/json";
            c.Request.Body = new MemoryStream("{}"u8.ToArray());
            c.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            foreach (var h in header) c.Request.Headers.Append("X-Forwarded-For", h);
        });
        var seen = env.Backends["auth"]!.Requests.Last();
        var lines = seen.Headers.Where(h => h.Key.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
        return (context.Response.StatusCode, lines);
    }

    [Fact]
    public async Task With_no_trusted_proxy_a_forged_header_never_arrives_and_the_peer_is_forwarded()
    {
        await using var env = await GatewayEnv.CreateAsync(withDefaultToken: false);
        var (status, lines) = await SendAsync(env, "10.0.0.2", "6.6.6.6");
        Assert.Equal(200, status);
        Assert.Equal(["10.0.0.2"], lines);
    }

    [Fact]
    public async Task A_trusted_proxy_tells_the_backend_who_the_client_is_with_exactly_one_address()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?>(Trusting), withDefaultToken: false);
        var (_, lines) = await SendAsync(env, "10.0.0.2", "198.51.100.7");
        Assert.Equal(["198.51.100.7"], lines);
    }

    [Fact]
    public async Task A_chain_with_a_forged_start_gives_the_real_client_only()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?>(Trusting), withDefaultToken: false);
        var (_, lines) = await SendAsync(env, "10.0.0.2", "6.6.6.6, 198.51.100.7");
        Assert.Equal(["198.51.100.7"], lines);
    }

    [Fact]
    public async Task The_same_forged_header_from_an_untrusted_peer_gives_the_peer()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?>(Trusting), withDefaultToken: false);
        var (_, lines) = await SendAsync(env, "203.0.113.9", "198.51.100.7");
        Assert.Equal(["203.0.113.9"], lines);
    }

    [Fact]
    public async Task A_garbage_header_from_a_trusted_peer_gives_the_peer_and_no_chain()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?>(Trusting), withDefaultToken: false);
        var (_, lines) = await SendAsync(env, "10.0.0.2", "6.6.6.6, not-an-ip");
        Assert.Equal(["10.0.0.2"], lines);
    }

    [Fact]
    public async Task Forwarded_and_the_identity_headers_are_still_removed_for_a_trusted_proxy()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?>(Trusting), withDefaultToken: false);
        await env.Factory.Server.SendAsync(c =>
        {
            c.Request.Method = "POST";
            c.Request.Path = "/api/auth/login";
            c.Request.ContentType = "application/json";
            c.Request.Body = new MemoryStream("{}"u8.ToArray());
            c.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.2");
            c.Request.Headers["X-Forwarded-For"] = "198.51.100.7";
            c.Request.Headers["Forwarded"] = "for=6.6.6.6";
            c.Request.Headers["X-User-Id"] = "someone-else";
        });
        var seen = env.Backends["auth"]!.Requests.Last();
        Assert.DoesNotContain(seen.Headers, h => h.Key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) || h.Key.StartsWith("X-User-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_other_forwarded_headers_are_the_gateways_not_the_clients()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?>(Trusting), withDefaultToken: false);
        await env.Factory.Server.SendAsync(c =>
        {
            c.Request.Method = "POST";
            c.Request.Path = "/api/auth/login";
            c.Request.ContentType = "application/json";
            c.Request.Body = new MemoryStream("{}"u8.ToArray());
            c.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.2");
            c.Request.Headers["X-Forwarded-Host"] = "evil.example";
            c.Request.Headers["X-Forwarded-Proto"] = "gopher";
            c.Request.Headers["X-Forwarded-Prefix"] = "/evil";
        });
        var seen = env.Backends["auth"]!.Requests.Last();
        string Value(string name) => seen.Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? "";
        Assert.DoesNotContain("evil", Value("X-Forwarded-Host"));
        Assert.NotEqual("gopher", Value("X-Forwarded-Proto"));
        Assert.DoesNotContain("evil", Value("X-Forwarded-Prefix"));
    }

    [Fact]
    public async Task Several_header_lines_from_a_trusted_proxy_arrive_as_one_address()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?>(Trusting), withDefaultToken: false);
        var (_, lines) = await SendAsync(env, "10.0.0.2", "6.6.6.6", "198.51.100.7");
        Assert.Equal(["198.51.100.7"], lines);
    }

    [Fact]
    public async Task A_connection_without_an_address_is_forwarded_without_one()
    {
        await using var env = await GatewayEnv.CreateAsync(settings: new Dictionary<string, string?>(Trusting), withDefaultToken: false);
        await env.Factory.Server.SendAsync(c =>
        {
            c.Request.Method = "POST";
            c.Request.Path = "/api/auth/login";
            c.Request.ContentType = "application/json";
            c.Request.Body = new MemoryStream("{}"u8.ToArray());
            c.Connection.RemoteIpAddress = null;
            c.Request.Headers["X-Forwarded-For"] = "6.6.6.6";
        });
        var seen = env.Backends["auth"]!.Requests.Last();
        Assert.DoesNotContain(seen.Headers, h => h.Key.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase) && h.Value.Contains("6.6.6.6"));
    }

    [Fact]
    public async Task A_bad_setting_stops_the_start_with_exit_code_2_and_a_message_that_names_the_setting_but_not_the_value()
    {
        // the real program, started as a process: it must refuse before it builds the host
        var dll = Path.Combine(AppContext.BaseDirectory, "Gateway.Api.dll");
        Assert.True(File.Exists(dll), "Gateway.Api.dll is next to the tests");
        var info = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{dll}\"") { RedirectStandardError = true, RedirectStandardOutput = true };
        info.Environment["Gateway__TrustedProxies"] = "secret-looking-value";
        using var process = System.Diagnostics.Process.Start(info)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(2, process.ExitCode);
        Assert.Contains("Gateway:TrustedProxies", errors);
        Assert.DoesNotContain("secret-looking-value", errors);
    }
}
