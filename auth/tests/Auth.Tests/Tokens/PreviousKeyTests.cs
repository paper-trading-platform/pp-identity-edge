using System.Security.Cryptography;
using Auth.Api.Infrastructure;

namespace Auth.Tests.Tokens;

// AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM is checked like the signing key: a bad value stops the service and the reason never contains the key.
public class PreviousKeyTests
{
    [Fact]
    public void A_public_key_is_published_after_the_current_one_with_its_own_thumbprint()
    {
        using var previous = RSA.Create(2048);
        var keys = JwtKeys.TryLoad(TestKeys.PrivatePem, previous.ExportSubjectPublicKeyInfoPem(), out var error);
        Assert.NotNull(keys);
        Assert.Null(error);
        Assert.Equal(2, keys.Published.Count);
        Assert.Equal(keys.Kid, keys.Published[0].Kid);
        Assert.NotEqual(keys.Kid, keys.Published[1].Kid);
        Assert.Equal(2, keys.VerificationKeys.Count);
    }

    [Fact]
    public void The_same_key_as_previous_is_published_once()
    {
        var keys = JwtKeys.TryLoad(TestKeys.PrivatePem, TestKeys.Rsa.ExportSubjectPublicKeyInfoPem(), out _);
        Assert.Single(keys!.Published);
    }

    [Fact]
    public void A_private_key_a_short_key_or_junk_is_refused_and_the_message_never_quotes_the_input()
    {
        using var privateKey = RSA.Create(2048);
        using var small = RSA.Create(1024);
        var cases = new[]
        {
            privateKey.ExportPkcs8PrivateKeyPem(),
            small.ExportSubjectPublicKeyInfoPem(),
            "-----BEGIN PUBLIC KEY-----\nQUJDREVGRw==\n-----END PUBLIC KEY-----",
            "not a pem at all, supersecretmarker",
        };
        foreach (var pem in cases)
        {
            Assert.Null(JwtKeys.TryLoad(TestKeys.PrivatePem, pem, out var error));
            Assert.Contains("AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM", error);
            Assert.DoesNotContain("supersecretmarker", error);
            Assert.DoesNotContain("QUJDREVGRw", error);
            foreach (var line in pem.Split('\n').Where(l => l.Length > 20 && !l.StartsWith("-----", StringComparison.Ordinal))) Assert.DoesNotContain(line, error);
        }
    }

    [Fact]
    public void An_empty_previous_key_means_there_is_none()
    {
        Assert.Single(JwtKeys.TryLoad(TestKeys.PrivatePem, "  ", out _)!.Published);
        Assert.Single(JwtKeys.TryLoad(TestKeys.PrivatePem, null, out _)!.Published);
    }
}
