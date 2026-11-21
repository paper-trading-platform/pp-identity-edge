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
    public void EmptyPassword_IsRefusedWhenHashing() =>
        Assert.Throws<ArgumentException>(() => PasswordHasher.Hash(""));
}
