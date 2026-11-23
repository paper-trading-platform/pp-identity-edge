using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Features.Accounts.GetMe;

// GET /me (contracts/openapi/auth.yaml, getMe; docs/wp/E1.4.md). Any valid access token. The answer comes from the database, not from the
// token: the roles are the current ones and the permissions are computed from them, so a role change shows here at once while a token keeps
// its `perms` until it expires (ADR-016, at most 15 minutes). A user who no longer exists or is not active gets the same 401 as a bad token.
public static class GetMe
{
    public static IEndpointRouteBuilder MapGetMe(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/me", HandleAsync).RequireAuthenticated();
        return routes;
    }

    private static async Task<IResult> HandleAsync(HttpContext http, AuthDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var caller = http.GetPrincipal()!;
        var user = await db.Users.AsNoTracking().Where(u => u.Id == caller.UserId).Select(u => new { u.Id, u.Email, u.Status }).FirstOrDefaultAsync(ct);
        if (user is null || user.Status != "active")
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return Problems.Unauthorized(http, "urn:pptrade:problem:unauthorized", "Authentication is required");
        }
        var roles = await db.UserRoles.AsNoTracking().Where(r => r.UserId == user.Id).Select(r => r.Role).ToListAsync(ct);
        return Results.Json(new
        {
            userId = user.Id,
            email = user.Email,
            roles = roles.Order(StringComparer.Ordinal).ToArray(),
            permissions = RolePermissions.For(roles),
        });
    }
}
