namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// The shared-name guard, port of the three layers in the Python collector that keep an
/// untrustworthy device name off the page:
///
///   1. the backend (peplink.py / unifi.py) drops a name the router reports for more than one IP
///      before it ever reaches the state;
///   2. the inventory keeps manual names separate from router-reported ones;
///   3. <see cref="NameOf"/> - the last line - refuses a router name that is shared, so a name can
///      never reach a page by another route.
///
/// Why a shared name cannot be trusted: a repeater in repeater mode rewrites client MACs, so the
/// router attaches one device's name to many unrelated IPs. Showing that name on ten devices is
/// worse than showing ten bare IPs. A name the owner typed by hand is always trusted - it is a
/// statement about the device, not an observation about the MAC.
/// </summary>
public static class NameGuard
{
    /// <summary>
    /// Layer 1: the names that appear for more than one client in a router's client list. These
    /// are dropped; everything else may be kept. Port of the <c>shared</c> set in peplink.py.
    /// </summary>
    public static HashSet<string> SharedNames(IEnumerable<ClientInfo> clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in clients)
        {
            if (string.IsNullOrWhiteSpace(client.Name)) continue;
            counts[client.Name.Trim()] = counts.GetValueOrDefault(client.Name.Trim()) + 1;
        }
        return counts.Where(pair => pair.Value > 1).Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Layer 1 applied: the IP to trusted-name map a backend may publish. A client whose name is
    /// shared by any other client contributes nothing.
    /// </summary>
    public static IReadOnlyDictionary<string, string> TrustedNames(IEnumerable<ClientInfo> clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        var shared = SharedNames(clients);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in clients)
        {
            if (string.IsNullOrWhiteSpace(client.Ip)) continue;
            if (string.IsNullOrWhiteSpace(client.Name)) continue;
            var name = client.Name.Trim();
            if (shared.Contains(name)) continue;
            names[client.Ip] = name;
        }
        return names;
    }

    /// <summary>
    /// Layer 3: the name to show for an IP, or null when the bare IP should be shown. A manual
    /// name always wins. A router name is shown only when no other IP shares it.
    /// </summary>
    /// <param name="ip">The LAN IP to look up.</param>
    /// <param name="manualNames">Names the owner typed (the inventory's name column).</param>
    /// <param name="routerNames">Names the router reported, IP to name.</param>
    public static string? NameOf(string? ip, IReadOnlyDictionary<string, string> manualNames,
                                 IReadOnlyDictionary<string, string> routerNames)
    {
        if (string.IsNullOrWhiteSpace(ip)) return null;
        if (manualNames.TryGetValue(ip, out var manual) && !string.IsNullOrWhiteSpace(manual)) return manual.Trim();
        if (routerNames.TryGetValue(ip, out var router) && !string.IsNullOrWhiteSpace(router))
        {
            var name = router.Trim();
            var shared = routerNames.Count(pair =>
                !string.IsNullOrWhiteSpace(pair.Value) &&
                string.Equals(pair.Value.Trim(), name, StringComparison.OrdinalIgnoreCase)) > 1;
            return shared ? null : name;
        }
        return null;
    }
}