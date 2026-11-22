using System.Security.Cryptography;
using Auth.Api.Infrastructure;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Auth.Api.Domain;

/// <summary>
/// Issues the access token and the refresh token of a sign-in. The access token is an RS256 JWT of 15 minutes (`sub` is the user id, which is
/// also the ledger account id; `perms` comes from the roles, `roles` is for display: ADR-016). The refresh token is 32 random bytes in
/// base64url; only its SHA-256 is ever stored. The library does the JWT work: nothing is hand-rolled.
/// </summary>
public sealed class TokenIssuer(JwtKeys keys, TimeProvider clock)
{
    public const string Issuer = "pptrade-auth";
    public const string Audience = "pptrade";
    public static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(7);

    public string CreateAccessToken(Guid userId, IReadOnlyCollection<string> roles)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now + AccessLifetime,
            SigningCredentials = new SigningCredentials(keys.SigningKey, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = userId.ToString(),
                ["jti"] = Guid.NewGuid().ToString(),
                ["perms"] = RolePermissions.For(roles),
                ["roles"] = roles.Order(StringComparer.Ordinal).ToArray(),
            },
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    /// <summary>A new refresh token: the value to hand to the client once, and the SHA-256 to store.</summary>
    public static (string Value, byte[] Hash) NewRefreshToken()
    {
        var value = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        return (value, Hash(value));
    }

    public static byte[] Hash(string refreshToken) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(refreshToken));
}
