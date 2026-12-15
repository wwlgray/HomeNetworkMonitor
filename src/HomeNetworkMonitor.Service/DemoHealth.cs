using System.Globalization;
using System.Text.Json;
using HomeNetworkMonitor.Database;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The demo run's Health tab: made-up key machines (one of them flaky), a week of their checks, a
/// month of data use, a failover a few hours ago, and a made-up tailnet. Names and hosts here are
/// placeholders; a demo database lives only in that run's own data directory.
/// </summary>
public static class DemoHealth
{
    public const string Machines = "NAS = nas.demo\nOffice PC = office-pc.demo:3389\nPrinter = printer.demo\nCamera hub = cameras.demo";
    public const string Caps = "2 = 50";

    /// <summary>Settings for the demo, unless the run already has its own.</summary>
    public static void SeedSettings(Store store)
    {
        if (store.GetSetting(HealthSettings.MachinesKey) is null) store.SetSetting(HealthSettings.MachinesKey, Machines);
        if (store.GetSetting(HealthSettings.CapsKey) is null) store.SetSetting(HealthSettings.CapsKey, Caps);
    }

    /// <summary>One check: the printer drops out for a few minutes most hours.</summary>
    public static (bool Up, double? RttMs) Check(KeyMachine machine) => Answer(machine.Name, DateTimeOffset.UtcNow);

    private static (bool Up, double? RttMs) Answer(string name, DateTimeOffset at)
    {
        var minute = at.ToUnixTimeSeconds() / 60;
        var seed = (int)(minute * 7919 + name.Length * 104729) & 0x7fffffff;
        var up = name != "Printer" || minute % 60 >= 6;
        return up ? (true, name == "Office PC" ? 2 + seed % 5 : 0.4 + seed % 30 / 10.0) : (false, null);
    }

    /// <summary>A week of checks, every 30 seconds, when the run has none yet.</summary>
    public static void SeedChecks(Store store, DateTimeOffset now)
    {
        var machines = HealthSettings.Machines(store);
        if (machines.Count == 0 || store.MachineLatest(machines[0].Name) is not null) return;
        var end = now.ToUnixTimeSeconds() / 30 * 30;
        var rows = new List<(long, string, bool, double?)>();
        for (var t = end - 7 * 86400; t < end; t += 30)
            foreach (var m in machines)
            {
                var (up, rtt) = Answer(m.Name, DateTimeOffset.FromUnixTimeSeconds(t));
                rows.Add((t, m.Name, up, rtt));
            }
        store.AddMachineChecks(rows);
    }

    /// <summary>A month of data use and a failover four hours ago, when the run has none yet.</summary>
    public static void SeedWans(Store store, WanHealth wans, DateTimeOffset now)
    {
        if (store.LatestWanStates().Count > 0) return;
        var today = wans.LocalDate(now);
        for (var d = 0; d < 31; d++)
        {
            var day = today.AddDays(-d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var weight = 0.6 + (d * 37 % 10) / 10.0;
            store.AddWanUsage(1, day, (long)(18e9 * weight), (long)(2.4e9 * weight));
            store.AddWanUsage(2, day, d % 9 == 0 ? (long)(1.2e9 * weight) : (long)(40e6 * weight), (long)(6e6 * weight));
        }
        var t = now.ToUnixTimeSeconds();
        store.AddWanEvent(t - 6 * 86400, 1, "WAN 1 · Cable", "up", "Connected");
        store.AddWanEvent(t - 6 * 86400, 2, "WAN 2 · LTE backup", "standby", "Standby");
        store.AddWanEvent(t - 4 * 3600, 1, "WAN 1 · Cable", "down", "No cable detected");
        store.AddWanEvent(t - 4 * 3600 + 5, 2, "WAN 2 · LTE backup", "up", "Connected");
        store.AddWanEvent(t - 4 * 3600 + 22 * 60, 1, "WAN 1 · Cable", "up", "Connected");
        store.AddWanEvent(t - 4 * 3600 + 22 * 60 + 5, 2, "WAN 2 · LTE backup", "standby", "Standby");
    }

    /// <summary>What `tailscale status --json` would say, in its shape, with made-up devices.</summary>
    public static string Tailscale()
    {
        var seen = DateTimeOffset.UtcNow.AddHours(-3).ToString("O", CultureInfo.InvariantCulture);
        object Peer(string name, bool online) => new
        {
            HostName = name, DNSName = $"{name}.example-tailnet.ts.net.", OS = "linux", Online = online,
            LastSeen = online ? "0001-01-01T00:00:00Z" : seen,
        };
        return JsonSerializer.Serialize(new
        {
            BackendState = "Running",
            Self = Peer("home-pc", true),
            Peer = new Dictionary<string, object>
            {
                ["k1"] = Peer("phone", true),
                ["k2"] = Peer("laptop", true),
                ["k3"] = Peer("shop-pi", false),
                ["k4"] = Peer("camper-router", false),
            },
        });
    }
}
