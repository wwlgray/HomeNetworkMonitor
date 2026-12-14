using System.Security.Cryptography;
using System.Text;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The eye button's device key. The website's snapshot and rollup device rows carry names
/// only, so the page has nothing safe to send when an administrator clicks the eye - and
/// sending the MAC itself would put it on the wire a second time. This is the fix: an
/// opaque, per-install key.
///
/// device_key = the first 16 hex characters of HMAC-SHA256(secret, canonical MAC). The
/// secret is 32 random bytes, generated once per install and stored in the service's
/// settings database as a secret. It is never pushed, never logged, and never shown by the
/// settings page (it is not a definition there at all - the page has no business knowing it
/// exists). A plain hash of a MAC would be brute-forceable: a MAC is 48 bits of public
/// structure, so anybody could hash all of them and work backwards. The key makes the MAC
/// unrecoverable without the secret, and the key itself gives nothing away: it changes when
/// the install changes, and it identifies nothing outside this install.
/// </summary>
public static class DeviceKeys
{
    /// <summary>The settings key the per-install secret lives under.</summary>
    public const string SecretKey = "device_key_secret";

    /// <summary>The key's length in hex characters: 8 bytes of HMAC, 16 hex digits.</summary>
    public const int KeyLength = 16;

    /// <summary>
    /// The per-install secret, generating and storing it on first call. Throws if the stored
    /// value is not the right length - that is a configuration error, not something to paper
    /// over by silently rotating the secret (rotating would change every device's key and
    /// orphan the site's address rows).
    /// </summary>
    public static byte[] EnsureSecret(Database.Store store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var stored = store.GetSetting(SecretKey);
        if (!string.IsNullOrWhiteSpace(stored))
        {
            var bytes = Convert.FromHexString(stored);
            if (bytes.Length != 32)
                throw new InvalidOperationException(
                    $"{SecretKey} is not 32 bytes: refusing to rotate a secret that is in use.");
            return bytes;
        }

        var secret = RandomNumberGenerator.GetBytes(32);
        store.SetSetting(SecretKey, Convert.ToHexString(secret), isSecret: true);
        return secret;
    }

    /// <summary>
    /// The device key for one canonical MAC (upper-case hex, no separators - what
    /// <see cref="HomeNetworkMonitor.Ingest.DeviceInventory.NormalizeMac"/> produces). The
    /// canonical form is what makes the key stable: a MAC written with colons, dashes or lower
    /// case normalises to the same bytes, so the same device always gets the same key.
    /// </summary>
    public static string For(Database.Store store, string mac)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(mac);
        var normalised = HomeNetworkMonitor.Ingest.DeviceInventory.NormalizeMac(mac);
        if (normalised is null)
            throw new ArgumentException("Not a MAC: six byte pairs, with or without separators.", nameof(mac));

        var secret = EnsureSecret(store);
        var hash = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(normalised));
        return Convert.ToHexString(hash, 0, KeyLength / 2).ToLowerInvariant();
    }

    /// <summary>
    /// The opaque key for a remote host: the first 16 hex characters of HMAC-SHA256 over
    /// "remote:" and the address, with the same per-install secret as the device keys (the prefix
    /// keeps the two key spaces apart). It lets the site add one host up across windows without
    /// holding its address; on its own it gives nothing away.
    /// </summary>
    public static string ForRemote(Database.Store store, string address)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        var hash = HMACSHA256.HashData(EnsureSecret(store), Encoding.ASCII.GetBytes("remote:" + address.Trim().ToLowerInvariant()));
        return Convert.ToHexString(hash, 0, KeyLength / 2).ToLowerInvariant();
    }
}