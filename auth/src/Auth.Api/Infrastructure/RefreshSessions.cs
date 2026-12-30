using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Infrastructure;

/// <summary>What /refresh and /logout share: reading the cookie and revoking a family (every token one login made).</summary>
public static class RefreshSessions
{
    // a real token is 43 base64url characters; anything much longer is junk and is not even hashed
    private const int MaxCookieLength = 200;

    public static string? ReadCookie(HttpRequest request)
    {
        var value = request.Cookies[RefreshCookie.Name];
        return string.IsNullOrEmpty(value) || value.Length > MaxCookieLength ? null : value;
    }

    /// <summary>
    /// Revokes every token of the family that is not revoked yet, and repeats until a pass finds nothing left. A refresh running at the same
    /// moment inserts its new token after this statement took its snapshot (PostgreSQL READ COMMITTED), so one pass can miss it; the next
    /// pass starts with a new snapshot and sees it. Call it with NO transaction open that holds a row of the family (a caller that holds
    /// one could deadlock with a second revoker). Rows are locked in id order so two revokers do not deadlock each other.
    /// </summary>
    public static async Task RevokeFamilyAsync(AuthDbContext db, Guid familyId, DateTimeOffset now, CancellationToken ct)
    {
        for (var pass = 0; pass < 5; pass++)
        {
            var revoked = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE refresh_tokens SET revoked_at = GREATEST({now}, issued_at) -- never before the row was issued (a concurrent request can hold an earlier clock reading)
                WHERE id IN (SELECT id FROM refresh_tokens WHERE family_id = {familyId} AND revoked_at IS NULL ORDER BY id FOR UPDATE)
                """, ct);
            if (revoked == 0) return;
        }
    }

    /// <summary>
    /// Revokes every refresh token of a user that is not revoked yet, in every family (a ban, E17.2). Same rules as RevokeFamilyAsync: call it
    /// with NO transaction open, after the status change committed; it repeats until a pass finds nothing left. A login or refresh that read the
    /// user's status FOR SHARE (UserLocks) has committed its token before the ban's UPDATE could commit, so the first pass already sees it.
    /// </summary>
    public static async Task RevokeUserAsync(AuthDbContext db, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        for (var pass = 0; pass < 5; pass++)
        {
            var revoked = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE refresh_tokens SET revoked_at = GREATEST({now}, issued_at)
                WHERE id IN (SELECT id FROM refresh_tokens WHERE user_id = {userId} AND revoked_at IS NULL ORDER BY id FOR UPDATE)
                """, ct);
            if (revoked == 0) return;
        }
    }
}
