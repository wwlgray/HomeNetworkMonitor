using System.Globalization;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// Raises home's alerts and clears them. Every 30 seconds it gathers what is wrong - the status
/// line's issues (WAN, router, radio, key machine, data cap), plus watched Tailscale devices
/// offline, new unnamed devices and unusual upload - and holds each against its rule:
/// <list type="bullet">
/// <item>a rule turned off or snoozed raises nothing (turning one off clears what it had open);</item>
/// <item>a problem must last <see cref="RaiseAfter"/> for its rule before it is raised (debounce);</item>
/// <item>an open alert clears once its problem has been gone for <see cref="ClearAfter"/>, which
/// is the recovery message - a flapping link is one alert, not twenty;</item>
/// <item>no more than <see cref="MaxRaisesPerHour"/> raises in an hour; past that, problems wait and
/// raise when the hour allows, if they still hold.</item>
/// </list>
/// The site mails the raises and recoveries (home has no mail login). Names only - no LAN address
/// and no MAC in any alert; a device goes by its name, its vendor, or its opaque key.
/// </summary>
public sealed class AlertEngine : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>A problem gone this long clears its alert.</summary>
    public static readonly TimeSpan ClearAfter = TimeSpan.FromMinutes(2);

    public const int MaxRaisesPerHour = 30;

    /// <summary>A new device stops being news after this.</summary>
    public static readonly TimeSpan NewDeviceFor = TimeSpan.FromHours(24);

    /// <summary>More new devices than this are one alert, not one each.</summary>
    public const int NewDeviceBurst = 3;

    /// <summary>Unusual upload: the last <see cref="UploadWindow"/> averages at least
    /// <see cref="UploadFloorKbps"/> and at least <see cref="UploadFactor"/> times the device's
    /// usual (its week before the last hour, with at least a day of minutes behind it).</summary>
    public static readonly TimeSpan UploadWindow = TimeSpan.FromMinutes(10);
    public const double UploadFloorKbps = 5000;
    public const double UploadFactor = 5;
    public const double UploadBaselineFloorKbps = 50;
    public const int UploadBaselineMinMinutes = 24 * 60;

    public const string TailscaleWatchKey = "alert_tailscale_watch";
    public static string EnabledKey(string rule) => $"alert_{rule}_enabled";
    public static string SnoozeKey(string rule) => $"alert_{rule}_snooze";

    /// <summary>How long each rule's problem must hold before it is raised.</summary>
    public static TimeSpan RaiseAfter(string rule) => rule switch
    {
        AlertRules.Wan => TimeSpan.FromSeconds(30),
        AlertRules.Router => TimeSpan.FromSeconds(60),
        AlertRules.Radio => TimeSpan.FromMinutes(1),
        AlertRules.Tailscale => TimeSpan.FromMinutes(5),
        _ => TimeSpan.Zero, // the check itself already waits (two missed pings, ten minutes of upload)
    };

    /// <summary>One problem as the engine sees it.</summary>
    public sealed record Candidate(string Key, string Rule, string Severity, string Title, string? Detail);

    private readonly Store _store;
    private readonly HomeIssues _issues;
    private readonly FakeRouterPoller _router;
    private readonly TailscaleReader _tailscale;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _gone = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private long _lastPrune;
    private IReadOnlyList<Candidate> _uploads = [];
    private DateTimeOffset _uploadsAt;

    public AlertEngine(Store store, HomeIssues issues, FakeRouterPoller router, TailscaleReader tailscale)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _issues = issues ?? throw new ArgumentNullException(nameof(issues));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _tailscale = tailscale ?? throw new ArgumentNullException(nameof(tailscale));
    }

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    private async Task LoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try { await Task.Delay(Interval, cancellation); }
            catch (OperationCanceledException) { break; }
            try { Evaluate(DateTimeOffset.UtcNow); }
            catch { /* the next round tries again */ }
        }
    }

    // ---------------------------------------------------------------- rules

    public bool IsEnabled(string rule) => _store.GetSetting(EnabledKey(rule)) != "0";

    public long? SnoozedUntil(string rule, DateTimeOffset now) =>
        long.TryParse(_store.GetSetting(SnoozeKey(rule)), NumberStyles.None, CultureInfo.InvariantCulture, out var until)
        && until > now.ToUnixTimeSeconds() ? until : null;

    public IReadOnlyList<AlertRuleState> Rules(DateTimeOffset now) =>
        [.. AlertRules.All.Select(r => new AlertRuleState
        {
            Rule = r.Key, Label = r.Label, Description = r.Description,
            Enabled = IsEnabled(r.Key), SnoozedUntil = SnoozedUntil(r.Key, now),
        })];

    /// <summary>Turns a rule on or off, or snoozes it (0 minutes ends a snooze). False for an
    /// unknown rule. Turning a rule off clears its open alerts at the next round.</summary>
    public bool Apply(AlertRuleChange change, DateTimeOffset now)
    {
        if (!AlertRules.IsRule(change.Rule)) return false;
        if (change.Enabled is { } enabled) _store.SetSetting(EnabledKey(change.Rule), enabled ? "1" : "0");
        if (change.SnoozeMinutes is { } minutes)
        {
            minutes = Math.Clamp(minutes, 0, AlertRules.MaxSnoozeMinutes);
            _store.SetSetting(SnoozeKey(change.Rule), minutes == 0 ? "" :
                now.AddMinutes(minutes).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        }
        return true;
    }

    // ---------------------------------------------------------------- one round

    /// <summary>One round: gather, raise, clear. Internal so the tests can drive the clock.</summary>
    internal void Evaluate(DateTimeOffset now) => Apply(now, Gather(now));

    /// <summary>Holds what was found against the rules: raise, clear. Internal so the tests can
    /// feed problems in directly.</summary>
    internal void Apply(DateTimeOffset now, IEnumerable<Candidate> candidates)
    {
        var t = now.ToUnixTimeSeconds();
        var found = candidates.GroupBy(c => c.Key).Select(g => g.First()).ToDictionary(c => c.Key, StringComparer.Ordinal);
        lock (_gate)
        {
            var open = _store.OpenAlerts();
            var openKeys = open.Select(a => a.Key).ToHashSet(StringComparer.Ordinal);

            // Clear: rule turned off, or the problem gone long enough.
            foreach (var alert in open)
            {
                if (!IsEnabled(alert.Rule))
                {
                    _store.ClearAlert(alert.Id, t, "The rule was turned off.");
                    openKeys.Remove(alert.Key);
                    continue;
                }
                if (found.TryGetValue(alert.Key, out var still) && still.Severity == alert.Severity)
                {
                    _gone.Remove(alert.Id);
                    continue;
                }
                if (found.ContainsKey(alert.Key))
                {
                    // Same problem, different severity (a data cap warning that is now over the cap):
                    // close this one so the new level is raised and mailed as itself.
                    _store.ClearAlert(alert.Id, t, $"Now: {found[alert.Key].Title}.");
                    openKeys.Remove(alert.Key);
                    _gone.Remove(alert.Id);
                    continue;
                }
                var goneSince = _gone.TryGetValue(alert.Id, out var g) ? g : _gone[alert.Id] = now;
                if (now - goneSince >= ClearAfter || ForceClear(alert, now) is not null)
                {
                    _store.ClearAlert(alert.Id, t, ForceClear(alert, now) ?? RecoveryText(alert, goneSince));
                    openKeys.Remove(alert.Key);
                    _gone.Remove(alert.Id);
                }
            }

            // Raise: held long enough, rule on and not snoozed, within the hour's allowance.
            foreach (var gone in _pending.Keys.Where(k => !found.ContainsKey(k)).ToList()) _pending.Remove(gone);
            var raisedLastHour = _store.AlertsRaisedSince(t - 3600);
            foreach (var c in found.Values)
            {
                if (openKeys.Contains(c.Key)) continue;
                var since = _pending.TryGetValue(c.Key, out var p) ? p : _pending[c.Key] = now;
                if (!IsEnabled(c.Rule) || SnoozedUntil(c.Rule, now) is not null) continue;
                if (now - since < RaiseAfter(c.Rule)) continue;
                if (raisedLastHour >= MaxRaisesPerHour) continue;
                _store.AddAlert(new AlertRow(Guid.NewGuid().ToString("N"), c.Key, c.Rule, c.Severity, Cut(c.Title, 200)!,
                    Cut(c.Detail, 1000), since.ToUnixTimeSeconds(), null, null));
                raisedLastHour++;
                _pending.Remove(c.Key);
            }

            if (t - _lastPrune >= 3600)
            {
                _lastPrune = t;
                _store.PruneAlerts(t - (long)Store.AlertRetention.TotalSeconds);
            }
        }
    }

    /// <summary>A reason to clear now whatever the problem says: a new device is news for a day.</summary>
    private static string? ForceClear(AlertRow alert, DateTimeOffset now) =>
        alert.Rule == AlertRules.NewDevice && now.ToUnixTimeSeconds() - alert.Raised >= NewDeviceFor.TotalSeconds
            ? "Still on the network a day later; no longer new." : null;

    private static string RecoveryText(AlertRow alert, DateTimeOffset goneSince) => alert.Rule switch
    {
        AlertRules.NewDevice => "Named, or gone from the network.",
        AlertRules.Upload => "Upload is back to its usual level.",
        _ => $"Recovered at {goneSince.ToLocalTime():h:mm tt}.",
    };

    // ---------------------------------------------------------------- gathering

    internal IEnumerable<Candidate> Gather(DateTimeOffset now)
    {
        var state = _router.Last;
        foreach (var issue in _issues.Current(now))
        {
            var rule = issue.Rule switch
            {
                "wan-down" => AlertRules.Wan,
                "router-down" => AlertRules.Router,
                "radio-down" or "radio-weak" or "radio-port" => AlertRules.Radio,
                "machine-down" => AlertRules.Machine,
                "data-cap" => AlertRules.DataCap,
                _ => null, // the website push failing: the site would be the one told, and it can't be
            };
            if (rule is null) continue;
            var detail = issue.Detail;
            if (rule == AlertRules.Wan)
            {
                // Failover: say which WAN is carrying the traffic now, or that none is.
                var up = state.Ok ? state.Wan.Where(w => WanHealth.Classify(w) == "up").Select(w => w.Name ?? $"WAN {w.Id}").ToList() : [];
                detail = $"{(string.IsNullOrWhiteSpace(detail) ? "" : detail + ". ")}" +
                         (up.Count > 0 ? $"Traffic is on {string.Join(" and ", up)}." : "No WAN is up: home is offline.");
            }
            yield return new Candidate(issue.Key, rule, issue.Severity, issue.Title, detail);
        }
        foreach (var c in TailscaleCandidates()) yield return c;
        foreach (var c in NewDeviceCandidates(now)) yield return c;
        foreach (var c in UploadCandidates(now)) yield return c;
    }

    /// <summary>The Tailscale devices listed in Settings that are offline, or not on the tailnet.</summary>
    private IEnumerable<Candidate> TailscaleCandidates()
    {
        var watched = (_store.GetSetting(TailscaleWatchKey) ?? "").Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (watched.Count == 0 || _tailscale.Last is not { Ok: true } ts) yield break;
        foreach (var name in watched)
        {
            var peer = ts.Peers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (peer is { Online: true }) continue;
            var detail = peer is null ? "Not on the tailnet at all."
                : peer.LastSeen is { } seen ? $"Last seen {DateTimeOffset.FromUnixTimeSeconds(seen).ToLocalTime():ddd h:mm tt}." : null;
            yield return new Candidate($"tailscale:{name.ToLowerInvariant()}", AlertRules.Tailscale, "warning",
                $"{peer?.Name ?? name} is offline on Tailscale", detail);
        }
    }

    /// <summary>Devices first seen in the last day that nobody has named. More than
    /// <see cref="NewDeviceBurst"/> of them is one alert.</summary>
    private IEnumerable<Candidate> NewDeviceCandidates(DateTimeOffset now)
    {
        var fresh = _store.Devices()
            .Where(d => now - d.FirstSeen < NewDeviceFor && string.IsNullOrWhiteSpace(d.Name) && d.FirstSeen <= now)
            .OrderBy(d => d.FirstSeen).ToList();
        if (fresh.Count == 0) yield break;
        if (fresh.Count > NewDeviceBurst)
        {
            // A burst (a fresh install, a houseful of guests): one alert while it lasts.
            yield return new Candidate("new-device:burst", AlertRules.NewDevice, "warning",
                $"{fresh.Count} new devices on the network", "More than a handful joined in the last day and nobody has named them. Name them on the Devices tab.");
            yield break;
        }
        var routerNames = _router.Last.Clients
            .Select(c => (Mac: DeviceInventory.NormalizeMac(c.Mac), c.Name)).Where(c => c.Mac is not null)
            .GroupBy(c => c.Mac!).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
        foreach (var d in fresh)
        {
            var label = routerNames.TryGetValue(d.Mac, out var rn) && !string.IsNullOrWhiteSpace(rn) ? Cut(rn.Trim(), 60)
                : !string.IsNullOrWhiteSpace(d.Vendor) ? $"a {Cut(d.Vendor!.Trim(), 60)} device" : "an unnamed device";
            yield return new Candidate($"new-device:{DeviceKeys.For(_store, d.Mac)}", AlertRules.NewDevice, "warning",
                $"New device: {label}", $"First seen {d.FirstSeen.ToLocalTime():ddd h:mm tt}. Name it on the Devices tab if you know it.");
        }
    }

    /// <summary>Devices uploading far beyond their usual. Worked out every two minutes: it reads a
    /// week of per-minute speeds.</summary>
    private IReadOnlyList<Candidate> UploadCandidates(DateTimeOffset now)
    {
        if (now - _uploadsAt < TimeSpan.FromMinutes(2) && _uploadsAt != default) return _uploads;
        var t = now.ToUnixTimeSeconds();
        var list = new List<Candidate>();
        var names = _store.Devices().ToDictionary(d => d.Mac, d => d, StringComparer.OrdinalIgnoreCase);
        foreach (var (mac, recent, recentMinutes, baseline, baseMinutes) in
                 _store.UploadBaselines(t - (long)UploadWindow.TotalSeconds, t - 7 * 86400, t - 3600))
        {
            if (recent is not { } up || recentMinutes < UploadWindow.TotalMinutes * 0.8) continue;
            if (baseline is not { } usual || baseMinutes < UploadBaselineMinMinutes) continue;
            if (up < UploadFloorKbps || up < UploadFactor * Math.Max(usual, UploadBaselineFloorKbps)) continue;
            names.TryGetValue(mac, out var row);
            var label = !string.IsNullOrWhiteSpace(row?.Name) ? row!.Name!.Trim()
                : !string.IsNullOrWhiteSpace(row?.Vendor) ? $"A {row!.Vendor!.Trim()} device" : "A device";
            list.Add(new Candidate($"upload:{DeviceKeys.For(_store, mac)}", AlertRules.Upload, "warning",
                $"{Cut(label, 60)} is uploading far more than usual",
                $"{up / 1000:0.#} Mbps for the last {UploadWindow.TotalMinutes:0} minutes; it usually averages {usual / 1000:0.##} Mbps."));
        }
        _uploads = list;
        _uploadsAt = now;
        return list;
    }

    // ---------------------------------------------------------------- views

    /// <summary>The push for the website: every open alert, those cleared in the last two hours,
    /// and the rules.</summary>
    public AlertsPush BuildPush(DateTimeOffset now)
    {
        var t = now.ToUnixTimeSeconds();
        var rows = _store.OpenAlerts().Concat(_store.AlertsClearedSince(t - 7200)).ToList();
        return new AlertsPush { Alerts = [.. rows.Select(Item)], Rules = Rules(now), Complete = true };
    }

    public static AlertItem Item(AlertRow a) => new()
    {
        Id = a.Id, Key = a.Key, Rule = a.Rule, Severity = a.Severity, Title = a.Title, Detail = a.Detail,
        Raised = a.Raised, Cleared = a.Cleared, ClearDetail = a.ClearDetail,
    };

    private static string? Cut(string? s, int max) => s is null ? null : s.Length > max ? s[..max] : s;

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        _stop.Dispose();
    }
}
