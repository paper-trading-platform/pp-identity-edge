using System.Text.Json;
using Gateway.Api.Features.Routing;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Gateway.Api.Features.Security;

/// <summary>
/// Token and permission checks of the gateway (docs/wp/E12.2.md, ADR-016). Each YARP route names its policy: `anonymous`, `authenticated`
/// or `perm:&lt;permission&gt;`; a route with no policy is refused (the fallback policy denies). A token is accepted only if it is RS256, signed by a
/// key auth published, from the right issuer for the right audience, unexpired (30 s of skew), with a GUID `sub`. The permissions are read
/// from `perms`, which counts only as an array of strings; the `roles` claim is never looked at. Every refusal is the same 401 (or the same
/// 403) with a fixed body, so the answer never says what was wrong with the token. The header goes on to the backend unchanged.
/// </summary>
public static class GatewaySecurity
{
    public const string Issuer = "pptrade-auth";
    public const string Audience = "pptrade";
    private const int MaxTokenLength = 8192;
    private static readonly string[] Permissions = ["orders:write", "replay:control", "users:manage", "instruments:manage"];

    public static IServiceCollection AddGatewaySecurity(this IServiceCollection services, IConfiguration configuration)
    {
        var url = configuration["Auth:JwksUrl"] ?? "http://auth:8080/.well-known/jwks.json";
        var cache = TimeSpan.FromSeconds(Seconds(configuration["Auth:JwksCacheSeconds"], 300));
        var minRefresh = TimeSpan.FromSeconds(Seconds(configuration["Auth:JwksMinRefreshSeconds"], 30));
        var fetchTimeout = TimeSpan.FromSeconds(Seconds(configuration["Auth:JwksFetchTimeoutSeconds"], 5));
        services.AddSingleton(sp => new JwksKeyStore(
            url,
            new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(30) },
            sp.GetRequiredService<TimeProvider>(), cache, minRefresh, fetchTimeout, sp.GetRequiredService<ILogger<JwksKeyStore>>()));
        services.AddSingleton(TimeProvider.System);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false; // claim names stay as in the token: `sub`, `perms`
            options.RequireHttpsMetadata = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ClockSkew = TimeSpan.FromSeconds(30),
            };
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = async context =>
                {
                    // a public route ignores the token altogether: it neither needs the keys nor waits for them
                    if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
                    {
                        context.NoResult();
                        return;
                    }
                    var header = context.Request.Headers.Authorization;
                    if (header.Count != 1 || header[0] is not { } value || !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return; // no token: a challenge for non-public routes
                    var token = value["Bearer ".Length..].Trim();
                    if (token.Length is 0 or > MaxTokenLength)
                    {
                        context.Fail("token"); // reason is never sent
                        return;
                    }
                    context.Token = token;
                    await context.HttpContext.RequestServices.GetRequiredService<JwksKeyStore>().EnsureFreshAsync(KeyId(token), context.HttpContext.RequestAborted);
                },
                OnTokenValidated = context =>
                {
                    // `sub` must be a GUID, and `perms` counts only as an array of non-empty strings
                    if (context.Principal?.FindFirst("sub")?.Value is not { } sub || !Guid.TryParseExact(sub, "D", out var id) || id == Guid.Empty || context.SecurityToken is not JsonWebToken jwt)
                    {
                        context.Fail("claims");
                        return Task.CompletedTask;
                    }
                    var identity = (System.Security.Claims.ClaimsIdentity)context.Principal.Identity!;
                    foreach (var claim in identity.FindAll("perms").ToArray()) identity.RemoveClaim(claim);
                    if (jwt.TryGetPayloadValue<JsonElement>("perms", out var element) && element.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in element.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name) identity.AddClaim(new System.Security.Claims.Claim("perms", name));
                        }
                    }
                    return Task.CompletedTask;
                },
                OnChallenge = async context =>
                {
                    context.HandleResponse();
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    await Problem.WriteAsync(context.HttpContext, StatusCodes.Status401Unauthorized, "urn:pptrade:problem:unauthorized", "Authentication is required");
                },
                OnForbidden = context => Problem.WriteAsync(context.HttpContext, StatusCodes.Status403Forbidden, "urn:pptrade:problem:forbidden", "You are not allowed to do this"),
            };
        });

        // only auth's published keys, matched by `kid`; a kid that is not published finds no key and the token fails
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<JwksKeyStore>((options, store) =>
            options.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, kid, _) => kid is null ? [] : store.Current.Where(k => k.KeyId == kid));

        var authorization = services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build()) // deny by default: a route with no policy is never open
            .AddPolicy("authenticated", policy => policy.RequireAuthenticatedUser());
        foreach (var permission in Permissions)
        {
            authorization.AddPolicy("perm:" + permission, policy => policy.RequireAuthenticatedUser().RequireClaim("perms", permission));
        }
        return services;
    }

    public static IApplicationBuilder UseGatewaySecurity(this IApplicationBuilder app) => app.UseAuthentication().UseAuthorization();

    private static int Seconds(string? value, int fallback) => int.TryParse(value, out var n) && n > 0 ? n : fallback;

    private static string? KeyId(string token)
    {
        try
        {
            return new JsonWebToken(token).Kid;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
