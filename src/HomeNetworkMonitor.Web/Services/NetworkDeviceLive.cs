using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The site's device panel: which devices someone is looking at, and the newest detail home sent
/// for each. Process memory only - the detail is a view, not history, like the near-live link.
/// When the panel asks for a device, its key stays on the watch list for <see cref="ViewerFor"/>;
/// every push answer names the keys on the list, and home pushes their detail every few seconds
/// while they stay on it. Nothing here is an address: devices go by their opaque key and remote
/// hosts by their opaque remote key.
/// </summary>
public static class NetworkDeviceLive
{
    /// <summary>How long one ask keeps a device on the watch list. The panel asks every five
    /// seconds.</summary>
    public static readonly TimeSpan ViewerFor = TimeSpan.FromSeconds(20);

    /// <summary>How long a received detail is kept after its device leaves the watch list.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, DateTimeOffset> Watched = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (DeviceDetail Detail, DateTimeOffset At)> Details = new(StringComparer.Ordinal);

    /// <summary>Someone has this device's panel open. Malformed keys are ignored; the list is
    /// capped at <see cref="DeviceDetailLimits.MaxDevicesPerPush"/>, newest asks first.</summary>
    public static void MarkViewed(string key, DateTimeOffset now)
    {
        if (!DeviceDetailLimits.IsDeviceKey(key)) return;
        lock (Gate)
        {
            Watched[key] = now + ViewerFor;
            foreach (var stale in Watched.Where(w => w.Value <= now).Select(w => w.Key).ToList()) Watched.Remove(stale);
            foreach (var extra in Watched.OrderByDescending(w => w.Value).Skip(DeviceDetailLimits.MaxDevicesPerPush).Select(w => w.Key).ToList())
                Watched.Remove(extra);
        }
    }

    /// <summary>The keys someone is looking at right now, for the push answer.</summary>
    public static IReadOnlyList<string> Viewers(DateTimeOffset now)
    {
        lock (Gate)
            return [.. Watched.Where(w => w.Value > now).OrderByDescending(w => w.Value).Select(w => w.Key)
                .Take(DeviceDetailLimits.MaxDevicesPerPush)];
    }

    /// <summary>Keeps one device push's details. Only keys on the watch list are kept (home
    /// answers what it was asked, nothing else), and the oldest details are dropped.</summary>
    public static int Add(IEnumerable<DeviceDetail> details, DateTimeOffset now)
    {
        var kept = 0;
        lock (Gate)
        {
            foreach (var d in details.Take(DeviceDetailLimits.MaxDevicesPerPush))
            {
                if (!DeviceDetailLimits.IsDeviceKey(d.DeviceKey) || !Watched.ContainsKey(d.DeviceKey)) continue;
                Details[d.DeviceKey] = (d, now);
                kept++;
            }
            foreach (var old in Details.Where(x => now - x.Value.At > KeepFor).Select(x => x.Key).ToList()) Details.Remove(old);
        }
        return kept;
    }

    /// <summary>The newest detail home sent for this device, and when it arrived.</summary>
    public static (DeviceDetail Detail, DateTimeOffset At)? Get(string key)
    {
        lock (Gate) return Details.TryGetValue(key, out var hit) ? hit : null;
    }

    /// <summary>For the tests: forget everything.</summary>
    public static void Reset()
    {
        lock (Gate) { Watched.Clear(); Details.Clear(); }
    }
}
