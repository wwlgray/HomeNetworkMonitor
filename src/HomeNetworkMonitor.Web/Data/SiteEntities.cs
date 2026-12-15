namespace HomeNetworkMonitor.Web.Data;

/// <summary>
/// The site's one admin account. The password is hashed with <see cref="HomeNetworkMonitor.Core.PasswordHash"/>
/// (PBKDF2-SHA256, the same format home uses). <see cref="SecurityStamp"/> rides in the sign-in
/// cookie and changes whenever the password or a passkey changes, which signs out every other
/// session. Failed sign-ins lock the account for a while; see <c>AdminAccounts</c>.
/// </summary>
public class SiteAdmin
{
    public int AdminID_PK { get; set; }
    public string UserName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string SecurityStamp { get; set; } = "";
    public int FailedLogins { get; set; }
    public DateTime? Lockout_Date { get; set; }
    public DateTime Created_Date { get; set; }
    public DateTime PasswordChanged_Date { get; set; }
    public DateTime? LastLogin_Date { get; set; }
    public List<SiteAdminPasskey> Passkeys { get; set; } = [];
}

/// <summary>One of the admin's passkeys (a WebAuthn credential): its public key and signature
/// counter. <see cref="CredentialHash"/> is the SHA-256 of the credential id, for a unique lookup.</summary>
public class SiteAdminPasskey
{
    public int PasskeyID_PK { get; set; }
    public int AdminID { get; set; }
    public string CredentialHash { get; set; } = "";
    public byte[] CredentialId { get; set; } = [];
    public byte[] PublicKey { get; set; } = [];
    public byte[] UserHandle { get; set; } = [];
    public long SignCount { get; set; }
    public string Name { get; set; } = "";
    public DateTime Created_Date { get; set; }
    public DateTime? LastUsed_Date { get; set; }
}

/// <summary>A name/value setting the admin changes in the Settings tab. Never a secret: secrets
/// come from the environment.</summary>
public class SiteSetting
{
    public string Name { get; set; } = "";
    public string? Value { get; set; }
    public DateTime Mod_Date { get; set; }
}
