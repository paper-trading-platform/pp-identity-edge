using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Features.Admin.Users.BanUser;

// POST /admin/users/{userId}/ban (contracts/openapi/admin-users.yaml, banUser; docs/wp/E17.2.md). Needs `users:manage` and an active caller.
//
// Two steps, in this order and never in one transaction:
//   (a) one transaction: lock the user row (FOR NO KEY UPDATE, which waits for every login or refresh that read the status FOR SHARE and
//       that has not committed its token yet), set status and banned_at (banned_at only if it was null: a repeat keeps the first time), commit;
//   (b) with nothing locked, revoke every unrevoked refresh token of the user, all families.
// A login or refresh either committed its token before (a) could commit, so (b) sees and revokes it, or it starts after (a) and reads
// "banned". The ban holds the user row only, then the token rows after it let go, so it cannot deadlock with a refresh (token row, then
// user row). A repeated ban runs (b) again, which also repairs a ban that stopped between its two steps. An access token already issued
// stays valid until it expires (at most 15 minutes, ADR-016). Nothing here logs an email, a token or a hash.
public static class BanUser
{
    public static IEndpointRouteBuilder MapBanUser(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/admin/users/{userId}/ban", HandleAsync).RequirePermission("users:manage").RequireActiveCaller();
        return routes;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http, string userId, AuthDbContext db, TimeProvider clock, ILoggerFactory loggers, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!UserIdRule.TryParse(userId, out var target)) return AdminUserStore.BadUserId(http);
        var caller = http.GetPrincipal()!.UserId;
        if (target == caller) return Problems.Conflict(http, "urn:pptrade:problem:cannot-ban-self", "You can't ban yourself");

        var now = clock.GetUtcNow();
        string? before;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            (var callerNow, before) = await UserLocks.LockCallerAndTargetAsync(db, caller, target, ct);
            if (callerNow != "active") return Problems.Forbidden(http); // banned (or gone) while this request waited: nothing changes
            if (before is null) return AdminUserStore.UserNotFound(http);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE users SET status = 'banned',
                                 banned_at = COALESCE(banned_at, {now}),
                                 updated_at = CASE WHEN status = 'banned' THEN updated_at ELSE {now} END
                WHERE id = {target}
                """, ct);
            await tx.CommitAsync(ct);
        }
        await RefreshSessions.RevokeUserAsync(db, target, now, ct);

        loggers.CreateLogger("Auth.Admin.Users").LogInformation("admin user-ban {Outcome} caller={CallerId} target={TargetId}", before == "banned" ? "already-banned" : "banned", caller, target);
        var user = await AdminUserStore.LoadAsync(db, target, ct);
        return user is null ? AdminUserStore.UserNotFound(http) : Results.Json(user);
    }
}
