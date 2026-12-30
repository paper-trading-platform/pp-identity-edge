using System.Globalization;
using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Features.Tokens.Login;

// POST /login (contracts/openapi/auth.yaml, login; docs/wp/E1.3.md).
//
// No user enumeration: an unknown email, a wrong password, a banned user, a password of any length and an email that is not even an address
// all end in the same 401 body, and all cost one password verification (an unknown email is verified against a dummy hash), so the time
// taken does not tell them apart either. The refresh token goes out only in the cookie, is shown once, and only its SHA-256 is stored.
// Nothing below formats a password, a token or a hash into a log or a message.
public static class Login
{
    // a valid argon2id hash of a random password nobody knows, made once at start: what an unknown email is verified against
    private static readonly string DummyHash = PasswordHasher.Hash(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)));

    public static IEndpointRouteBuilder MapLogin(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/login", HandleAsync).RequireRateLimiting("login").AllowPublic();
        return routes;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http, AuthDbContext db, HashGate gate, EmailRateLimiter perEmail, TokenIssuer issuer, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store"; // every answer of this route, not only the 200
        http.Response.Headers.Pragma = "no-cache";
        if (!CredentialBody.IsJson(http.Request.ContentType)) return Problems.Validation(http, new() { ["body"] = ["must be application/json"] });
        var parsed = await CredentialBody.ReadAsync(http, ct);
        if (parsed.Errors is not null) return Problems.Validation(http, parsed.Errors);

        var email = EmailRules.Normalize(parsed.Email!); // null: not an address, which can only be an unknown email
        if (!perEmail.TryAcquire(email ?? "invalid-address", out var wait)) // junk that is not an address shares one key, so it cannot fill the table
            return TooMany(http, wait);

        var password = PasswordPolicy.Normalize(parsed.Password!);
        var user = email is null ? null : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email.ToLower() == email, ct);

        bool verified;
        using (var lease = await gate.EnterAsync(ct))
        {
            if (lease is null) return Problems.Busy(http); // too many hashes at once; nothing about the account is revealed by this
            verified = PasswordHasher.Verify(password, user?.PasswordHash ?? DummyHash);
        }
        if (user is null || !verified || user.Status != "active")
        {
            return Problems.Unauthorized(http, "urn:pptrade:problem:invalid-credentials", "The email or password is wrong");
        }

        var roles = await db.UserRoles.AsNoTracking().Where(r => r.UserId == user.Id).Select(r => r.Role).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var accessToken = issuer.CreateAccessToken(user.Id, roles); // built first: nothing is stored or sent if it cannot be
        var (refreshValue, refreshHash) = TokenIssuer.NewRefreshToken();

        // The status is read again, with a share lock, in the transaction that stores the token: a ban that lands between the first read and
        // here is seen, and one that lands after waits for this transaction and then revokes the token (E17.2).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await UserLocks.ReadStatusForShareAsync(db, user.Id, ct) != "active")
        {
            return Problems.Unauthorized(http, "urn:pptrade:problem:invalid-credentials", "The email or password is wrong");
        }
        db.RefreshTokens.Add(new RefreshTokenRow
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = refreshHash,
            FamilyId = Guid.NewGuid(), // one family per login: all the tokens a refresh chain makes (E1.5)
            IssuedAt = now,
            ExpiresAt = now + TokenIssuer.RefreshLifetime,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        RefreshCookie.Set(http.Response, refreshValue); // last: only after the row is stored
        var permissions = RolePermissions.For(roles);
        return Results.Json(new
        {
            accessToken,
            tokenType = "Bearer",
            expiresIn = (int)TokenIssuer.AccessLifetime.TotalSeconds,
            userId = user.Id,
            roles = roles.Order(StringComparer.Ordinal).ToArray(),
            permissions,
        });
    }

    private static IResult TooMany(HttpContext http, TimeSpan wait)
    {
        http.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Results.Problem(type: "urn:pptrade:problem:too-many-requests", title: "Too many requests", statusCode: StatusCodes.Status429TooManyRequests, instance: http.Request.Path);
    }
}
