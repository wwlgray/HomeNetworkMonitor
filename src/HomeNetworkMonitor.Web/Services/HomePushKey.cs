using System.Security.Cryptography;
using HomeNetworkMonitor.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// Home's public push key, as the Settings tab shows and saves it. It is what pairs a home service
/// with this site: home signs every push with its private key (which never leaves home) and the site
/// verifies with this one, so the site can check a push but never forge one. Until a key is saved,
/// the push endpoint refuses everything. Stored in NetworkPushKey (one row, named "Home"), not in
/// the settings table, because the push endpoint reads it there.
/// </summary>
public sealed class HomePushKey(HnmDbContext db, TimeProvider clock)
{
    public const string SettingKey = "home_public_key";
    public const string KeyName = "Home";

    public Task<string?> GetAsync(CancellationToken ct = default) =>
        db.NetworkPushKeys.AsNoTracking().Where(k => k.Name == KeyName).Select(k => k.PublicKeyPem).FirstOrDefaultAsync(ct);

    /// <summary>
    /// The PEM as it will be stored, or a <see cref="SiteSettingException"/> saying why not. Only an
    /// ECDSA P-256 public key is taken - a private key pasted here by mistake is refused, so it is
    /// never stored on the site.
    /// </summary>
    public static string Validate(string? pem)
    {
        var text = (pem ?? "").Trim().Replace("\r\n", "\n");
        if (text.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
            throw new SiteSettingException("Home's public key: that is a private key. Paste the public key from home's Settings → Website; the private key never leaves home.");
        if (!text.StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal))
            throw new SiteSettingException("Home's public key: paste the whole key, from -----BEGIN PUBLIC KEY----- to -----END PUBLIC KEY-----.");
        if (text.Length > 2000) throw new SiteSettingException("Home's public key: that is too long to be a P-256 public key.");
        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(text);
            if (key.KeySize != 256) throw new SiteSettingException("Home's public key: it must be a P-256 key, the kind home makes.");
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new SiteSettingException("Home's public key: that is not a readable public key.");
        }
        return text + "\n";
    }

    /// <summary>Saves the key (already validated). Replacing it pairs a different home: pushes
    /// signed with the old key are refused from then on.</summary>
    public async Task SaveAsync(string pem, string by, CancellationToken ct = default)
    {
        var row = await db.NetworkPushKeys.FirstOrDefaultAsync(k => k.Name == KeyName, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (row is null) db.NetworkPushKeys.Add(new NetworkPushKey { Name = KeyName, PublicKeyPem = pem, Mod_Date = now, Mod_User = Cut(by) });
        else { row.PublicKeyPem = pem; row.Mod_Date = now; row.Mod_User = Cut(by); }
        await db.SaveChangesAsync(ct);
    }

    private static string Cut(string s) => s.Length > 256 ? s[..256] : s;
}
