using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Fido2NetLib;
using Fido2NetLib.Objects;
using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeNetworkMonitor.Web.Controllers;

/// <summary>
/// The admin's way in: first-run setup (once, with the setup token), password sign-in, passkey
/// sign-in, sign-out, and - from the Settings tab - changing the password and adding or removing
/// passkeys. There is one account; whoever is signed in is the admin.
/// </summary>
public sealed class AccountController(
    HnmDbContext db, AdminAccounts accounts, PasskeyChallenges challenges, IOptions<SiteOptions> site,
    TimeProvider clock) : Controller
{
    /// <summary>The claim that carries the admin's security stamp; see <see cref="ValidatePrincipalAsync"/>.</summary>
    public const string StampClaim = "hnm:stamp";

    public const string LoginRateLimitPolicy = "login";
    public const string PasskeyRateLimitPolicy = "passkeys";
    private const string CeremonyCookie = "hnm-passkey";
    public const int MaxPasskeys = 10;

    // ---------------------------------------------------------------- password sign-in

    [AllowAnonymous, HttpGet("login")]
    public async Task<IActionResult> Login(string? returnUrl, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated == true) return LocalRedirect(Local(returnUrl));
        return LoginView(returnUrl, error: null, noAdmin: !await accounts.ExistsAsync(ct));
    }

    [AllowAnonymous, HttpPost("login"), ValidateAntiForgeryToken, EnableRateLimiting(LoginRateLimitPolicy)]
    public async Task<IActionResult> Login([FromForm] string? userName, [FromForm] string? password, [FromForm] string? returnUrl, CancellationToken ct)
    {
        var (result, admin) = await accounts.SignInAsync(userName, password, ct);
        switch (result)
        {
            case Services.SignInResult.Ok:
                await SignInAsync(admin!);
                return LocalRedirect(Local(returnUrl));
            case Services.SignInResult.NoAdmin:
                return LoginView(returnUrl, "No admin is set up yet.", noAdmin: true);
            case Services.SignInResult.LockedOut:
                return LoginView(returnUrl, $"Too many wrong passwords. Try again in {(int)AdminAccounts.LockoutFor.TotalMinutes} minutes, or sign in with a passkey.", noAdmin: false);
            default:
                return LoginView(returnUrl, "That user name and password don't match.", noAdmin: false);
        }
    }

    [HttpPost("logout"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        // Back to the public homepage, not the sign-in form.
        return Redirect("/");
    }

    private ViewResult LoginView(string? returnUrl, string? error, bool noAdmin)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        ViewData["ReturnUrl"] = Local(returnUrl);
        ViewData["Error"] = error;
        ViewData["NoAdmin"] = noAdmin;
        ViewData["SetupOpen"] = noAdmin && !string.IsNullOrWhiteSpace(site.Value.SetupToken);
        if (error is not null) Response.StatusCode = StatusCodes.Status400BadRequest;
        return View("Login");
    }

    // ---------------------------------------------------------------- first-run setup

    /// <summary>
    /// The first-run setup page. Works only while there is no admin AND a setup token is configured
    /// (Site__SetupToken); once the admin exists it is gone (404), whatever the token.
    /// </summary>
    [AllowAnonymous, HttpGet("setup")]
    public async Task<IActionResult> Setup(CancellationToken ct)
    {
        if (await accounts.ExistsAsync(ct)) return NotFound();
        Response.Headers.CacheControl = "no-cache, no-store";
        ViewData["TokenConfigured"] = !string.IsNullOrWhiteSpace(site.Value.SetupToken);
        return View("Setup");
    }

    [AllowAnonymous, HttpPost("setup"), ValidateAntiForgeryToken, EnableRateLimiting(LoginRateLimitPolicy)]
    public async Task<IActionResult> Setup([FromForm] string? token, [FromForm] string? userName, [FromForm] string? password,
        [FromForm] string? confirmation, CancellationToken ct)
    {
        if (await accounts.ExistsAsync(ct)) return NotFound();
        Response.Headers.CacheControl = "no-cache, no-store";
        ViewData["TokenConfigured"] = !string.IsNullOrWhiteSpace(site.Value.SetupToken);
        ViewData["UserName"] = userName;
        if (!TokenMatches(site.Value.SetupToken, token))
        {
            ViewData["Error"] = "That setup token is not right.";
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return View("Setup");
        }
        if (AdminAccounts.Problem(userName, password, confirmation) is { } problem)
        {
            ViewData["Error"] = problem;
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return View("Setup");
        }
        var admin = await accounts.CreateFirstAsync(userName!, password!, ct);
        if (admin is null) return NotFound();
        await SignInAsync(admin);
        return Redirect("/network#settings");
    }

    /// <summary>Constant-time compare; false when no token is configured, so setup stays shut.</summary>
    internal static bool TokenMatches(string? configured, string? given)
    {
        if (string.IsNullOrWhiteSpace(configured) || string.IsNullOrEmpty(given)) return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(configured.Trim()));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(given.Trim()));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    // ---------------------------------------------------------------- account (Settings tab)

    /// <summary>The account section of the Settings tab: the user name and the passkeys.</summary>
    [Authorize, HttpGet("network/api/account"), HttpGet("network/live/api/account")]
    public async Task<IActionResult> Account(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        var admin = await accounts.GetAsync(ct);
        if (admin is null) return NotFound();
        var keys = await db.SiteAdminPasskeys.AsNoTracking().Where(p => p.AdminID == admin.AdminID_PK)
            .OrderByDescending(p => p.Created_Date).ToListAsync(ct);
        static string? Iso(DateTime? d) => d is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc).ToString("O") : null;
        return Json(new
        {
            user_name = admin.UserName,
            password_changed = Iso(admin.PasswordChanged_Date),
            max_passkeys = MaxPasskeys,
            passkeys = keys.Select(k => new { id = k.PasskeyID_PK, name = k.Name, created = Iso(k.Created_Date), last_used = Iso(k.LastUsed_Date) }),
        });
    }

    public sealed class PasswordChange
    {
        [StringLength(256)] public string? Current { get; set; }
        [StringLength(256)] public string? Password { get; set; }
        [StringLength(256)] public string? Confirmation { get; set; }
    }

    /// <summary>Changes the password. Every other session is signed out; this one stays.</summary>
    [Authorize, HttpPost("network/api/account/password"), ValidateAntiForgeryToken, EnableRateLimiting(LoginRateLimitPolicy), RequestSizeLimit(4096)]
    public async Task<IActionResult> ChangePassword([FromBody] PasswordChange? change, CancellationToken ct)
    {
        if (change is null) return BadRequest(new { error = "Nothing was sent." });
        if (await accounts.ChangePasswordAsync(change.Current, change.Password, change.Confirmation, ct) is { } problem)
            return BadRequest(new { error = problem });
        await SignInAsync((await accounts.GetAsync(ct))!);
        return Json(new { ok = true });
    }

    // ---------------------------------------------------------------- passkeys

    public sealed class PasskeyAdd
    {
        [Required, StringLength(256)] public string Password { get; set; } = "";
        [Required, StringLength(80)] public string Name { get; set; } = "";
    }

    public sealed class PasskeyRemove
    {
        public int Id { get; set; }
        [Required, StringLength(256)] public string Password { get; set; } = "";
    }

    public sealed class PasskeyLogin
    {
        [StringLength(2048)] public string? ReturnUrl { get; set; }
    }

    /// <summary>Starts adding a passkey. Asks for the current password, so a session left open
    /// on someone else's screen cannot add one.</summary>
    [Authorize, HttpPost("network/api/account/passkeys/options"), ValidateAntiForgeryToken, EnableRateLimiting(PasskeyRateLimitPolicy), RequestSizeLimit(32768)]
    public async Task<IActionResult> PasskeyAddOptions([FromBody] PasskeyAdd? request, CancellationToken ct)
    {
        if (request is null || !ModelState.IsValid || string.IsNullOrWhiteSpace(request.Name))
            return PasskeyFailure("Enter your current password and a name for this passkey.");
        var admin = await accounts.GetAsync(ct);
        if (admin is null || !await accounts.CheckPasswordAsync(request.Password, ct))
            return PasskeyFailure("Your current password is not right.");
        var saved = await db.SiteAdminPasskeys.Where(p => p.AdminID == admin.AdminID_PK).ToListAsync(ct);
        if (saved.Count >= MaxPasskeys) return PasskeyFailure("Remove a passkey you no longer use before adding another.");
        var options = Fido().RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User
            {
                Id = SHA256.HashData(Encoding.UTF8.GetBytes("HomeNetworkMonitor:admin:" + admin.AdminID_PK)),
                Name = admin.UserName,
                DisplayName = admin.UserName,
            },
            ExcludeCredentials = [.. saved.Select(p => new PublicKeyCredentialDescriptor(p.CredentialId))],
            AuthenticatorSelection = new AuthenticatorSelection { ResidentKey = ResidentKeyRequirement.Required, UserVerification = UserVerificationRequirement.Required },
            AttestationPreference = AttestationConveyancePreference.None,
        });
        SetCeremony(new PasskeyChallenge("register", options.ToJson(), request.Name.Trim()));
        return Content(options.ToJson(), "application/json");
    }

    [Authorize, HttpPost("network/api/account/passkeys/finish"), ValidateAntiForgeryToken, EnableRateLimiting(PasskeyRateLimitPolicy), RequestSizeLimit(32768)]
    public async Task<IActionResult> PasskeyAddFinish([FromBody] AuthenticatorAttestationRawResponse? response, CancellationToken ct)
    {
        var challenge = TakeCeremony("register");
        var admin = await accounts.GetAsync(ct);
        if (challenge is null || response is null || admin is null) return PasskeyFailure("Start adding the passkey again.");
        try
        {
            var result = await Fido().MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = response,
                OriginalOptions = CredentialCreateOptions.FromJson(challenge.Options),
                IsCredentialIdUniqueToUserCallback = async (args, token) =>
                    !await db.SiteAdminPasskeys.AnyAsync(p => p.CredentialHash == HashCredential(args.CredentialId), token),
            }, ct);
            db.SiteAdminPasskeys.Add(new SiteAdminPasskey
            {
                AdminID = admin.AdminID_PK, CredentialHash = HashCredential(result.Id), CredentialId = result.Id,
                PublicKey = result.PublicKey, UserHandle = result.User.Id, SignCount = result.SignCount,
                Name = challenge.Name, Created_Date = clock.GetUtcNow().UtcDateTime,
            });
            await db.SaveChangesAsync(ct);
            // A new way in: other sessions start over.
            await accounts.RenewStampAsync(admin, ct);
            await SignInAsync(admin);
            return Json(new { ok = true });
        }
        catch (Exception ex) when (ex is Fido2VerificationException or ArgumentException or DbUpdateException)
        {
            return PasskeyFailure("The passkey could not be verified or saved. Start again.");
        }
    }

    [Authorize, HttpPost("network/api/account/passkeys/remove"), ValidateAntiForgeryToken, EnableRateLimiting(PasskeyRateLimitPolicy), RequestSizeLimit(4096)]
    public async Task<IActionResult> PasskeyRemoveAction([FromBody] PasskeyRemove? request, CancellationToken ct)
    {
        if (request is null || !ModelState.IsValid) return PasskeyFailure("Enter your current password to remove a passkey.");
        var admin = await accounts.GetAsync(ct);
        if (admin is null || !await accounts.CheckPasswordAsync(request.Password, ct)) return PasskeyFailure("Your current password is not right.");
        var saved = await db.SiteAdminPasskeys.FirstOrDefaultAsync(p => p.PasskeyID_PK == request.Id && p.AdminID == admin.AdminID_PK, ct);
        if (saved is null) return NotFound();
        db.SiteAdminPasskeys.Remove(saved);
        await db.SaveChangesAsync(ct);
        await accounts.RenewStampAsync(admin, ct);
        await SignInAsync(admin);
        return Json(new { ok = true });
    }

    /// <summary>Starts a passkey sign-in: discoverable credentials, so the user name is not asked.</summary>
    [AllowAnonymous, HttpPost("login/passkey/options"), ValidateAntiForgeryToken, EnableRateLimiting(PasskeyRateLimitPolicy), RequestSizeLimit(32768)]
    public IActionResult PasskeyLoginOptions([FromBody] PasskeyLogin? request)
    {
        var options = Fido().GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = [],
            UserVerification = UserVerificationRequirement.Required,
        });
        SetCeremony(new PasskeyChallenge("login", options.ToJson(), "", Local(request?.ReturnUrl)));
        return Content(options.ToJson(), "application/json");
    }

    [AllowAnonymous, HttpPost("login/passkey/finish"), ValidateAntiForgeryToken, EnableRateLimiting(PasskeyRateLimitPolicy), RequestSizeLimit(32768)]
    public async Task<IActionResult> PasskeyLoginFinish([FromBody] AuthenticatorAssertionRawResponse? response, CancellationToken ct)
    {
        var challenge = TakeCeremony("login");
        if (challenge is null || response?.RawId is null) return PasskeyFailure();
        var hash = HashCredential(response.RawId);
        var saved = await db.SiteAdminPasskeys.FirstOrDefaultAsync(p => p.CredentialHash == hash, ct);
        if (saved is null) return PasskeyFailure();
        var admin = await db.SiteAdmins.FirstOrDefaultAsync(a => a.AdminID_PK == saved.AdminID, ct);
        if (admin is null) return PasskeyFailure();
        try
        {
            var result = await Fido().MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = response,
                OriginalOptions = AssertionOptions.FromJson(challenge.Options),
                StoredPublicKey = saved.PublicKey,
                StoredSignatureCounter = checked((uint)saved.SignCount),
                IsUserHandleOwnerOfCredentialIdCallback = (args, _) => Task.FromResult(
                    args.UserHandle is not null && args.UserHandle.SequenceEqual(saved.UserHandle) && args.CredentialId.SequenceEqual(saved.CredentialId)),
            }, ct);
            saved.SignCount = result.SignCount;
            saved.LastUsed_Date = clock.GetUtcNow().UtcDateTime;
            admin.LastLogin_Date = saved.LastUsed_Date;
            await db.SaveChangesAsync(ct);
            await SignInAsync(admin);
            return Json(new { ok = true, redirect = challenge.ReturnUrl ?? "/network" });
        }
        catch (Exception ex) when (ex is Fido2VerificationException or ArgumentException or OverflowException)
        {
            return PasskeyFailure();
        }
    }

    // ---------------------------------------------------------------- helpers

    private async Task SignInAsync(SiteAdmin admin)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, admin.UserName), new Claim(StampClaim, admin.SecurityStamp)],
            CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = true });
    }

    /// <summary>
    /// The cookie check on every request: the stamp in the cookie must still be the admin's. A
    /// password change, a passkey added or removed, or set-admin from the command line all change
    /// it, and every other session is signed out on its next request.
    /// </summary>
    public static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        var stamp = context.Principal?.FindFirst(StampClaim)?.Value;
        var accounts = context.HttpContext.RequestServices.GetRequiredService<AdminAccounts>();
        var current = await accounts.StampAsync(context.HttpContext.RequestAborted);
        if (stamp is null || current is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(stamp), Encoding.UTF8.GetBytes(current)))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    }

    /// <summary>The passkey verifier for this site. The relying party is the configured public
    /// address, or this request's own address when none is configured (an intranet install).</summary>
    private Fido2 Fido()
    {
        var origin = site.Value.PublicUrl is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out var u)
            ? u
            : new Uri($"{Request.Scheme}://{Request.Host}");
        return new Fido2(new Fido2Configuration
        {
            RPID = origin.Host,
            RPName = "Home Network Monitor",
            Origins = new HashSet<string> { origin.GetLeftPart(UriPartial.Authority) },
        });
    }

    private void SetCeremony(PasskeyChallenge challenge)
    {
        if (Request.Cookies[CeremonyCookie] is { } old) challenges.Take(old, challenge.Purpose);
        Response.Cookies.Append(CeremonyCookie, challenges.Issue(challenge), new CookieOptions
        {
            HttpOnly = true, Secure = Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/",
            MaxAge = TimeSpan.FromMinutes(5), IsEssential = true,
        });
        Response.Headers.CacheControl = "no-cache, no-store";
    }

    private PasskeyChallenge? TakeCeremony(string purpose)
    {
        Response.Cookies.Delete(CeremonyCookie, new CookieOptions { Path = "/", Secure = Request.IsHttps, SameSite = SameSiteMode.Strict });
        return challenges.Take(Request.Cookies[CeremonyCookie], purpose);
    }

    private static string HashCredential(byte[] id) => Convert.ToHexString(SHA256.HashData(id));

    private BadRequestObjectResult PasskeyFailure(string message = "The passkey could not be verified. Try again, or use your password.") =>
        BadRequest(new { error = message });

    /// <summary>A local address to go to after signing in; anything else goes to the dashboard.</summary>
    private string Local(string? url) => !string.IsNullOrEmpty(url) && Url.IsLocalUrl(url) ? url : "/network";
}
