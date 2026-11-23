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

    /// <summary>Revokes every token of the family that is not revoked yet. Rows are locked in id order, so two callers cannot deadlock.</summary>
    public static Task<int> RevokeFamilyAsync(AuthDbContext db, Guid familyId, DateTimeOffset now, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE refresh_tokens SET revoked_at = GREATEST({now}, issued_at) -- never before the row was issued (a concurrent request can hold an earlier clock reading)
            WHERE id IN (SELECT id FROM refresh_tokens WHERE family_id = {familyId} AND revoked_at IS NULL ORDER BY id FOR UPDATE)
            """, ct);
}
