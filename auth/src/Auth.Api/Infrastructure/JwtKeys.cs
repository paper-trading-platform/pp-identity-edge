using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Auth.Api.Infrastructure;

/// <summary>A public key as published in the key set (a JWK of kind RSA, signing, RS256).</summary>
public sealed record PublicJwk(string Kid, string N, string E);

/// <summary>
/// The RS256 signing key (AUTH_JWT_PRIVATE_KEY_PEM, an RSA private key of at least 2048 bits) and what is published about it, plus the
/// optional previous public key (AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM) that keeps tokens signed before a rotation valid until they expire.
/// The key id is the RFC 7638 SHA-256 thumbprint of the public key, so the same key always has the same kid and a rotated key a new one.
/// The private key never leaves this object: it is not in a log, a response or an exception message.
/// </summary>
public sealed class JwtKeys
{
    public const int MinKeyBits = 2048;

    private JwtKeys(RSA rsa, string kid, RSA? previous, string? previousKid)
    {
        SigningKey = new RsaSecurityKey(rsa) { KeyId = kid };
        Kid = kid;
        var p = rsa.ExportParameters(false);
        PublicN = Base64UrlEncoder.Encode(p.Modulus);
        PublicE = Base64UrlEncoder.Encode(p.Exponent);
        var published = new List<PublicJwk> { new(kid, PublicN, PublicE) };
        var verification = new List<SecurityKey> { new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = kid } };
        if (previous is not null)
        {
            var pp = previous.ExportParameters(false);
            published.Add(new PublicJwk(previousKid!, Base64UrlEncoder.Encode(pp.Modulus), Base64UrlEncoder.Encode(pp.Exponent)));
            verification.Add(new RsaSecurityKey(pp) { KeyId = previousKid });
        }
        Published = published;
        VerificationKeys = verification;
    }

    public RsaSecurityKey SigningKey { get; }

    public string Kid { get; }

    /// <summary>The public modulus, base64url (a JWK `n`).</summary>
    public string PublicN { get; }

    /// <summary>The public exponent, base64url (a JWK `e`).</summary>
    public string PublicE { get; }

    /// <summary>What the key set publishes: the current public key, then the previous one when configured. Never private material.</summary>
    public IReadOnlyList<PublicJwk> Published { get; }

    /// <summary>The only keys a token may be verified with (public halves of the current and the previous key).</summary>
    public IReadOnlyList<SecurityKey> VerificationKeys { get; }

    public static JwtKeys? TryLoad(string? pem, out string? error) => TryLoad(pem, null, out error);

    /// <summary>Loads the keys, or says why it cannot (the reason names the variable and never contains the key or any part of it).</summary>
    public static JwtKeys? TryLoad(string? pem, string? previousPublicPem, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pem))
        {
            error = "AUTH_JWT_PRIVATE_KEY_PEM is not set (an RSA private key in PEM form; `Auth.Api genkey` makes one)";
            return null;
        }
        RSA? rsa = null;
        RSA? previous = null;
        try
        {
            rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            if (rsa.KeySize < MinKeyBits)
            {
                error = $"AUTH_JWT_PRIVATE_KEY_PEM is an RSA key of {MinKeyBits - 1} bits or fewer; at least {MinKeyBits} are required";
                rsa.Dispose();
                return null;
            }
            // a private key must be present: a public-only PEM would load above and then fail at the first signature
            _ = rsa.ExportParameters(true);
        }
        catch (Exception)
        {
            // whatever went wrong, the reason is this fixed sentence: the exception text could quote the input
            rsa?.Dispose();
            error = "AUTH_JWT_PRIVATE_KEY_PEM is not a usable RSA private key in PEM form";
            return null;
        }

        string? previousKid = null;
        if (!string.IsNullOrWhiteSpace(previousPublicPem))
        {
            try
            {
                previous = RSA.Create();
                previous.ImportFromPem(previousPublicPem);
                var tooSmall = previous.KeySize < MinKeyBits;
                var hasPrivate = HasPrivatePart(previous);
                if (tooSmall || hasPrivate)
                {
                    previous.Dispose();
                    rsa.Dispose();
                    error = hasPrivate
                        ? "AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM must be a public key, not a private one"
                        : $"AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM is an RSA key of {MinKeyBits - 1} bits or fewer; at least {MinKeyBits} are required";
                    return null;
                }
                previousKid = Thumbprint(previous);
            }
            catch (Exception)
            {
                previous?.Dispose();
                rsa.Dispose();
                error = "AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM is not a usable RSA public key in PEM form";
                return null;
            }
        }
        var current = Thumbprint(rsa);
        if (previousKid == current)
        {
            previous?.Dispose();
            previous = null; // the same key twice adds nothing
        }
        return new JwtKeys(rsa, current, previous, previousKid);
    }

    /// <summary>A new 2048-bit key as PKCS#8 PEM, for `Auth.Api genkey`.</summary>
    public static string Generate()
    {
        using var rsa = RSA.Create(MinKeyBits);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    private static bool HasPrivatePart(RSA rsa)
    {
        try
        {
            _ = rsa.ExportParameters(true);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    // RFC 7638: SHA-256 of {"e":...,"kty":"RSA","n":...} with the members in this order and no spaces
    private static string Thumbprint(RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        var json = $"{{\"e\":\"{Base64UrlEncoder.Encode(p.Exponent)}\",\"kty\":\"RSA\",\"n\":\"{Base64UrlEncoder.Encode(p.Modulus)}\"}}";
        return Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }
}
