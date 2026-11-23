using System.Text.Json;
using Auth.Api.Domain;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Auth.Api.Features.Accounts.Register;

// POST /register (contracts/openapi/auth.yaml, register; docs/wp/E1.2.md).
//
// The body is read as bytes and parsed by hand, so that a bad body can never reach a framework error page that might echo it: exactly the
// two fields email and password, nothing else. The password length is checked before any hashing. A taken email is decided by the
// database's unique index on lower(email), never by "select, then insert", so two parallel registrations end with exactly one user.
// The password is never logged, echoed or put in a message: nothing below ever formats it.
public static class Register
{
    private const string UniqueViolation = "23505";

    public static IEndpointRouteBuilder MapRegister(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/register", HandleAsync).RequireRateLimiting("register").AllowPublic();
        return routes;
    }

    private static async Task<IResult> HandleAsync(HttpContext http, AuthDbContext db, HashGate gate, CancellationToken ct)
    {
        if (!CredentialBody.IsJson(http.Request.ContentType)) return Problems.Validation(http, new() { ["body"] = ["must be application/json"] });
        var parsed = await CredentialBody.ReadAsync(http, ct);
        if (parsed.Errors is not null) return Problems.Validation(http, parsed.Errors);
        var email = parsed.Email!;
        var password = PasswordPolicy.Normalize(parsed.Password!); // the same normalization at login

        var errors = new Dictionary<string, string[]>();
        var normalized = EmailRules.Normalize(email);
        if (normalized is null) errors["email"] = ["must be a valid email address of at most 254 characters"];
        if (password.Length < PasswordPolicy.MinLength) errors["password"] = [$"must have at least {PasswordPolicy.MinLength} characters"];
        else if (password.Length > PasswordHasher.MaxPasswordLength) errors["password"] = [$"must have at most {PasswordHasher.MaxPasswordLength} characters"];
        if (errors.Count > 0) return Problems.Validation(http, errors);

        string hash;
        using (var lease = await gate.EnterAsync(ct))
        {
            if (lease is null) return Problems.Busy(http); // too many hashes at once: ask the caller to retry
            hash = PasswordHasher.Hash(password);
        }
        var user = new UserRow { Id = Guid.NewGuid(), Email = normalized!, PasswordHash = hash };
        db.Users.Add(user);
        db.UserRoles.Add(new UserRoleRow { UserId = user.Id, Role = RolePermissions.Trader });
        try
        {
            await db.SaveChangesAsync(ct); // the user and its role in one transaction
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: UniqueViolation })
        {
            return Problems.Conflict(http, "urn:pptrade:problem:email-taken", "The email is already registered");
        }

        string[] roles = [RolePermissions.Trader];
        return Results.Json(
            new { userId = user.Id, email = user.Email, roles, permissions = RolePermissions.For(roles) },
            statusCode: StatusCodes.Status201Created);
    }
}
