using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The site's Health tab: the newest view home pushed (key machines by name, the Tailscale devices
/// by machine name, the WANs and their failover timeline). Process memory only - home pushes it
/// with every 30-second snapshot, so after a restart it is back within half a minute; the
/// history behind it (uptime, data use, the timeline) is kept at home and arrives already worked
/// out. Every list and string is capped on the way in, so a push cannot grow this without bound.
/// </summary>
public static class NetworkHealthLive
{
    public const int MaxMachines = 40;
    public const int MaxStrip = 48;
    public const int MaxPeers = 200;
    public const int MaxWans = 16;
    public const int MaxEvents = 100;

    private static readonly object Gate = new();
    private static (HealthView View, DateTimeOffset At)? _last;

    /// <summary>Keeps a pushed view, capped.</summary>
    public static void Set(HealthView view, DateTimeOffset receivedAt)
    {
        ArgumentNullException.ThrowIfNull(view);
        var clean = view with
        {
            Machines = [.. view.Machines.Where(m => !string.IsNullOrWhiteSpace(m.Name)).Take(MaxMachines).Select(m => m with
            {
                Name = Cut(m.Name, 60)!, Method = Cut(m.Method, 10), Strip = [.. m.Strip.Take(MaxStrip)],
            })],
            Tailscale = view.Tailscale is { } t ? t with
            {
                Error = Cut(t.Error, 200),
                Peers = [.. t.Peers.Where(p => !string.IsNullOrWhiteSpace(p.Name)).Take(MaxPeers).Select(p => p with { Name = Cut(p.Name, 60)! })],
            } : null,
            Wans = [.. view.Wans.Take(MaxWans).Select(w => w with
            {
                Name = Cut(w.Name, 60)!, State = Cut(w.State, 12)!, Status = Cut(w.Status, 120), PeriodStart = Cut(w.PeriodStart, 10),
            })],
            WanEvents = [.. view.WanEvents.Take(MaxEvents).Select(e => e with
            {
                Name = Cut(e.Name, 60)!, From = Cut(e.From, 12), To = Cut(e.To, 12)!, Detail = Cut(e.Detail, 120),
            })],
            UsageSource = Cut(view.UsageSource, 10),
        };
        lock (Gate) _last = (clean, receivedAt);
    }

    /// <summary>The newest view and when it arrived, or null before the first push.</summary>
    public static (HealthView View, DateTimeOffset At)? Get()
    {
        lock (Gate) return _last;
    }

    /// <summary>Forgets the view (tests).</summary>
    public static void Reset()
    {
        lock (Gate) _last = null;
    }

    private static string? Cut(string? s, int max) => s is null ? null : s.Length > max ? s[..max] : s;
}
