using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>One passkey ceremony in progress: what it is for, the options sent to the browser, and
/// (for a new passkey) the name it will be saved under.</summary>
public sealed record PasskeyChallenge(string Purpose, string Options, string Name, string? ReturnUrl = null);

/// <summary>
/// Short-lived, browser-bound, one-use passkey ceremonies: the browser holds a random id in a
/// cookie, the options stay here for five minutes, and taking one removes it. A restart forgets
/// them all, which fails closed - the ceremony just starts again.
/// </summary>
public sealed class PasskeyChallenges(IMemoryCache cache, TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly object gate = new();
    private sealed record Pending(PasskeyChallenge Challenge, DateTimeOffset Expires);

    public string Issue(PasskeyChallenge challenge)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        cache.Set("passkey:" + id, new Pending(challenge, clock.GetUtcNow() + Lifetime), Lifetime);
        return id;
    }

    /// <summary>The ceremony with this id and purpose, once; null when it is unknown, used,
    /// expired or for something else.</summary>
    public PasskeyChallenge? Take(string? id, string purpose)
    {
        if (id is not { Length: 64 }) return null;
        lock (gate)
        {
            if (!cache.TryGetValue<Pending>("passkey:" + id, out var pending) || pending is null) return null;
            cache.Remove("passkey:" + id);
            return pending.Expires > clock.GetUtcNow() && pending.Challenge.Purpose == purpose ? pending.Challenge : null;
        }
    }
}
