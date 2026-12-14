using System.Security.Cryptography;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// ECDSA P-256 signing for the push model: home signs every push with a private key that never
/// leaves home, and the site holds only the public key and verifies. The site therefore holds no
/// secret - a stolen site database cannot forge a push, and a forged push cannot be written by
/// anyone without the private key.
///
/// This is the deliberate replacement for the HMAC in <see cref="SnapshotSigner"/> for anything
/// that crosses the wire. The HMAC stays for local use (it is still what the eye-button answers
/// are signed with), but the site-facing channel is ECDSA only.
///
/// Keys are stored as PEM ("-----BEGIN/END ... KEY-----"), the format .NET's own loaders read, so
/// the service can hand them to ECDsa without a conversion step. The private key lives in the
/// service database as a write-only secret; the public key is what the site is given.
/// </summary>
public static class PushSigner
{
    /// <summary>Generates a new P-256 key pair. The private key PEM never leaves home.</summary>
    public static (string PrivateKeyPem, string PublicKeyPem) GenerateKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (ecdsa.ExportECPrivateKeyPem(), ecdsa.ExportSubjectPublicKeyInfoPem());
    }

    /// <summary>Signs <paramref name="payload"/> with the private key PEM. Base64 DER, the
    /// format the wire carries. Throws on a malformed key - that is a configuration error, not
    /// bad data from the network.</summary>
    public static byte[] Sign(string privateKeyPem, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(privateKeyPem);
        ArgumentNullException.ThrowIfNull(payload);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem.AsSpan());
        return ecdsa.SignData(payload, HashAlgorithmName.SHA256);
    }

    /// <summary>Verifies a signature against the public key PEM. False for a wrong, malformed or
    /// empty key or signature - never throws: the caller is verifying something that arrived from
    /// elsewhere, and bad data is refused, not crashed on.</summary>
    public static bool Verify(string? publicKeyPem, byte[]? payload, byte[]? signature)
    {
        if (string.IsNullOrWhiteSpace(publicKeyPem)) return false;
        if (payload is null || payload.Length == 0) return false;
        if (signature is null || signature.Length == 0) return false;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem.AsSpan());
            return ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Same check, taking the signature as the base64 string the wire carries.</summary>
    public static bool Verify(string? publicKeyPem, byte[]? payload, string? signatureBase64)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64)) return false;
        try
        {
            var signature = Convert.FromBase64String(signatureBase64);
            return Verify(publicKeyPem, payload, signature);
        }
        catch (FormatException) { return false; }
    }

}