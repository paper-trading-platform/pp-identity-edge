using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Features.Admin.Users.UnbanUser;

// POST /admin/users/{userId}/unban (contracts/openapi/admin-users.yaml, unbanUser; docs/wp/E17.2.md). Needs `users:manage` and an active caller.
// Sets the status back to `active` and clears banned_at. Login works again; the refresh tokens the ban revoked stay revoked, and nothing here
// touches a live token (it revokes only what a ban left behind, see below). Idempotent: unbanning an active user changes nothing, not even updated_at.
public static class UnbanUser
{
    public static IEndpointRouteBuilder MapUnbanUser(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/admin/users/{userId}/unban", HandleAsync).RequirePermission("users:manage").RequireActiveCaller();
        return routes;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http, string userId, AuthDbContext db, TimeProvider clock, ILoggerFactory loggers, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!UserIdRule.TryParse(userId, out var target)) return AdminUserStore.BadUserId(http);
        var caller = http.GetPrincipal()!.UserId;

        var now = clock.GetUtcNow();
        // A ban that stopped between its two steps leaves the user banned with live refresh tokens. Revoke them while the user is still
        // banned (no new token can appear then), so the unban never brings a token from before the ban back to life (E17.2 review).
        var current = await db.Users.AsNoTracking().Where(u => u.Id == target).Select(u => u.Status).FirstOrDefaultAsync(ct);
        if (current == "banned") await RefreshSessions.RevokeUserAsync(db, target, now, ct);
        string? before;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            (var callerNow, before) = await UserLocks.LockCallerAndTargetAsync(db, caller, target, ct);
            if (callerNow != "active") return Problems.Forbidden(http); // banned (or gone) while this request waited: nothing changes
            if (before is null) return AdminUserStore.UserNotFound(http);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE users SET status = 'active',
                                 banned_at = NULL,
                                 updated_at = CASE WHEN status = 'active' THEN updated_at ELSE {now} END
                WHERE id = {target}
                """, ct);
            await tx.CommitAsync(ct);
        }

        loggers.CreateLogger("Auth.Admin.Users").LogInformation("admin user-unban {Outcome} caller={CallerId} target={TargetId}", before == "active" ? "already-active" : "unbanned", caller, target);
        var user = await AdminUserStore.LoadAsync(db, target, ct);
        return user is null ? AdminUserStore.UserNotFound(http) : Results.Json(user);
    }
}
