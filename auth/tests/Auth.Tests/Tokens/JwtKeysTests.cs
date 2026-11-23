using System.Security.Cryptography;
using Auth.Api.Infrastructure;
using Microsoft.IdentityModel.Tokens;

namespace Auth.Tests.Tokens;

// The signing key is validated when the service starts (docs/wp/E1.3.md): a bad key stops it, and the reason never holds the key.
public class JwtKeysTests
{
    [Fact]
    public void A_good_key_loads_and_its_kid_is_the_rfc7638_thumbprint_of_the_public_key()
    {
        var keys = JwtKeys.TryLoad(TestKeys.PrivatePem, out var error);
        Assert.NotNull(keys);
        Assert.Null(error);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(TestKeys.PrivatePem);
        var p = rsa.ExportParameters(false);
        var json = "{\"e\":\"" + Base64UrlEncoder.Encode(p.Exponent) + "\",\"kty\":\"RSA\",\"n\":\"" + Base64UrlEncoder.Encode(p.Modulus) + "\"}";
        Assert.Equal(Base64UrlEncoder.Encode(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json))), keys.Kid);
        Assert.Equal(keys.Kid, keys.SigningKey.KeyId);
        Assert.Equal("AQAB", keys.PublicE);
        Assert.Equal(JwtKeys.TryLoad(TestKeys.PrivatePem, out _)!.Kid, keys.Kid); // the same key, the same kid
    }

    [Fact]
    public void A_generated_key_is_loadable_and_has_2048_bits()
    {
        var pem = JwtKeys.Generate();
        var keys = JwtKeys.TryLoad(pem, out _);
        Assert.NotNull(keys);
        Assert.True(keys.SigningKey.KeySize >= 2048);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a pem")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----")] // secret-scan: allow (four letters between two armor lines, not a key)
    public void A_missing_or_broken_key_is_refused_with_a_reason_that_names_the_variable(string? pem)
    {
        Assert.Null(JwtKeys.TryLoad(pem, out var error));
        Assert.Contains("AUTH_JWT_PRIVATE_KEY_PEM", error);
        if (!string.IsNullOrWhiteSpace(pem)) Assert.DoesNotContain(pem.Trim(), error);
    }

    [Fact]
    public void A_1024_bit_key_is_refused()
    {
        using var small = RSA.Create(1024);
        var pem = small.ExportPkcs8PrivateKeyPem();
        Assert.Null(JwtKeys.TryLoad(pem, out var error));
        Assert.Contains("2048", error);
        Assert.DoesNotContain(pem.Split('\n')[1], error);
    }

    [Fact]
    public void A_public_key_only_is_refused_and_so_is_an_ec_key()
    {
        Assert.Null(JwtKeys.TryLoad(RSA.Create(2048).ExportSubjectPublicKeyInfoPem(), out _));
        Assert.Null(JwtKeys.TryLoad(ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem(), out _));
    }
}
