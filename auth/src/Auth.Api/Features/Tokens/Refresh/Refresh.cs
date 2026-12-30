using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Auth.Api.Features.Tokens.Refresh;

// POST /refresh (contracts/openapi/auth.yaml, refresh; docs/wp/E1.5.md).
//
// Rotation with reuse detection. The old token is consumed by ONE conditional UPDATE (not a read followed by a write), so of any number of
// requests with the same token exactly one changes a row. The others find the row already consumed, which is what a replay looks like, and
// end the whole family. Unknown, expired, revoked and reused tokens all get the same 401, so the answer does not say which. The cookie is
// set last, only after the transaction committed. Nothing below formats a token or a hash into a log or a message.
public static class Refresh
{
    public static IEndpointRouteBuilder MapRefresh(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/refresh", HandleAsync).RequireRateLimiting("refresh").AllowPublic();
        return routes;
    }

    private static async Task<IResult> HandleAsync(HttpContext http, AuthDbContext db, TokenIssuer issuer, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        var presented = RefreshSessions.ReadCookie(http.Request);
        if (presented is null) return Invalid(http);

        var now = clock.GetUtcNow();
        var hash = TokenIssuer.Hash(presented);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var consumed = await ConsumeAsync(db, hash, now, ct);
        if (consumed is null)
        {
            // Not consumed by this request: unknown, expired, revoked, or consumed before. Only the last one is a replay.
            var seen = await db.RefreshTokens.AsNoTracking().Where(t => t.TokenHash == hash).Select(t => new { t.FamilyId, t.ConsumedAt }).FirstOrDefaultAsync(ct);
            await tx.CommitAsync(ct);
            if (seen is { ConsumedAt: not null }) await RefreshSessions.RevokeFamilyAsync(db, seen.FamilyId, now, ct); // after the commit: no row lock is held while revoking
            return Invalid(http);
        }

        // FOR SHARE, inside this transaction: a ban's UPDATE waits for us, and its revoke then finds the token stored below (E17.2)
        var status = await UserLocks.ReadStatusForShareAsync(db, consumed.UserId, ct);
        if (status != "active")
        {
            await tx.CommitAsync(ct); // the consumed row is committed first: holding it while locking the family could deadlock with a logout
            await RefreshSessions.RevokeFamilyAsync(db, consumed.FamilyId, now, ct); // a banned or deleted user's session ends here
            return Invalid(http);
        }

        var userId = consumed.UserId;
        var roles = await db.UserRoles.AsNoTracking().Where(r => r.UserId == userId).Select(r => r.Role).ToListAsync(ct);
        var accessToken = issuer.CreateAccessToken(userId, roles); // built first: nothing is stored or sent if it cannot be
        var (refreshValue, refreshHash) = TokenIssuer.NewRefreshToken();
        var replacement = Guid.NewGuid();
        db.RefreshTokens.Add(new RefreshTokenRow
        {
            Id = replacement,
            UserId = userId,
            TokenHash = refreshHash,
            FamilyId = consumed.FamilyId,
            IssuedAt = now,
            ExpiresAt = now + TokenIssuer.RefreshLifetime,
        });
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE refresh_tokens SET replaced_by = {replacement} WHERE id = {consumed.Id}", ct);
        await tx.CommitAsync(ct);

        RefreshCookie.Set(http.Response, refreshValue); // last: only after the new row is committed
        return Results.Json(new
        {
            accessToken,
            tokenType = "Bearer",
            expiresIn = (int)TokenIssuer.AccessLifetime.TotalSeconds,
            userId,
            roles = roles.Order(StringComparer.Ordinal).ToArray(),
            permissions = RolePermissions.For(roles),
        });
    }

    private sealed record Consumed(Guid Id, Guid UserId, Guid FamilyId);

    // The one conditional update: it changes a row only if the token is still unused, unrevoked and unexpired.
    private static async Task<Consumed?> ConsumeAsync(AuthDbContext db, byte[] hash, DateTimeOffset now, CancellationToken ct)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = (NpgsqlTransaction?)db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText =
            "UPDATE refresh_tokens SET consumed_at = GREATEST(@now, issued_at) WHERE token_hash = @hash AND consumed_at IS NULL AND revoked_at IS NULL AND expires_at > @now RETURNING id, user_id, family_id";
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("hash", hash);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new Consumed(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)) : null;
    }

    private static IResult Invalid(HttpContext http)
    {
        RefreshCookie.Clear(http.Response);
        return Problems.Unauthorized(http, "urn:pptrade:problem:refresh-invalid", "The session has ended");
    }
}
