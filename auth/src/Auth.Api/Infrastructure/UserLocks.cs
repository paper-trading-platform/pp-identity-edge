using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Infrastructure;

/// <summary>
/// The read that makes a ban safe against a login or refresh running at the same moment (docs/wp/E17.2.md part 5).
/// Login and refresh call it INSIDE the transaction that stores the new refresh token. `FOR SHARE` keeps the user row from being updated
/// until that transaction ends, so a ban's UPDATE waits for it (and its revoke, which runs after the ban committed, then sees the new token),
/// or the transaction starts after the ban and reads "banned". Lock order: a refresh holds its token row and then waits for the user row;
/// a ban holds only the user row and revokes tokens after it committed, so there is no cycle.
/// </summary>
public static class UserLocks
{
    /// <summary>The user's status with a share lock on the row until the current transaction ends; null when the user does not exist.</summary>
    public static Task<string?> ReadStatusForShareAsync(AuthDbContext db, Guid userId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("the share lock only means something inside the transaction that stores the token");
        return db.Database.SqlQuery<string>($"SELECT status AS \"Value\" FROM users WHERE id = {userId} FOR SHARE").FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Ban and unban (E17.2 review): the caller's and the target's rows, locked together in id order (so two admins who act on each other at
    /// the same moment cannot deadlock: one waits for the other), and both statuses read under the lock. The caller's status read here, not the
    /// one the endpoint filter read before, decides: an admin banned while their own request waited is refused. A missing row is null.
    /// </summary>
    public static async Task<(string? Caller, string? Target)> LockCallerAndTargetAsync(AuthDbContext db, Guid caller, Guid target, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("the row locks only mean something inside the transaction that changes the status");
        var rows = await db.Database.SqlQuery<UserStatusRow>(
            $"SELECT id AS \"Id\", status AS \"Status\" FROM users WHERE id IN ({caller}, {target}) ORDER BY id FOR NO KEY UPDATE").ToListAsync(ct);
        return (rows.FirstOrDefault(r => r.Id == caller)?.Status, rows.FirstOrDefault(r => r.Id == target)?.Status);
    }
}

/// <summary>A user id and status, read with a row lock (<see cref="UserLocks.LockCallerAndTargetAsync"/>).</summary>
public sealed class UserStatusRow
{
    public Guid Id { get; set; }
    public string Status { get; set; } = "";
}
