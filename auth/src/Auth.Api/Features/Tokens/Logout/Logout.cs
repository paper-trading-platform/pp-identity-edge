using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Features.Tokens.Logout;

// POST /logout (contracts/openapi/auth.yaml, logout; docs/wp/E1.5.md). Revokes the whole family of the presented token, so a copied cookie
// cannot outlive the logout, and clears the cookie. Always the same 204, also with no cookie, an unknown token or a second call: nothing
// about the token is revealed.
public static class Logout
{
    public static IEndpointRouteBuilder MapLogout(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/logout", HandleAsync).RequireRateLimiting("logout").AllowPublic();
        return routes;
    }

    private static async Task<IResult> HandleAsync(HttpContext http, AuthDbContext db, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        var presented = RefreshSessions.ReadCookie(http.Request);
        if (presented is not null)
        {
            var hash = TokenIssuer.Hash(presented);
            var family = await db.RefreshTokens.AsNoTracking().Where(t => t.TokenHash == hash).Select(t => (Guid?)t.FamilyId).FirstOrDefaultAsync(ct);
            if (family is not null) await RefreshSessions.RevokeFamilyAsync(db, family.Value, clock.GetUtcNow(), ct);
        }
        RefreshCookie.Clear(http.Response);
        return Results.NoContent();
    }
}
