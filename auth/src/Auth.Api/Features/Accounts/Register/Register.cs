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
    private const int MaxBodyBytes = 16 * 1024; // room for a 5,000-character password in a 400, nothing more
    private const int MaxEmailLength = 254;
    private const string UniqueViolation = "23505";

    public static IEndpointRouteBuilder MapRegister(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/register", HandleAsync).RequireRateLimiting("register");
        return routes;
    }

    private static async Task<IResult> HandleAsync(HttpContext http, AuthDbContext db, HashGate gate, CancellationToken ct)
    {
        if (!IsJson(http.Request.ContentType)) return Problems.Validation(http, new() { ["body"] = ["must be application/json"] });
        var parsed = await ReadBodyAsync(http, ct);
        if (parsed.Errors is not null) return Problems.Validation(http, parsed.Errors);
        var email = parsed.Email!;
        var password = PasswordPolicy.Normalize(parsed.Password!); // the same normalization at login

        var errors = new Dictionary<string, string[]>();
        var normalized = NormalizeEmail(email);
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

    private sealed record Parsed(string? Email, string? Password, Dictionary<string, string[]>? Errors);

    private static async Task<Parsed> ReadBodyAsync(HttpContext http, CancellationToken ct)
    {
        Dictionary<string, string[]> Bad(string message) => new() { ["body"] = [message] };

        var buffer = new byte[MaxBodyBytes + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await http.Request.Body.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) break;
            read += n;
        }
        if (read > MaxBodyBytes) return new Parsed(null, null, Bad("is too large"));

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(buffer.AsMemory(0, read));
        }
        catch (JsonException)
        {
            return new Parsed(null, null, Bad("must be a JSON object with an email and a password"));
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new Parsed(null, null, Bad("must be a JSON object with an email and a password"));
            string? email = null, password = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (!seen.Add(property.Name)) return new Parsed(null, null, Bad("must not repeat a field")); // the last of two "email" keys must never win silently
                    switch (property.Name)
                    {
                        case "email" when property.Value.ValueKind == JsonValueKind.String:
                            email = property.Value.GetString();
                            break;
                        case "password" when property.Value.ValueKind == JsonValueKind.String:
                            password = property.Value.GetString();
                            break;
                        case "email" or "password":
                            return new Parsed(null, null, new Dictionary<string, string[]> { [property.Name] = ["must be a string"] });
                        default:
                            return new Parsed(null, null, Bad("must contain only an email and a password"));
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // a string that is not valid Unicode (a lone surrogate escape): the reader refuses to hand it over
                return new Parsed(null, null, Bad("must be valid text"));
            }
            if (email is null || password is null)
            {
                var missing = new Dictionary<string, string[]>();
                if (email is null) missing["email"] = ["is required"];
                if (password is null) missing["password"] = ["is required"];
                return new Parsed(null, null, missing);
            }
            return new Parsed(email, password, null);
        }
    }

    private static bool IsJson(string? contentType) =>
        contentType is not null && contentType.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The email as it is stored: padding spaces removed and lower-cased. Only plain spaces count as padding, so "a@x.io\n" stays
    /// invalid instead of becoming a second spelling of an existing account. Null when it is not an acceptable address.
    /// </summary>
    internal static string? NormalizeEmail(string raw)
    {
        var email = raw.Trim(' ');
        if (email.Length is < 3 or > MaxEmailLength) return null;
        // plain printable ASCII only: look-alike (Cyrillic, fullwidth), invisible (zero width, bidi) and locale-dependent characters
        // (the dotted capital I, which .NET and PostgreSQL lower-case differently) would make a second spelling of one address
        if (email.Any(c => c is < '\u0021' or > '\u007E')) return null;
        var at = email.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at == email.Length - 1 || email.IndexOf('@', at + 1) >= 0) return null;
        return email.ToLowerInvariant();
    }
}
