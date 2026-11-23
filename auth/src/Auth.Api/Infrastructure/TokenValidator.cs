using System.Text.Json;
using Auth.Api.Domain;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Auth.Api.Infrastructure;

/// <summary>Who a valid access token says the caller is: the user id (`sub`) and the permissions of `perms`.</summary>
public sealed record Principal(Guid UserId, IReadOnlySet<string> Permissions)
{
    public bool Has(string permission) => Permissions.Contains(permission);
}

/// <summary>
/// Verifies an access token with the current and the previous public key and nothing else. RS256 only (a token cannot pick its own
/// algorithm, so `none` and HS256-with-the-public-key-as-secret fail), the issuer and audience as issued, `exp` and `nbf` with at most 30
/// seconds of clock skew, and a `sub` that is a GUID. The token's `kid` is never used to fetch or guess a key: only the two configured keys
/// are tried. `perms` is read defensively (anything but an array of strings grants nothing). The reason for a refusal is not reported.
/// </summary>
public sealed class TokenValidator
{
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);
    private const int MaxTokenLength = 8192;

    private readonly TokenValidationParameters _parameters;
    private readonly JsonWebTokenHandler _handler = new();

    public TokenValidator(JwtKeys keys, TimeProvider clock)
    {
        _parameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            IssuerSigningKeys = keys.VerificationKeys,
            TryAllIssuerSigningKeys = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ValidateIssuer = true,
            ValidIssuer = TokenIssuer.Issuer,
            ValidateAudience = true,
            ValidAudience = TokenIssuer.Audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = ClockSkew,
            // our own clock and our own skew: a token is valid from `nbf` minus the skew to `exp` plus the skew, and must have an `exp`
            LifetimeValidator = (notBefore, expires, _, _) =>
            {
                var now = clock.GetUtcNow().UtcDateTime;
                return expires is not null && now <= expires.Value + ClockSkew && (notBefore is null || now >= notBefore.Value - ClockSkew);
            },
        };
    }

    /// <summary>The principal of a valid token, or null for anything else.</summary>
    public async Task<Principal?> ValidateAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength) return null;
        try
        {
            var result = await _handler.ValidateTokenAsync(token, _parameters);
            if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt) return null;
            // belt and braces: the lifetime validator above already refuses a token with no `exp` (a test proves it); this keeps that true if the library changes
            if (!jwt.TryGetPayloadValue<long>("exp", out _) || jwt.ValidTo == DateTime.MinValue) return null;
            if (!jwt.TryGetPayloadValue<string>("sub", out var sub) || !Guid.TryParseExact(sub, "D", out var userId) || userId == Guid.Empty) return null;
            return new Principal(userId, ReadPerms(jwt));
        }
        catch (Exception)
        {
            return null; // a malformed token is a refused token, whatever the library threw
        }
    }

    private static HashSet<string> ReadPerms(JsonWebToken jwt)
    {
        var perms = new HashSet<string>(StringComparer.Ordinal);
        if (jwt.TryGetPayloadValue<JsonElement>("perms", out var element) && element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name) perms.Add(name);
            }
        }
        return perms;
    }
}
