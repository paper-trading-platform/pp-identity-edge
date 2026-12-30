using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;

namespace Auth.Api.Features.Admin.Users.GetUser;

// GET /admin/users/{userId} (contracts/openapi/admin-users.yaml, getUser; docs/wp/E17.2.md). Needs `users:manage` and an active caller.
// The answer is identity fields only (AdminUserView): no balances, orders or positions (ADR-016 point 5 as amended).
public static class GetUser
{
    public static IEndpointRouteBuilder MapGetUser(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/admin/users/{userId}", HandleAsync).RequirePermission("users:manage").RequireActiveCaller();
        return routes;
    }

    private static async Task<IResult> HandleAsync(HttpContext http, string userId, AuthDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!UserIdRule.TryParse(userId, out var id)) return AdminUserStore.BadUserId(http);
        var user = await AdminUserStore.LoadAsync(db, id, ct);
        return user is null ? AdminUserStore.UserNotFound(http) : Results.Json(user);
    }
}
