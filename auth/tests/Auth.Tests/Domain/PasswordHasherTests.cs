using Auth.Api.Domain;

namespace Auth.Tests.Domain;

public class PasswordHasherTests
{
    // Test passwords are made at run time, never committed.
    private static string RandomPassword() => "pw-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));

    [Fact]
    public void Hash_IsAnArgon2idPhcString_AndVerifies()
    {
        var pw = RandomPassword();
        var hash = PasswordHasher.Hash(pw);
        Assert.StartsWith("$argon2id$v=19$m=", hash);
        Assert.DoesNotContain(pw, hash);
        Assert.True(PasswordHasher.Verify(pw, hash));
    }

    [Fact]
    public void WrongPassword_DoesNotVerify()
    {
        var hash = PasswordHasher.Hash(RandomPassword());
        Assert.False(PasswordHasher.Verify(RandomPassword(), hash));
        Assert.False(PasswordHasher.Verify("", hash));
    }

    [Fact]
    public void SameStep_TwoHashesDiffer_BecauseOfTheSalt()
    {
        var pw = RandomPassword();
        Assert.NotEqual(PasswordHasher.Hash(pw), PasswordHasher.Hash(pw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a hash")]
    [InlineData("$argon2id$v=19$m=19456,t=2,p=1$AAAA")]
    [InlineData("$argon2i$v=19$m=19456,t=2,p=1$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("$argon2id$v=19$m=99999999,t=2,p=1$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // would exhaust memory
    public void Garbage_IsNotAMatch_AndNeverThrows(string encoded) =>
        Assert.False(PasswordHasher.Verify("anything", encoded));

    [Fact]
    public void TooLongPassword_IsRefused_AndNeverVerifies()
    {
        var hash = PasswordHasher.Hash(RandomPassword());
        var tooLong = new string('x', PasswordHasher.MaxPasswordLength + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => PasswordHasher.Hash(tooLong));
        Assert.False(PasswordHasher.Verify(tooLong, hash));
        Assert.True(PasswordHasher.Verify(new string('x', PasswordHasher.MaxPasswordLength), PasswordHasher.Hash(new string('x', PasswordHasher.MaxPasswordLength))));
    }

    [Fact]
    public void Unicode_PasswordsRoundTrip_AndDifferentOnesDoNotMatch()
    {
        var hash = PasswordHasher.Hash("pässwörd-\u65e5\u672c\u8a9e-\U0001F512");
        Assert.True(PasswordHasher.Verify("pässwörd-\u65e5\u672c\u8a9e-\U0001F512", hash));
        Assert.False(PasswordHasher.Verify("passwörd-\u65e5\u672c\u8a9e-\U0001F512", hash));
    }

    [Fact]
    public void ParametersAboveTheLimitsAreRefusedWithoutDoingTheWork()
    {
        // valid shape, but asks for more than twice what Hash produces: a non-match, immediately
        const string salt = "c2FsdHNhbHRzYWx0c2FsdA";
        const string hash = "aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g";
        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(PasswordHasher.Verify("anything", $"$argon2id$v=19$m=65536,t=10,p=8${salt}${hash}"));
        Assert.False(PasswordHasher.Verify("anything", $"$argon2id$v=19$m=19456,t=5,p=1${salt}${hash}"));
        Assert.True(started.ElapsedMilliseconds < 200, "limits must be checked before hashing");
    }

    [Theory]
    [InlineData("c2FsdHNhbHRzYWx0c2F sdA")] // whitespace inside
    [InlineData("c2FsdHNhbHRzYWx0c2FsdA==")] // padded: not PHC form
    [InlineData("c2FsdHNhbHRzYWx0c2Fsd-")] // not the base64 alphabet
    public void LooseBase64_IsNotAMatch(string salt) =>
        Assert.False(PasswordHasher.Verify("anything", $"$argon2id$v=19$m=19456,t=2,p=1${salt}$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g"));

    [Fact]
    public void EmptyPassword_IsRefusedWhenHashing() =>
        Assert.Throws<ArgumentException>(() => PasswordHasher.Hash(""));
}
