using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// Checks the key machines from Settings every 30 seconds - a ping, or a TCP connect when the line
/// names a port - and stores each answer (up or down, and how fast) by the machine's name. The
/// host is read from Settings at every round and never stored with the checks. A check that fails
/// in any way is "down"; errors never stop the loop.
/// </summary>
public sealed class MachineChecker : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>How long one check may take before it counts as down.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly Store _store;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private Func<KeyMachine, (bool Up, double? RttMs)>? _fake;
    private long _lastPrune;

    public MachineChecker(Store store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Demo mode: the generator answers for every machine.</summary>
    public void UseFake(Func<KeyMachine, (bool Up, double? RttMs)> fake) => _fake = fake;

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    private async Task LoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            try { await CheckOnceAsync(started, cancellation); }
            catch (OperationCanceledException) { break; }
            catch { /* the next round tries again */ }
            var wait = started + Interval - DateTimeOffset.UtcNow;
            try { if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellation); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One round: every machine at once. Internal so the tests can drive it.</summary>
    internal async Task CheckOnceAsync(DateTimeOffset now, CancellationToken cancellation = default)
    {
        IReadOnlyList<KeyMachine> machines;
        try { machines = HealthSettings.Machines(_store); }
        catch (SettingException) { return; } // saved before validation existed; the page shows it
        if (machines.Count == 0) return;
        var results = await Task.WhenAll(machines.Select(async m =>
        {
            var (up, rtt) = _fake is { } fake ? fake(m) : await CheckAsync(m, cancellation);
            return (m.Name, up, rtt);
        }));
        var t = now.ToUnixTimeSeconds();
        _store.AddMachineChecks(t, results);
        if (t - _lastPrune >= 3600)
        {
            _lastPrune = t;
            _store.PruneMachineChecks(t - (long)Store.MachineCheckRetention.TotalSeconds);
        }
    }

    /// <summary>Pings the host, or opens the TCP port when there is one.</summary>
    public static async Task<(bool Up, double? RttMs)> CheckAsync(KeyMachine machine, CancellationToken cancellation = default)
    {
        try
        {
            if (machine.Port is { } port)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(Timeout);
                using var client = new TcpClient();
                var watch = Stopwatch.StartNew();
                await client.ConnectAsync(machine.Host, port, timeout.Token);
                return (true, Math.Round(watch.Elapsed.TotalMilliseconds, 1));
            }
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(machine.Host, (int)Timeout.TotalMilliseconds);
            return reply.Status == IPStatus.Success ? (true, reply.RoundtripTime) : (false, null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return (false, null); // timed out
        }
        catch (Exception ex) when (ex is SocketException or PingException or ArgumentException or InvalidOperationException)
        {
            return (false, null);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        _stop.Dispose();
    }
}

/// <summary>
/// Reads `tailscale status --json` on this machine every minute: which devices on the tailnet are
/// online. Only their machine names leave this class - never a Tailscale address.
/// </summary>
public sealed class TailscaleReader : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(15);

    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private Task? _loop;
    private Func<string>? _fake;
    private TailscaleHealth? _last;

    /// <summary>Told once when reading fails, and again only when the reason changes, so the
    /// Application log says why the Health tab's Tailscale panel shows an error.</summary>
    public Action<string>? OnWarning { get; set; }

    private string? _warnedError;

    /// <summary>Demo mode: the generator writes the JSON `tailscale status --json` would.</summary>
    public void UseFake(Func<string> fakeJson) => _fake = fakeJson;

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    /// <summary>The last reading, or null before the first.</summary>
    public TailscaleHealth? Last { get { lock (_gate) return _last; } }

    private async Task LoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            await ReadOnceAsync(cancellation);
            try { await Task.Delay(Interval, cancellation); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal async Task ReadOnceAsync(CancellationToken cancellation = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        TailscaleHealth result;
        string? output = null;
        try
        {
            output = _fake is { } fake ? fake() : await RunAsync(cancellation);
            result = Parse(output) with { Checked = now };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
        catch (JsonException)
        {
            // The CLI answered, but not with JSON (an old version, a "logged out" notice).
            var text = (output ?? "").Trim().ReplaceLineEndings(" ");
            result = new TailscaleHealth
            {
                Ok = false, Checked = now,
                Error = $"tailscale status did not answer with JSON: {(text.Length > 120 ? text[..120] + "…" : text.Length == 0 ? "no output" : text)}",
            };
        }
        catch (Exception ex)
        {
            var message = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message;
            result = new TailscaleHealth { Ok = false, Error = message, Checked = now };
        }
        lock (_gate) _last = result;
        if (!result.Ok && result.Error != _warnedError)
            OnWarning?.Invoke($"Tailscale could not be read (the Health tab shows this): {result.Error} Command: \"{ExePath()}\" status --json");
        _warnedError = result.Ok ? null : result.Error;
    }

    /// <summary>Where the CLI is: the default install folder, else whatever is on the PATH.</summary>
    public static string ExePath()
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        return File.Exists(installed) ? installed : "tailscale";
    }

    private static async Task<string> RunAsync(CancellationToken cancellation)
    {
        var info = new ProcessStartInfo(ExePath(), "status --json")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("tailscale did not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(RunTimeout);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { /* already gone */ }
            throw new TimeoutException("tailscale status did not answer within 15 seconds.");
        }
        if (process.ExitCode != 0)
        {
            var text = (await error).Trim();
            throw new InvalidOperationException($"tailscale status failed ({process.ExitCode}): {(text.Length > 0 ? text : "no message")}");
        }
        return await output;
    }

    /// <summary>
    /// Reads the CLI's JSON: <c>Self</c> and the <c>Peer</c> map, each with <c>DNSName</c>,
    /// <c>HostName</c>, <c>Online</c> and <c>LastSeen</c> (checked against tailscale's own output on
    /// the home machine, 2026-12-14). The name is the first label of the MagicDNS name, which is unique
    /// on the tailnet; the OS host name stands in when there is none. Addresses are not read.
    /// </summary>
    public static TailscaleHealth Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var backend = root.TryGetProperty("BackendState", out var b) ? b.GetString() : null;
        if (backend is not null && backend != "Running")
            return new TailscaleHealth { Ok = false, Error = $"Tailscale is not running here ({backend})." };
        var peers = new List<TailscalePeerView>();
        if (root.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object && Peer(self, true) is { } me)
            peers.Add(me);
        if (root.TryGetProperty("Peer", out var map) && map.ValueKind == JsonValueKind.Object)
            foreach (var p in map.EnumerateObject())
                if (Peer(p.Value, false) is { } peer) peers.Add(peer);
        var ordered = peers.OrderByDescending(p => p.Online).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new TailscaleHealth { Ok = true, Online = ordered.Count(p => p.Online), Total = ordered.Count, Peers = ordered };
    }

    private static TailscalePeerView? Peer(JsonElement e, bool self)
    {
        string? Str(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var dns = Str("DNSName")?.TrimEnd('.');
        var name = !string.IsNullOrWhiteSpace(dns) ? dns.Split('.')[0] : Str("HostName");
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Length > 60 ? name[..60] : name;
        var online = e.TryGetProperty("Online", out var o) && o.ValueKind == JsonValueKind.True;
        long? lastSeen = null;
        if (!online && DateTimeOffset.TryParse(Str("LastSeen"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var seen) && seen.Year >= 2000)
            lastSeen = seen.ToUnixTimeSeconds();
        return new TailscalePeerView { Name = name, Online = online || self, Self = self, LastSeen = lastSeen };
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        _stop.Dispose();
    }
}

/// <summary>
/// Each good router poll, folded into the WAN side of the Health tab: the bytes each WAN moved
/// (from the interface counters' deltas) added to today's total, and a row in the failover
/// timeline whenever a WAN's state changes. The state is the router's own: its LED - green up,
/// red down, grey or a disabled WAN disabled, anything else standby.
/// </summary>
public sealed class WanHealth(Store store, TimeZoneInfo? zone = null)
{
    /// <summary>A gap between polls longer than this adds no bytes from rates (demo only).</summary>
    private static readonly TimeSpan MaxRateGap = TimeSpan.FromMinutes(2);

    private readonly TimeZoneInfo _zone = zone ?? TimeZoneInfo.Local;
    private readonly object _gate = new();
    private Dictionary<int, (string State, long T)>? _states;
    private DateTimeOffset? _lastAt;
    private long _lastPrune;

    /// <summary>Demo mode: the generator has rates but no counters, so add up rate × time.</summary>
    public bool CountRates { get; set; }

    /// <summary>"snmp" once a counter delta has been counted, "rates" in demo mode, else null.</summary>
    public string? Source { get; private set; }

    public static string Classify(WanStatus wan)
    {
        if (wan.Enable == false) return "disabled";
        return (wan.Led ?? "").ToLowerInvariant() switch
        {
            "green" => "up",
            "red" => "down",
            "gray" or "grey" or "off" => "disabled",
            _ => "standby",
        };
    }

    public string LocalDay(DateTimeOffset at) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, _zone).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public DateOnly LocalDate(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, _zone).DateTime);

    public void Record(IReadOnlyList<WanStatus> wans, DateTimeOffset now)
    {
        lock (_gate)
        {
            var day = LocalDay(now);
            var dt = _lastAt is { } last ? now - last : TimeSpan.Zero;
            _lastAt = now;
            foreach (var wan in wans)
            {
                long down = 0, up = 0;
                if (wan.DeltaDownBytes is not null || wan.DeltaUpBytes is not null)
                {
                    down = wan.DeltaDownBytes ?? 0;
                    up = wan.DeltaUpBytes ?? 0;
                    Source = "snmp";
                }
                else if (CountRates && dt > TimeSpan.Zero && dt <= MaxRateGap)
                {
                    down = (long)(wan.DownKbps * 1000 / 8 * dt.TotalSeconds);
                    up = (long)(wan.UpKbps * 1000 / 8 * dt.TotalSeconds);
                    Source ??= "rates";
                }
                store.AddWanUsage(wan.Id, day, down, up);
            }

            _states ??= new Dictionary<int, (string, long)>(store.LatestWanStates());
            var t = now.ToUnixTimeSeconds();
            foreach (var wan in wans)
            {
                var state = Classify(wan);
                if (_states.TryGetValue(wan.Id, out var known) && known.State == state) continue;
                var name = wan.Name ?? $"WAN {wan.Id}";
                store.AddWanEvent(t, wan.Id, name, state, wan.Status is { Length: > 0 } s ? (s.Length > 120 ? s[..120] : s) : null);
                _states[wan.Id] = (state, t);
            }

            if (t - _lastPrune >= 3600)
            {
                _lastPrune = t;
                store.PruneWanEvents(t - (long)Store.WanEventRetention.TotalSeconds);
                store.PruneWanUsage(LocalDate(now).AddDays(-Store.WanUsageRetentionDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
        }
    }

    /// <summary>The state each WAN is in, and since when, from the timeline.</summary>
    public IReadOnlyDictionary<int, (string State, long T)> States()
    {
        lock (_gate) return new Dictionary<int, (string, long)>(_states ?? new Dictionary<int, (string, long)>(store.LatestWanStates()));
    }
}

/// <summary>Puts the Health tab together from the checks, Tailscale and the router.</summary>
public sealed class HealthReport(Store store, FakeRouterPoller router, TailscaleReader tailscale)
{
    /// <summary>The timeline the tab shows.</summary>
    public static readonly TimeSpan TimelineSpan = TimeSpan.FromDays(7);
    public const int TimelineLimit = 100;
    public const int StripSlots = 48;
    public const int StripSeconds = 1800;

    public HealthView Build(DateTimeOffset now)
    {
        var t = now.ToUnixTimeSeconds();
        var machines = new List<MachineHealth>();
        IReadOnlyList<KeyMachine> keyMachines;
        try { keyMachines = HealthSettings.Machines(store); } catch (SettingException) { keyMachines = []; }
        foreach (var m in keyMachines)
        {
            var latest = store.MachineLatest(m.Name);
            var day = store.MachineUptime(m.Name, t - 86400);
            var week = store.MachineUptime(m.Name, t - 7 * 86400);
            var stripStart = (t / StripSeconds - (StripSlots - 1)) * StripSeconds;
            var buckets = store.MachineStrip(m.Name, stripStart, StripSeconds).ToDictionary(b => b.T, b => b.Share);
            var strip = Enumerable.Range(0, StripSlots)
                .Select(i => buckets.TryGetValue(stripStart + (long)i * StripSeconds, out var share) ? (double?)Math.Round(share, 3) : null)
                .ToList();
            machines.Add(new MachineHealth
            {
                Name = m.Name, Method = m.Method,
                Up = latest?.Up, RttMs = latest?.RttMs, Checked = latest?.T, Since = latest?.Since,
                Uptime24h = day.Share is { } d ? Math.Round(d * 100, 2) : null,
                Uptime7d = week.Share is { } w ? Math.Round(w * 100, 2) : null,
                Strip = strip,
            });
        }

        var wanHealth = router.Wans;
        var today = wanHealth.LocalDate(now);
        var resetDay = HealthSettings.ResetDay(store);
        var periodStart = HealthSettings.PeriodStart(today, resetDay);
        var todayText = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var periodText = periodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var usageToday = store.WanUsage(todayText, todayText);
        var usagePeriod = store.WanUsage(periodText, todayText);
        IReadOnlyList<(string Wan, double Gb)> caps;
        try { caps = HealthSettings.Caps(store); } catch (SettingException) { caps = []; }
        var states = wanHealth.States();
        var state = router.Last;
        var wans = state.Ok
            ? state.Wan.Select(w =>
            {
                var name = w.Name ?? $"WAN {w.Id}";
                usageToday.TryGetValue(w.Id, out var day);
                usagePeriod.TryGetValue(w.Id, out var period);
                var cap = HealthSettings.CapFor(caps, w.Id, w.Name);
                return new WanHealthView
                {
                    Id = w.Id, Name = name, State = WanHealth.Classify(w), Status = w.Status,
                    Since = states.TryGetValue(w.Id, out var s) ? s.T : null,
                    TodayDownBytes = day.Down, TodayUpBytes = day.Up,
                    PeriodDownBytes = period.Down, PeriodUpBytes = period.Up, PeriodStart = periodText,
                    CapGb = cap,
                    CapUsedPercent = cap is { } gb ? Math.Round((period.Down + period.Up) / (gb * 1e9) * 100, 1) : null,
                };
            }).ToList()
            : [];

        var events = store.WanEvents(t - (long)TimelineSpan.TotalSeconds, TimelineLimit);
        var timeline = events.Select((e, i) => new WanEventView
        {
            T = e.T, Wan = e.WanId, Name = e.Name, To = e.State, Detail = e.Detail,
            // The state before: the next older entry for the same WAN in the list, else the store.
            From = events.Skip(i + 1).FirstOrDefault(o => o.WanId == e.WanId) is { Name: not null } older
                ? older.State : store.WanStateBefore(e.WanId, e.T),
        }).ToList();

        return new HealthView
        {
            T = t, Machines = machines, Tailscale = tailscale.Last, Wans = wans, WanEvents = timeline,
            UsageSource = wanHealth.Source, CapWarnPercent = HealthSettings.WarnPercent(store), CapResetDay = resetDay,
        };
    }
}
