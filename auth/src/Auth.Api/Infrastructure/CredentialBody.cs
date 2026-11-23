using System.Text.Json;

namespace Auth.Api.Infrastructure;

/// <summary>
/// Reads the body of register and login: exactly the two string fields email and password, nothing else. Parsed by hand from bytes so that a bad
/// body can never reach a framework error page that might echo it; no field repeated; text that is not valid Unicode is a 400, not a 500.
/// Nothing here ever formats the password.
/// </summary>
public static class CredentialBody
{
    private const int MaxBodyBytes = 16 * 1024; // room for a 5,000-character password in a 400, nothing more

    public sealed record Parsed(string? Email, string? Password, Dictionary<string, string[]>? Errors);

    public static async Task<Parsed> ReadAsync(HttpContext http, CancellationToken ct)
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

    public static bool IsJson(string? contentType) =>
        contentType is not null && contentType.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase);
}
