using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Infrastructure;

/// <summary>Endpoint metadata: this endpoint is open to everyone on purpose (deny by default: a test fails for an endpoint with neither marker).</summary>
public sealed record PublicEndpoint;

/// <summary>Endpoint metadata: this endpoint needs a valid access token (and, when named, a permission).</summary>
public sealed record ProtectedEndpoint(string? Permission);

/// <summary>
/// Authorization of this service's own endpoints (ADR-016). A missing or bad token is a 401 that never says why; a valid token without the
/// permission is a 403. Checks look only at the token's `perms`, never at role names.
/// </summary>
public static class Authz
{
    private const string PrincipalKey = "pptrade.principal";

    /// <summary>Marks an endpoint as open to everyone on purpose.</summary>
    public static TBuilder AllowPublic<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new PublicEndpoint());

    public static TBuilder RequireAuthenticated<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.Protect(null);

    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string permission) where TBuilder : IEndpointConventionBuilder =>
        builder.Protect(permission);

    /// <summary>
    /// For privileged operations that act on other users (E17.2, ADR-016 amendment): after the token and its permission passed, the caller's own
    /// row is read on every request, and anything but an existing `active` user is the same 403 as a missing permission. The token's `perms` are
    /// never enough alone: a banned admin's access token stays valid for up to 15 minutes. Add it AFTER RequirePermission (filters run in the order
    /// they are added); without a verified caller it refuses, so a wrong order fails closed.
    /// </summary>
    public static TBuilder RequireActiveCaller<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var caller = http.GetPrincipal();
            var status = caller is null
                ? null
                : await http.RequestServices.GetRequiredService<AuthDbContext>().Users.AsNoTracking()
                    .Where(u => u.Id == caller.UserId).Select(u => u.Status).FirstOrDefaultAsync(http.RequestAborted);
            if (status != "active")
            {
                http.Response.Headers.CacheControl = "no-store";
                return Problems.Forbidden(http);
            }
            return await next(context);
        });

    /// <summary>
    /// Deny by default at run time: a request that reaches an endpoint with neither marker gets a 500 problem (it is a programming error, and
    /// nothing of the endpoint runs). Put it after routing (the implicit routing of a WebApplication is enough).
    /// </summary>
    public static IApplicationBuilder UseDenyUnmarkedEndpoints(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
            var endpoint = http.GetEndpoint();
            if (endpoint is not null && endpoint.Metadata.GetMetadata<PublicEndpoint>() is null && endpoint.Metadata.GetMetadata<ProtectedEndpoint>() is null)
            {
                http.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await Problems.Internal(http).ExecuteAsync(http);
                return;
            }
            await next();
        });

    /// <summary>The caller of a protected endpoint, or null when the endpoint is not protected.</summary>
    public static Principal? GetPrincipal(this HttpContext http) => http.Items.TryGetValue(PrincipalKey, out var p) ? p as Principal : null;

    private static TBuilder Protect<TBuilder>(this TBuilder builder, string? permission) where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new ProtectedEndpoint(permission));
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var principal = await http.RequestServices.GetRequiredService<TokenValidator>().ValidateAsync(BearerToken(http.Request));
            if (principal is null)
            {
                http.Response.Headers.WWWAuthenticate = "Bearer";
                http.Response.Headers.CacheControl = "no-store";
                return Problems.Unauthorized(http, "urn:pptrade:problem:unauthorized", "Authentication is required");
            }
            if (permission is not null && !principal.Has(permission))
            {
                http.Response.Headers.CacheControl = "no-store";
                return Problems.Forbidden(http);
            }
            http.Items[PrincipalKey] = principal;
            return await next(context);
        });
        return builder;
    }

    // "Authorization: Bearer <token>" exactly: another scheme, a second value or an empty token is no token
    private static string? BearerToken(HttpRequest request)
    {
        var values = request.Headers.Authorization;
        if (values.Count != 1) return null;
        var header = values[0];
        const string scheme = "Bearer ";
        if (header is null || !header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return null;
        var token = header[scheme.Length..].Trim();
        return token.Length == 0 ? null : token;
    }
}
