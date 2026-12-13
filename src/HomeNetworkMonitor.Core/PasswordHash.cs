using System.Security.Cryptography;
using System.Text;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// The admin password, stored as a salted PBKDF2-SHA256 hash:
/// <c>pbkdf2-sha256$iterations$salt$hash</c> (salt and hash in base64).
///
/// Lives in Core so the service and any future tool hash the same way, and so the test project can
/// produce a hash without referencing the web assembly.
/// </summary>
public static class PasswordHash
{
    private const string Scheme = "pbkdf2-sha256";
    private const int Iterations = 600_000;

    /// <summary>The least iterations <see cref="Verify"/> will accept, so a stored hash cannot be
    /// downgraded to something cheap to brute-force.</summary>
    public const int MinimumIterations = 100_000;

    /// <summary>The shortest password accepted when hashing. Set by the caller, not here: this only
    /// records what was asked for.</summary>
    public const int MinimumLength = 12;

    public static string Hash(string password, int iterations = Iterations)
    {
        if (iterations < MinimumIterations)
            throw new ArgumentOutOfRangeException(nameof(iterations), $"Use at least {MinimumIterations} iterations.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
        return $"{Scheme}${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>Constant-time verification. False for an empty password, a malformed or downgraded hash.</summary>
    public static bool Verify(string? password, string? stored)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(stored)) return false;
        var parts = stored.Trim().Split('$');
        if (parts.Length != 4 || parts[0] != Scheme ||
            !int.TryParse(parts[1], out var iterations) || iterations < MinimumIterations) return false;
        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException) { return false; }
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>Constant-time comparison of two user names, case- and whitespace-insensitive.</summary>
    public static bool UserNameMatches(string? given, string? expected) =>
        given is not null && expected is not null &&
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(given.Trim().ToLowerInvariant())),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected.Trim().ToLowerInvariant())));
}