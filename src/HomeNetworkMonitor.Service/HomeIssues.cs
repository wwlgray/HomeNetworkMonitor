using HomeNetworkMonitor.Database;

namespace HomeNetworkMonitor.Service;

/// <summary>One thing wrong right now. <see cref="Key"/> names what is wrong ("wan-down:1") so the
/// same problem is one issue however often it is checked; <see cref="Since"/> is when it was first
/// seen. Names only - never a LAN address or a MAC.</summary>
public sealed record Issue(string Key, string Rule, string Severity, string Title, string? Detail, DateTimeOffset Since);

/// <summary>
/// What is wrong at home right now, worked out from the live state: the router not answering, a
/// WAN down, a radio not answering, the website push failing. The status line shows these; the
/// alert rules raise them. Each issue keeps the time it was first seen until it clears.
/// </summary>
public sealed class HomeIssues(Store store, FakeRouterPoller router, RadioPoller radios, SitePublisher publisher)
{
    /// <summary>The ranks the status line sorts by: the worst first.</summary>
    public static int Rank(string severity) => severity switch { "critical" => 0, "warning" => 1, _ => 2 };

    /// <summary>A failed router poll is not an issue until this many in a row (5 s apart).</summary>
    public const int RouterFailuresBeforeIssue = 3;

    /// <summary>A radio end's signal margin below this (dB) is a weak link.</summary>
    public const double WeakMarginDb = 15;

    /// <summary>The site push is an issue when no snapshot has gone out for this long.</summary>
    public static readonly TimeSpan PushStaleAfter = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _since = new(StringComparer.Ordinal);

    /// <summary>The issues open now, the worst first, then the oldest.</summary>
    public IReadOnlyList<Issue> Current(DateTimeOffset now)
    {
        var found = Evaluate(now).ToList();
        lock (_gate)
        {
            foreach (var gone in _since.Keys.Where(k => found.All(f => f.Key != k)).ToList()) _since.Remove(gone);
            return [.. found
                .Select(f => f with { Since = _since.TryGetValue(f.Key, out var s) ? s : _since[f.Key] = now })
                .OrderBy(f => Rank(f.Severity)).ThenBy(f => f.Since)];
        }
    }

    private IEnumerable<Issue> Evaluate(DateTimeOffset now)
    {
        // The router: only once it has failed several polls in a row - one refused call is noise.
        var health = router.Health;
        var state = router.Last;
        var routerConfigured = state.Ok || health.Polls > 0 && state.Error != "No router is configured yet.";
        if (routerConfigured && health.ConsecutiveFailures >= RouterFailuresBeforeIssue)
            yield return New("router-down", "router", "critical", "Router not answering", state.Error);

        // Each WAN the router reports as failed. Standby is a WAN doing its job, not an issue.
        if (state.Ok)
            foreach (var wan in state.Wan)
            {
                if (wan.Enable == false) continue;
                if (string.Equals(wan.Led, "red", StringComparison.OrdinalIgnoreCase))
                    yield return New($"wan-down:{wan.Id}", "wan-down", "critical", $"{wan.Name ?? $"WAN {wan.Id}"} is down", wan.Status);
            }

        // The radio link: a configured radio that does not answer, a weak signal, a slow port.
        var latest = radios.LatestLive().Concat(store.LatestRadioSamples())
            .GroupBy(s => (s.Radio, s.End)).Select(g => g.OrderByDescending(s => s.T).First()).ToList();
        foreach (var radio in RadioPoller.Radios)
        {
            var status = radios.StatusOf(radio);
            if (!status.Configured) continue;
            var label = $"Radio {radio.ToUpperInvariant()}";
            if (!status.Ok && status.Error is not null)
            {
                yield return New($"radio-down:{radio}", "radio-down", "critical", $"{label} not answering", status.Error);
                continue;
            }
            foreach (var end in latest.Where(s => s.Radio == radio))
            {
                var which = end.End == "local" ? "this end" : "far end";
                if (end.MarginDb is { } margin && margin < WeakMarginDb)
                    yield return New($"radio-weak:{radio}:{end.End}", "radio-weak", "warning",
                        $"{label} link weak ({which})", $"Signal {Math.Round(margin)} dB above the noise floor.");
                if (end.EthMbps is > 0 and <= LinkApi.SlowEthernetMbps)
                    yield return New($"radio-port:{radio}:{end.End}", "radio-port", "warning",
                        $"{label} port at {end.EthMbps} Mbps ({which})", "The cable or the switch port is holding this end back.");
            }
        }

        // The website push: on, but nothing has gone out for a while.
        if (publisher.IsEnabled)
        {
            var (_, _, lastError, lastSnapshot, _) = publisher.Status;
            if (lastError is not null && now - lastSnapshot > PushStaleAfter)
                yield return New("site-push", "site-push", "warning", "Website push failing", lastError);
        }

        Issue New(string key, string rule, string severity, string title, string? detail) =>
            new(key, rule, severity, title, detail, now);
    }
}
