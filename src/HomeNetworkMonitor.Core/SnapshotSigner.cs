using System.Security.Cryptography;
using System.Text;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// Signs a snapshot so the website can prove it came from a collector holding the shared key.
///
/// HMAC-SHA256 over the snapshot's exact JSON bytes, with the key held as raw bytes. The website
/// keeps the key itself (it must be able to verify), so this is authentication of origin, not
/// secrecy from the site.
///
/// The signature travels beside the payload, not inside it: <see cref="SignedSnapshot"/> is what
/// goes over the wire.
/// </summary>
public static class SnapshotSigner
{
    /// <summary>A new random signing key (256 bits, URL-safe base64) for the collector's SNAPSHOT_KEY.</summary>
    public static string NewKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Uppercase hex SHA-256 of a key - the form a config file may store instead of the key.</summary>
    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static byte[] Sign(byte[] key, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(payload);
        if (key.Length == 0) throw new ArgumentException("The signing key is empty.", nameof(key));
        return HMACSHA256.HashData(key, payload);
    }

    /// <summary>
    /// Decodes a base64 string that arrived from somewhere else. Returns false instead of throwing:
    /// a malformed key or signature is bad data to refuse, not a bug to crash on.
    /// </summary>
    private static bool TryFromBase64(string? value, out byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(value)) { bytes = []; return false; }
        try { bytes = Convert.FromBase64String(value); return bytes.Length > 0; }
        catch (FormatException) { bytes = []; return false; }
    }

    /// <summary>
    /// The raw-key check. A null or empty key, payload or signature is refused, not thrown - the
    /// caller is usually verifying something that arrived from elsewhere.
    /// </summary>
    public static bool Verify(byte[]? key, byte[]? payload, byte[]? signature)
    {
        if (key is null || key.Length == 0) return false;
        if (payload is null || payload.Length == 0) return false;
        if (signature is null || signature.Length == 0) return false;
        return CryptographicOperations.FixedTimeEquals(Sign(key, payload), signature);
    }

    /// <summary>
    /// Same check, taking the signature as the base64 string the database holds - the shape a stored
    /// snapshot has, with the key already decoded.
    /// </summary>
    public static bool Verify(byte[]? key, byte[]? payload, string? signatureBase64)
    {
        if (!TryFromBase64(signatureBase64, out var signature)) return false;
        return Verify(key, payload, signature);
    }

    /// <summary>
    /// Same check, taking both as the strings a config file holds: the key URL-safe base64, the
    /// signature plain base64.
    /// </summary>
    public static bool Verify(string? key, byte[]? payload, string? signatureBase64)
    {
        if (!TryFromBase64(key, out var keyBytes)) return false;
        if (!TryFromBase64(signatureBase64, out var signature)) return false;
        return Verify(keyBytes, payload, signature);
    }
}

/// <summary>A snapshot plus the signature and key id a reader needs to check it.</summary>
public sealed record SignedSnapshot
{
    public required Snapshot Snapshot { get; init; }

    /// <summary>Base64 HMAC-SHA256 over <see cref="Snapshot"/>.ToJson().</summary>
    public required string Signature { get; init; }

    /// <summary>The contract version, repeated outside the payload so a reader can pick a parser.</summary>
    public int Version => Snapshot.Version;

    public static SignedSnapshot Create(Snapshot snapshot, byte[] key) =>
        new() { Snapshot = snapshot, Signature = Convert.ToBase64String(SnapshotSigner.Sign(key, snapshot.ToJson())) };

    /// <summary>Verifies the signature against the key. False for a wrong or malformed signature,
    /// never throws. Does not check that the payload parses.</summary>
    public bool Verify(byte[] key) =>
        // The signature is checked against the payload exactly as it was signed - re-serialising the
        // record here would hide a mismatch between what was signed and what is being served.
        SnapshotSigner.Verify(key, Snapshot.ToJson(), Signature);
}