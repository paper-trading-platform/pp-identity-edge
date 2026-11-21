using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Auth.Api.Domain;

/// <summary>
/// argon2id password hashing, stored as a PHC string: `$argon2id$v=19$m=19456,t=2,p=1$salt$hash` (unpadded base64).
/// The parameters are the OWASP minimum for argon2id (19 MiB, 2 passes, 1 lane). The parameters of a stored hash are
/// read back when verifying, so they can be raised later, but only within the limits below: a hash that asks for
/// gigabytes is not a hash this service made, and verifying it must not be a way to exhaust memory.
/// </summary>
public static class PasswordHasher
{
    private const int MemoryKiB = 19_456;
    private const int Iterations = 2;
    private const int Lanes = 1;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private const int MaxMemoryKiB = 65_536;
    private const int MaxIterations = 10;
    private const int MaxLanes = 8;

    public static string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Compute(password, salt, MemoryKiB, Iterations, Lanes, HashBytes);
        return string.Create(CultureInfo.InvariantCulture,
            $"$argon2id$v=19$m={MemoryKiB},t={Iterations},p={Lanes}${Convert.ToBase64String(salt).TrimEnd('=')}${Convert.ToBase64String(hash).TrimEnd('=')}");
    }

    /// <summary>True if the password matches. Anything that is not a hash made by this class is simply a non-match.</summary>
    public static bool Verify(string password, string encoded)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(encoded))
        {
            return false;
        }
        try
        {
            var parts = encoded.Split('$');
            // "", "argon2id", "v=19", "m=..,t=..,p=..", salt, hash
            if (parts.Length != 6 || parts[0] != "" || parts[1] != "argon2id" || parts[2] != "v=19")
            {
                return false;
            }
            var settings = parts[3].Split(',');
            if (settings.Length != 3 || !settings[0].StartsWith("m=") || !settings[1].StartsWith("t=") || !settings[2].StartsWith("p="))
            {
                return false;
            }
            if (!int.TryParse(settings[0][2..], NumberStyles.None, CultureInfo.InvariantCulture, out var m)
                || !int.TryParse(settings[1][2..], NumberStyles.None, CultureInfo.InvariantCulture, out var t)
                || !int.TryParse(settings[2][2..], NumberStyles.None, CultureInfo.InvariantCulture, out var p)
                || m is < 8 or > MaxMemoryKiB || t is < 1 or > MaxIterations || p is < 1 or > MaxLanes)
            {
                return false;
            }
            var salt = FromBase64(parts[4]);
            var expected = FromBase64(parts[5]);
            if (salt is null || expected is null || salt.Length is < 8 or > 64 || expected.Length is < 16 or > 64)
            {
                return false;
            }
            var actual = Compute(password, salt, m, t, p, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected); // never `==`: it leaks where the bytes differ
        }
        catch (Exception e) when (e is FormatException or ArgumentException or OverflowException or CryptographicException)
        {
            return false;
        }
    }

    private static byte[] Compute(string password, byte[] salt, int memoryKiB, int iterations, int lanes, int length)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = memoryKiB,
            Iterations = iterations,
            DegreeOfParallelism = lanes,
        };
        return argon.GetBytes(length);
    }

    private static byte[]? FromBase64(string unpadded)
    {
        var padded = (unpadded.Length % 4) switch { 2 => unpadded + "==", 3 => unpadded + "=", 0 => unpadded, _ => null };
        return padded is not null && Convert.TryFromBase64String(padded, new byte[padded.Length], out _) ? Convert.FromBase64String(padded) : null;
    }
}
