using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Auth.Api.Infrastructure;

/// <summary>
/// The RS256 signing key (AUTH_JWT_PRIVATE_KEY_PEM, an RSA private key of at least 2048 bits) and what is published about it. The key id
/// is the RFC 7638 SHA-256 thumbprint of the public key, so the same key always has the same kid and a rotated key a new one.
/// The private key never leaves this object: it is not in a log, a response or an exception message.
/// </summary>
public sealed class JwtKeys
{
    public const int MinKeyBits = 2048;

    private JwtKeys(RSA rsa, string kid)
    {
        SigningKey = new RsaSecurityKey(rsa) { KeyId = kid };
        Kid = kid;
        var p = rsa.ExportParameters(false);
        PublicN = Base64UrlEncoder.Encode(p.Modulus);
        PublicE = Base64UrlEncoder.Encode(p.Exponent);
    }

    public RsaSecurityKey SigningKey { get; }

    public string Kid { get; }

    /// <summary>The public modulus, base64url (a JWK `n`).</summary>
    public string PublicN { get; }

    /// <summary>The public exponent, base64url (a JWK `e`).</summary>
    public string PublicE { get; }

    /// <summary>Loads the key, or says why it cannot (the reason never contains the key or any part of it).</summary>
    public static JwtKeys? TryLoad(string? pem, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pem))
        {
            error = "AUTH_JWT_PRIVATE_KEY_PEM is not set (an RSA private key in PEM form; `Auth.Api genkey` makes one)";
            return null;
        }
        RSA? rsa = null;
        try
        {
            rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            if (rsa.KeySize < MinKeyBits)
            {
                rsa.Dispose();
                error = $"AUTH_JWT_PRIVATE_KEY_PEM is an RSA key of {MinKeyBits - 1} bits or fewer; at least {MinKeyBits} are required";
                return null;
            }
            // a private key must be present: a public-only PEM would load above and then fail at the first signature
            _ = rsa.ExportParameters(true);
            return new JwtKeys(rsa, Thumbprint(rsa));
        }
        catch (Exception)
        {
            // whatever went wrong, the reason is this fixed sentence: the exception text could quote the input
            rsa?.Dispose();
            error = "AUTH_JWT_PRIVATE_KEY_PEM is not a usable RSA private key in PEM form";
            return null;
        }
    }

    /// <summary>A new 2048-bit key as PKCS#8 PEM, for `Auth.Api genkey`.</summary>
    public static string Generate()
    {
        using var rsa = RSA.Create(MinKeyBits);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    // RFC 7638: SHA-256 of {"e":...,"kty":"RSA","n":...} with the members in this order and no spaces
    private static string Thumbprint(RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        var json = $"{{\"e\":\"{Base64UrlEncoder.Encode(p.Exponent)}\",\"kty\":\"RSA\",\"n\":\"{Base64UrlEncoder.Encode(p.Modulus)}\"}}";
        return Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }
}
