using System.Security.Cryptography;
using Auth.Api.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Auth.Tests.Tokens;

// The permission checks (docs/wp/E1.4.md): a tiny application with the service's own filters and one operation that needs `replay:control`,
// because the auth service itself has no admin-only operation yet. Permissions are read from `perms`; role names are never looked at.
public class PermissionTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private readonly RSA _previous = RSA.Create(2048);
    private static readonly Guid User = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["AUTH_JWT_PRIVATE_KEY_PEM"] = TestKeys.PrivatePem;
        builder.Configuration["AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM"] = _previous.ExportSubjectPublicKeyInfoPem();
        builder.Services.AddSingleton(sp => JwtKeys.TryLoad(TestKeys.PrivatePem, _previous.ExportSubjectPublicKeyInfoPem(), out _)!);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<TokenValidator>();
        _app = builder.Build();
        _app.MapGet("/admin/thing", () => Results.Ok("admin")).RequirePermission("replay:control");
        _app.MapGet("/trade/thing", () => Results.Ok("trade")).RequirePermission("orders:write");
        _app.MapGet("/any/thing", (HttpContext http) => Results.Ok(http.GetPrincipal()!.UserId)).RequireAuthenticated();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _previous.Dispose();
    }

    private async Task<int> StatusAsync(string url, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        using var response = await _client.SendAsync(request);
        return (int)response.StatusCode;
    }

    [Fact]
    public async Task A_trader_token_is_403_on_an_admin_operation_and_an_admin_token_passes()
    {
        var trader = TestTokens.Create(User, ["orders:write"], ["trader"]);
        var admin = TestTokens.Create(User, ["orders:write", "replay:control"], ["trader", "admin"]);
        Assert.Equal(403, await StatusAsync("/admin/thing", trader));
        Assert.Equal(200, await StatusAsync("/admin/thing", admin));
        Assert.Equal(200, await StatusAsync("/trade/thing", trader));
    }

    [Fact]
    public async Task Checks_read_perms_and_never_the_role_names()
    {
        var rolesOnly = TestTokens.Create(User, perms: null, roles: ["trader", "admin"]); // says admin, grants nothing
        var emptyPerms = TestTokens.Create(User, perms: [], roles: ["admin"]);
        Assert.Equal(403, await StatusAsync("/admin/thing", rolesOnly));
        Assert.Equal(403, await StatusAsync("/admin/thing", emptyPerms));
        Assert.Equal(403, await StatusAsync("/trade/thing", rolesOnly));
        // and the other way round: a permission without any role is enough
        var permsOnly = TestTokens.Create(User, ["replay:control"], roles: null);
        Assert.Equal(200, await StatusAsync("/admin/thing", permsOnly));
    }

    [Fact]
    public async Task A_missing_or_bad_token_is_401_and_a_good_token_without_the_permission_is_403()
    {
        Assert.Equal(401, await StatusAsync("/admin/thing", null));
        Assert.Equal(401, await StatusAsync("/admin/thing", "garbage"));
        Assert.Equal(401, await StatusAsync("/any/thing", null));
        Assert.Equal(403, await StatusAsync("/admin/thing", TestTokens.Create(User, ["orders:write"])));
        Assert.Equal(200, await StatusAsync("/any/thing", TestTokens.Create(User, [])));
    }

    [Fact]
    public async Task A_token_with_a_malformed_perms_claim_grants_nothing()
    {
        // perms as a string, as a number, containing non-strings: none of them may be read as a permission
        foreach (var claim in new object[] { "replay:control", 7, new object[] { 1, 2 } })
        {
            var token = TestTokensRaw.WithClaim(User, "perms", claim);
            Assert.Equal(403, await StatusAsync("/admin/thing", token));
        }
    }

    [Fact]
    public async Task A_token_with_a_sub_that_is_not_a_guid_is_401()
    {
        Assert.Equal(401, await StatusAsync("/any/thing", TestTokensRaw.WithClaim(User, "sub", "not-a-guid")));
    }

    [Fact]
    public async Task The_previous_key_is_accepted_and_an_unknown_kid_does_not_make_the_validator_look_for_keys()
    {
        var withPrevious = TestTokens.Create(User, ["replay:control"], key: _previous, kid: "previous");
        Assert.Equal(200, await StatusAsync("/admin/thing", withPrevious));
        using var stranger = RSA.Create(2048);
        Assert.Equal(401, await StatusAsync("/admin/thing", TestTokens.Create(User, ["replay:control"], key: stranger, kid: "unknown-kid")));
    }

    [Fact]
    public async Task A_token_a_little_past_its_end_is_accepted_within_the_clock_skew_and_refused_beyond()
    {
        Assert.Equal(200, await StatusAsync("/any/thing", TestTokens.Create(User, [], age: TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(10)))); // 10 s late
        Assert.Equal(401, await StatusAsync("/any/thing", TestTokens.Create(User, [], age: TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(45)))); // 45 s late: beyond 30 s
        Assert.Equal(401, await StatusAsync("/any/thing", TestTokens.Create(User, [], age: TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(90)))); // 90 s late
    }

    // ---- found by the fresh-context review of E1.4 ----

    [Fact]
    public async Task A_token_that_is_not_valid_yet_is_refused_beyond_the_skew()
    {
        Assert.Equal(200, await StatusAsync("/any/thing", TestTokens.Create(User, [], age: TimeSpan.FromSeconds(-10)))); // 10 s early: within the skew
        Assert.Equal(401, await StatusAsync("/any/thing", TestTokens.Create(User, [], age: TimeSpan.FromMinutes(-5)))); // not before, 5 minutes ahead
    }

    [Fact]
    public async Task A_token_without_exp_or_with_a_missing_or_empty_sub_is_refused()
    {
        // signed by hand: the library would add an `exp` of its own
        var kid = JwtKeys.TryLoad(TestKeys.PrivatePem, out _)!.Kid;
        var signingInput = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode("{\"alg\":\"RS256\",\"typ\":\"JWT\",\"kid\":\"" + kid + "\"}") + "."
            + Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode("{\"sub\":\"" + User + "\",\"iss\":\"pptrade-auth\",\"aud\":\"pptrade\"}");
        var noExp = signingInput + "." + Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(
            TestKeys.Rsa.SignData(System.Text.Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.False(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(noExp).TryGetPayloadValue<long>("exp", out _)); // the token really has none
        Assert.Equal(401, await StatusAsync("/any/thing", noExp));
        Assert.Equal(401, await StatusAsync("/any/thing", TestTokensRaw.WithClaim(User, "sub", Guid.Empty.ToString())));
        Assert.Equal(401, await StatusAsync("/any/thing", TestTokensRaw.WithClaim(User, "sub", "")));
        Assert.Equal(401, await StatusAsync("/any/thing", TestTokensRaw.WithClaim(User, "sub", User.ToString("N")))); // a GUID, but not in the form the service issues
    }

    [Theory]
    [InlineData("RS384")]
    [InlineData("PS256")]
    public async Task Only_rs256_is_accepted_even_when_signed_with_the_real_key(string algorithm)
    {
        var key = new Microsoft.IdentityModel.Tokens.RsaSecurityKey(TestKeys.Rsa) { KeyId = JwtKeys.TryLoad(TestKeys.PrivatePem, out _)!.Kid };
        var now = DateTime.UtcNow;
        var token = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Issuer = "pptrade-auth",
            Audience = "pptrade",
            NotBefore = now,
            Expires = now.AddMinutes(15),
            Claims = new Dictionary<string, object> { ["sub"] = User.ToString(), ["perms"] = new[] { "replay:control" } },
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(key, algorithm),
        });
        Assert.Equal(401, await StatusAsync("/admin/thing", token));
    }
}

// The run-time half of deny by default: an endpoint nobody marked is refused, whatever the tests say.
public class DenyUnmarkedTests
{
    [Fact]
    public async Task An_endpoint_with_neither_marker_is_a_500_and_marked_ones_are_not_affected()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(sp => JwtKeys.TryLoad(TestKeys.PrivatePem, out _)!);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<TokenValidator>();
        await using var app = builder.Build();
        app.UseDenyUnmarkedEndpoints();
        app.MapGet("/forgotten", () => Results.Ok("secret"));
        app.MapGet("/open", () => Results.Ok("open")).AllowPublic();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var forgotten = await client.GetAsync("/forgotten");
        Assert.Equal(500, (int)forgotten.StatusCode);
        Assert.DoesNotContain("secret", await forgotten.Content.ReadAsStringAsync());
        Assert.Equal(200, (int)(await client.GetAsync("/open")).StatusCode);
        Assert.Equal(404, (int)(await client.GetAsync("/nothing-here")).StatusCode);
    }
}

/// <summary>Tokens with one claim set to an arbitrary value, signed with the real key.</summary>
public static class TestTokensRaw
{
    public static string WithClaim(Guid sub, string name, object value)
    {
        var claims = new Dictionary<string, object> { ["sub"] = sub.ToString(), ["perms"] = new[] { "orders:write" } };
        claims[name] = value;
        var now = DateTime.UtcNow;
        var descriptor = new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Issuer = "pptrade-auth",
            Audience = "pptrade",
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(15),
            Claims = claims,
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
                new Microsoft.IdentityModel.Tokens.RsaSecurityKey(TestKeys.Rsa) { KeyId = Api.Infrastructure.JwtKeys.TryLoad(TestKeys.PrivatePem, out _)!.Kid },
                Microsoft.IdentityModel.Tokens.SecurityAlgorithms.RsaSha256),
        };
        return new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(descriptor);
    }
}
