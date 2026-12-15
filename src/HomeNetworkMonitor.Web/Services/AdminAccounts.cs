using System.Security.Cryptography;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>How a password sign-in went.</summary>
public enum SignInResult { Ok, Wrong, LockedOut, NoAdmin }

/// <summary>
/// The site's one admin account: first-run setup, password sign-in with a lockout, password
/// changes, and the security stamp that signs out other sessions when the password or a passkey
/// changes. Passwords are hashed with <see cref="PasswordHash"/> (PBKDF2-SHA256, the format home
/// uses) and never logged or returned.
/// </summary>
public sealed class AdminAccounts(HnmDbContext db, TimeProvider clock)
{
    /// <summary>Wrong passwords in a row before the account locks.</summary>
    public const int MaxFailedLogins = 5;

    /// <summary>How long a lockout lasts. Passkey sign-in still works while it does.</summary>
    public static readonly TimeSpan LockoutFor = TimeSpan.FromMinutes(15);

    public const int MaxUserNameLength = 100;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>The admin, or null before setup.</summary>
    public Task<SiteAdmin?> GetAsync(CancellationToken ct = default) =>
        db.SiteAdmins.OrderBy(a => a.AdminID_PK).FirstOrDefaultAsync(ct);

    public Task<bool> ExistsAsync(CancellationToken ct = default) => db.SiteAdmins.AnyAsync(ct);

    /// <summary>Why a user name or password cannot be used, or null when it can.</summary>
    public static string? Problem(string? userName, string? password, string? confirmation)
    {
        if (string.IsNullOrWhiteSpace(userName)) return "Enter a user name.";
        if (userName.Trim().Length > MaxUserNameLength) return $"The user name is at most {MaxUserNameLength} characters.";
        if (userName.Any(char.IsControl)) return "The user name cannot hold control characters.";
        return PasswordProblem(password, confirmation);
    }

    public static string? PasswordProblem(string? password, string? confirmation)
    {
        if (password is null || password.Length < PasswordHash.MinimumLength)
            return $"Use a password of at least {PasswordHash.MinimumLength} characters.";
        if (password.Length > 256) return "Use a password of at most 256 characters.";
        if (!string.Equals(password, confirmation, StringComparison.Ordinal)) return "The two passwords don't match.";
        return null;
    }

    /// <summary>
    /// First-run setup: creates the admin, but only while there is none. Returns the admin, or null
    /// when one already exists (setup has locked itself).
    /// </summary>
    public async Task<SiteAdmin?> CreateFirstAsync(string userName, string password, CancellationToken ct = default)
    {
        if (await ExistsAsync(ct)) return null;
        var now = Now;
        var admin = new SiteAdmin
        {
            UserName = userName.Trim(), PasswordHash = PasswordHash.Hash(password), SecurityStamp = NewStamp(),
            Created_Date = now, PasswordChanged_Date = now,
        };
        db.SiteAdmins.Add(admin);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return null; // two setups at once: the other one won
        }
        // Two setups racing on an empty table could both insert (the unique key is the name, not
        // "one row"). Keep the first; drop this one if it was not.
        var first = await GetAsync(ct);
        if (first is not null && first.AdminID_PK != admin.AdminID_PK)
        {
            db.SiteAdmins.Remove(admin);
            await db.SaveChangesAsync(ct);
            return null;
        }
        return admin;
    }

    /// <summary>
    /// The `set-admin` command: sets the admin's user name and password, creating the admin when
    /// there is none. Clears any lockout and signs out every session.
    /// </summary>
    public async Task SetAsync(string userName, string password, CancellationToken ct = default)
    {
        var admin = await GetAsync(ct);
        var now = Now;
        if (admin is null)
        {
            db.SiteAdmins.Add(new SiteAdmin
            {
                UserName = userName.Trim(), PasswordHash = PasswordHash.Hash(password), SecurityStamp = NewStamp(),
                Created_Date = now, PasswordChanged_Date = now,
            });
        }
        else
        {
            admin.UserName = userName.Trim();
            admin.PasswordHash = PasswordHash.Hash(password);
            admin.SecurityStamp = NewStamp();
            admin.PasswordChanged_Date = now;
            admin.FailedLogins = 0;
            admin.Lockout_Date = null;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A password sign-in. Five wrong passwords in a row lock the account for 15 minutes; the
    /// lockout answers the same whatever the password, so it cannot be used to test guesses. A
    /// wrong user name counts against the account too - there is only one.
    /// </summary>
    public async Task<(SignInResult Result, SiteAdmin? Admin)> SignInAsync(string? userName, string? password, CancellationToken ct = default)
    {
        var admin = await GetAsync(ct);
        if (admin is null) return (SignInResult.NoAdmin, null);
        var now = Now;
        if (admin.Lockout_Date is { } until && until > now) return (SignInResult.LockedOut, null);

        var ok = PasswordHash.UserNameMatches(userName?.Trim(), admin.UserName) && PasswordHash.Verify(password, admin.PasswordHash);
        if (!ok)
        {
            admin.FailedLogins++;
            if (admin.FailedLogins >= MaxFailedLogins)
            {
                admin.Lockout_Date = now + LockoutFor;
                admin.FailedLogins = 0;
            }
            await db.SaveChangesAsync(ct);
            return (admin.Lockout_Date is { } locked && locked > now ? SignInResult.LockedOut : SignInResult.Wrong, null);
        }
        admin.FailedLogins = 0;
        admin.Lockout_Date = null;
        admin.LastLogin_Date = now;
        await db.SaveChangesAsync(ct);
        return (SignInResult.Ok, admin);
    }

    /// <summary>Checks the admin's current password (for changes that need it), without counting
    /// toward the lockout - the caller is already signed in.</summary>
    public async Task<bool> CheckPasswordAsync(string? password, CancellationToken ct = default) =>
        await GetAsync(ct) is { } admin && PasswordHash.Verify(password, admin.PasswordHash);

    /// <summary>Changes the password. Returns a problem, or null when it changed. Signs out every
    /// other session (a new stamp); the caller signs the current one in again.</summary>
    public async Task<string?> ChangePasswordAsync(string? current, string? next, string? confirmation, CancellationToken ct = default)
    {
        var admin = await GetAsync(ct);
        if (admin is null) return "There is no admin.";
        if (!PasswordHash.Verify(current, admin.PasswordHash)) return "The current password is not right.";
        if (PasswordProblem(next, confirmation) is { } problem) return problem;
        admin.PasswordHash = PasswordHash.Hash(next!);
        admin.PasswordChanged_Date = Now;
        admin.SecurityStamp = NewStamp();
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>A new security stamp: every session carrying the old one is signed out.</summary>
    public async Task RenewStampAsync(SiteAdmin admin, CancellationToken ct = default)
    {
        admin.SecurityStamp = NewStamp();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The current stamp, for the cookie check. Null when there is no admin.</summary>
    public Task<string?> StampAsync(CancellationToken ct = default) =>
        db.SiteAdmins.OrderBy(a => a.AdminID_PK).Select(a => a.SecurityStamp).FirstOrDefaultAsync(ct);

    public static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}
