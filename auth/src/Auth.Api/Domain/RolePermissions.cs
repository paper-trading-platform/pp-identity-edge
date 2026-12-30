namespace Auth.Api.Domain;

/// <summary>
/// The only place a role is mapped to permissions (ADR-016). Gateway and services check the permissions in the token's `perms`
/// claim, never role names; the catalogue of permission names is the `Permission` enum of contracts/openapi/common.yaml.
/// </summary>
public static class RolePermissions
{
    public const string Trader = "trader";
    public const string Admin = "admin";

    private static readonly Dictionary<string, string[]> Table = new()
    {
        [Trader] = ["orders:write"],
        [Admin] = ["replay:control", "users:manage", "instruments:manage"], // users:manage and instruments:manage are issued since contracts v0.6.0 (ADR-016 amendment, E17.2)
    };

    /// <summary>The permissions the roles grant together, sorted and without repeats. An unknown role grants nothing.</summary>
    public static string[] For(IEnumerable<string> roles) =>
        roles.SelectMany(r => Table.GetValueOrDefault(r) ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
}
