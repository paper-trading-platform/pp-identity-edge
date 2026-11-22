namespace Auth.Api.Domain;

/// <summary>The one rule for an email address, used by register and login so that both spell an address the same way.</summary>
public static class EmailRules
{
    private const int MaxEmailLength = 254;

    /// <summary>
    /// The email as it is stored: padding spaces removed and lower-cased. Only plain spaces count as padding, so "a@x.io\n" stays
    /// invalid instead of becoming a second spelling of an existing account. Null when it is not an acceptable address.
    /// </summary>
    public static string? Normalize(string raw)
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
