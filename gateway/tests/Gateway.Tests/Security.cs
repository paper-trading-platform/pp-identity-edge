using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Gateway.Tests;

/// <summary>A signing key pair as auth would publish it (the kid is a random name, which is all the gateway needs).</summary>
public sealed class TestKey : IDisposable
{
    public TestKey(int bits = 2048)
    {
        Rsa = RSA.Create(bits);
        Kid = "k-" + Guid.NewGuid().ToString("N")[..12];
    }

    public RSA Rsa { get; }

    public string Kid { get; }

    public object Jwk()
    {
        var p = Rsa.ExportParameters(false);
        return new { kty = "RSA", use = "sig", alg = "RS256", kid = Kid, n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) };
    }

    public void Dispose() => Rsa.Dispose();
}

/// <summary>Auth's key-set endpoint: serves what the test sets, counts the fetches and can be made to fail.</summary>
public sealed class FakeJwks : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _fetches;

    private FakeJwks(WebApplication app, string url)
    {
        _app = app;
        Url = url;
    }

    public string Url { get; }

    public int Fetches => Volatile.Read(ref _fetches);

    public bool Failing { get; set; }

    /// <summary>Holds every answer back this long (a slow auth).</summary>
    public TimeSpan Delay { get; set; }

    public object[] Keys { get; set; } = [];

    public static async Task<FakeJwks> StartAsync(params TestKey[] keys)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FakeJwks? self = null;
        app.MapGet("/.well-known/jwks.json", async () =>
        {
            Interlocked.Increment(ref self!._fetches);
            if (self.Delay > TimeSpan.Zero) await Task.Delay(self.Delay);
            return self.Failing ? Results.StatusCode(500) : Results.Json(new { keys = self.Keys });
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self = new FakeJwks(app, address + "/.well-known/jwks.json") { Keys = keys.Select(k => k.Jwk()).ToArray() };
        return self;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>Makes access tokens the way a hostile or sloppy client might: any algorithm, key, audience, issuer, claims and lifetime.</summary>
public static class Tokens
{
    public static string Create(
        TestKey key, string[]? perms = null, string[]? roles = null, string alg = SecurityAlgorithms.RsaSha256, string issuer = "pptrade-auth",
        string audience = "pptrade", TimeSpan? age = null, string? sub = null, string? kid = null, object? rawPerms = null)
    {
        var now = DateTime.UtcNow - (age ?? TimeSpan.Zero);
        var claims = new Dictionary<string, object> { ["sub"] = sub ?? Guid.NewGuid().ToString(), ["jti"] = Guid.NewGuid().ToString() };
        if (rawPerms is not null) claims["perms"] = rawPerms;
        else if (perms is not null) claims["perms"] = perms;
        if (roles is not null) claims["roles"] = roles;
        var descriptor = new SecurityTokenDescriptor { Issuer = issuer, Audience = audience, IssuedAt = now, NotBefore = now, Expires = now + TimeSpan.FromMinutes(15), Claims = claims };
        if (alg == SecurityAlgorithms.HmacSha256)
        {
            // algorithm confusion: signed with the PUBLIC key bytes as an HMAC secret
            descriptor.SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key.Rsa.ExportRSAPublicKey()) { KeyId = kid ?? key.Kid }, SecurityAlgorithms.HmacSha256);
        }
        else
        {
            descriptor.SigningCredentials = new SigningCredentials(new RsaSecurityKey(key.Rsa) { KeyId = kid ?? key.Kid }, alg);
        }
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public static string AlgNone(TestKey key, string[] perms) =>
        Base64UrlEncoder.Encode("{\"alg\":\"none\",\"typ\":\"JWT\",\"kid\":\"" + key.Kid + "\"}") + "."
        + Base64UrlEncoder.Encode(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["sub"] = Guid.NewGuid().ToString(),
            ["perms"] = perms,
            ["iss"] = "pptrade-auth",
            ["aud"] = "pptrade",
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds(),
        })) + ".";

    /// <summary>Signed by hand so that a claim can be left out entirely (the library adds an `exp` of its own).</summary>
    public static string WithoutExp(TestKey key, string[] perms)
    {
        var input = Base64UrlEncoder.Encode("{\"alg\":\"RS256\",\"typ\":\"JWT\",\"kid\":\"" + key.Kid + "\"}") + "."
            + Base64UrlEncoder.Encode(JsonSerializer.Serialize(new Dictionary<string, object> { ["sub"] = Guid.NewGuid().ToString(), ["perms"] = perms, ["iss"] = "pptrade-auth", ["aud"] = "pptrade" }));
        return input + "." + Base64UrlEncoder.Encode(key.Rsa.SignData(System.Text.Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}
