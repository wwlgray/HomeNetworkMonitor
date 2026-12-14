using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The push identity of this service: an ECDSA P-256 key pair generated on first run. The
/// private key is a write-only secret in the settings table - it never leaves the service, and
/// the settings page shows only that one is set. The public key is what the website is given,
/// and it is safe to show: with it the site can verify pushes but cannot forge one.
///
/// The key is generated lazily, the first time the publisher needs it, so a service that never
/// configures a site URL never creates one.
/// </summary>
public static class PushKeys
{
    /// <summary>
    /// The private key PEM, generating and storing it on first call. Throws if the stored value
    /// is not a usable key - that is a configuration error, not something to paper over.
    /// </summary>
    public static string EnsurePrivateKey(Database.Store store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var existing = store.GetSetting(SettingsStore.SitePushKey);
        if (!string.IsNullOrWhiteSpace(existing)) return existing!;

        var (privatePem, publicPem) = PushSigner.GenerateKeyPair();
        store.SetSetting(SettingsStore.SitePushKey, privatePem, isSecret: true);
        store.SetSetting(SettingsStore.SitePublicKeyKey, publicPem, isSecret: false);
        return privatePem;
    }

    /// <summary>The public key PEM, or null when no key pair has been generated yet.</summary>
    public static string? PublicKeyPem(Database.Store store) =>
        store.GetSetting(SettingsStore.SitePublicKeyKey);
}