using System.Globalization;
using System.Text.RegularExpressions;

namespace Auth.Api.Domain;

/// <summary>A user as an admin sees them (the `AdminUser` schema of contracts/openapi/admin-users.yaml): identity fields only, nothing else.</summary>
public sealed record AdminUserView(Guid Id, string Email, string[] Roles, string Status, string CreatedAt, string? BannedAt)
{
    public static AdminUserView From(Guid id, string email, IEnumerable<string> roles, string status, DateTimeOffset createdAt, DateTimeOffset? bannedAt) =>
        new(id, email, roles.Order(StringComparer.Ordinal).ToArray(), status, Format(createdAt), bannedAt is null ? null : Format(bannedAt.Value));

    /// <summary>RFC 3339 in UTC with microseconds (what PostgreSQL stores), for example 2026-01-02T14:30:00.123456Z.</summary>
    public static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}

/// <summary>The `UserId` rule of the contract: a lower-case UUID in the hyphenated form, and nothing else.</summary>
public static partial class UserIdRule
{
    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")]
    private static partial Regex Pattern();

    public static bool TryParse(string? raw, out Guid id)
    {
        id = Guid.Empty;
        return raw is not null && Pattern().IsMatch(raw) && Guid.TryParseExact(raw, "D", out id);
    }
}
