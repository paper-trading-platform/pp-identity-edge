using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Features.Admin.Users.ListUsers;

// GET /admin/users (contracts/openapi/admin-users.yaml, listUsers; docs/wp/E17.2.md). Needs `users:manage` and an active caller.
// Ordered by created_at, then id (a unique key, so two users made in the same microsecond neither repeat nor vanish across pages).
// The cursor is opaque to clients: base64url of `u1:<created_at in microseconds since the epoch>:<id>`, the last row of the page. `q` is a
// case-insensitive email PREFIX matched literally: % _ and the escape character are escaped before they reach LIKE.
public static partial class ListUsers
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;
    private const int MaxQueryLength = 254;
    private const int MaxCursorLength = 512;

    [GeneratedRegex(@"^u1:([0-9]{1,18}):([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$")]
    private static partial Regex CursorPattern();

    public static IEndpointRouteBuilder MapListUsers(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/admin/users", HandleAsync).RequirePermission("users:manage").RequireActiveCaller();
        return routes;
    }

    // the end of DateTime, far beyond any real row; a larger cursor is not one this API gave
    private static readonly long MaxMicros = (DateTime.MaxValue.Ticks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;

    private sealed record Position(DateTimeOffset CreatedAt, Guid Id);

    private static async Task<IResult> HandleAsync(HttpContext http, AuthDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var errors = new Dictionary<string, string[]>();
        var query = http.Request.Query;

        // each parameter at most once; a repeated one is as wrong as a bad value
        string? Single(string name)
        {
            if (!query.TryGetValue(name, out var values)) return null;
            if (values.Count == 1) return values[0] ?? "";
            errors[name] = ["must be given once"];
            return null;
        }

        string? status = null;
        if (Single("status") is { } rawStatus)
        {
            if (rawStatus is "active" or "banned") status = rawStatus;
            else errors["status"] = ["must be active or banned"];
        }

        var limit = DefaultLimit;
        if (Single("limit") is { } rawLimit)
        {
            if (int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxLimit) limit = n;
            else errors["limit"] = [$"must be a whole number from 1 to {MaxLimit}"];
        }

        string? prefix = null;
        if (Single("q") is { } rawQ)
        {
            if (rawQ.Length is < 1 or > MaxQueryLength) errors["q"] = [$"must be 1 to {MaxQueryLength} characters"];
            else if (rawQ.Any(char.IsControl)) errors["q"] = ["must not contain control characters"];
            else prefix = LikeEscape(rawQ.ToLowerInvariant()) + "%";
        }

        Position? after = null;
        if (Single("cursor") is { } rawCursor && !TryDecodeCursor(rawCursor, out after)) errors["cursor"] = ["is not a cursor this API gave"];

        if (errors.Count > 0) return Problems.Validation(http, errors);

        var hasCursor = after is not null;
        var cursorAt = after?.CreatedAt ?? DateTimeOffset.UnixEpoch;
        var cursorId = after?.Id ?? Guid.Empty;
        var rows = await db.Users
            .FromSqlInterpolated(
                $"""
                SELECT * FROM users
                WHERE ({status}::text IS NULL OR status = {status})
                  AND ({prefix}::text IS NULL OR lower(email) LIKE {prefix} ESCAPE '\')
                  AND (NOT {hasCursor} OR (created_at, id) > ({cursorAt}, {cursorId}))
                """)
            .AsNoTracking()
            .OrderBy(u => u.CreatedAt).ThenBy(u => u.Id)
            .Take(limit + 1)
            .Select(u => new { u.Id, u.Email, u.Status, u.CreatedAt, u.BannedAt })
            .ToListAsync(ct);

        var page = rows.Take(limit).ToList();
        var ids = page.Select(r => r.Id).ToList();
        var roles = (await db.UserRoles.AsNoTracking().Where(r => ids.Contains(r.UserId)).Select(r => new { r.UserId, r.Role }).ToListAsync(ct))
            .ToLookup(r => r.UserId, r => r.Role);
        var items = page.Select(r => AdminUserView.From(r.Id, r.Email, roles[r.Id], r.Status, r.CreatedAt, r.BannedAt)).ToList();
        var next = rows.Count > limit ? EncodeCursor(page[^1].CreatedAt, page[^1].Id) : null;
        return Results.Json(new { items, nextCursor = next });
    }

    /// <summary>Escapes the LIKE wildcards and the escape character itself, so the text means exactly itself (the query says ESCAPE '\').</summary>
    internal static string LikeEscape(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private static string EncodeCursor(DateTimeOffset createdAt, Guid id)
    {
        var micros = (createdAt.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"u1:{micros}:{id:D}")));
    }

    private static bool TryDecodeCursor(string raw, out Position? position)
    {
        position = null;
        if (raw.Length is < 1 or > MaxCursorLength) return false;
        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(raw);
        }
        catch (FormatException)
        {
            return false;
        }
        if (Base64Url.EncodeToString(bytes) != raw) return false; // only the canonical spelling of what this API issues
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (ArgumentException)
        {
            return false;
        }
        var match = CursorPattern().Match(text);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var micros)) return false;
        if (micros > MaxMicros || !Guid.TryParseExact(match.Groups[2].Value, "D", out var id)) return false;
        position = new Position(new DateTimeOffset(DateTimeOffset.UnixEpoch.UtcTicks + micros * 10, TimeSpan.Zero), id);
        return true;
    }
}
