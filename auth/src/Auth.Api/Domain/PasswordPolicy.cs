using System.Text;

namespace Auth.Api.Domain;

/// <summary>Rules for a password as typed. The same normalization is applied at register and at login (E1.3), so one password typed on two platforms is one password.</summary>
public static class PasswordPolicy
{
    public const int MinLength = 10;

    /// <summary>Unicode NFC: "e" plus a combining accent and the single character "é" are the same password. Not NFKC, which would also merge look-alikes the user may have chosen on purpose.</summary>
    public static string Normalize(string password) => password.Normalize(NormalizationForm.FormC);
}
