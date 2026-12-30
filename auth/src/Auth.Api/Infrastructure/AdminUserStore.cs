using Auth.Api.Domain;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Infrastructure;

/// <summary>Reads users the way the admin API shows them (plumbing shared by the slices of Features/Admin/Users; no slice calls another).</summary>
public static class AdminUserStore
{
    public static async Task<AdminUserView?> LoadAsync(AuthDbContext db, Guid id, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => new { u.Id, u.Email, u.Status, u.CreatedAt, u.BannedAt }).FirstOrDefaultAsync(ct);
        if (user is null) return null;
        var roles = await db.UserRoles.AsNoTracking().Where(r => r.UserId == id).Select(r => r.Role).ToListAsync(ct);
        return AdminUserView.From(user.Id, user.Email, roles, user.Status, user.CreatedAt, user.BannedAt);
    }

    public static IResult UserNotFound(HttpContext http) => Problems.NotFound(http, "urn:pptrade:problem:user-not-found", "No such user");

    public static IResult BadUserId(HttpContext http) => Problems.Validation(http, new() { ["userId"] = ["must be a UUID"] });
}
