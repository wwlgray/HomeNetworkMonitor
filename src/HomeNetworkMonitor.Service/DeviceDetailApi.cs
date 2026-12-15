using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The device panel's data, for one device by its key: its speed right now and its charts from
/// the router's per-client speeds, and its current connections from NetFlow. The home service
/// serves it from /api/device, and the publisher pushes the same thing to the site for the devices
/// someone there is looking at.
///
/// No IP and no MAC leaves here. The device's addresses are read to find its traffic and then
/// dropped; each remote host goes out as its opaque remote key with its company and place.
/// </summary>
public static class DeviceDetailApi
{
    /// <summary>The device's MAC for a device key, or null when no device in the inventory has it.
    /// Real devices only: a legacy stand-in keyed by an IP has no key.</summary>
    public static string? MacFor(Store store, string? deviceKey)
    {
        if (!DeviceDetailLimits.IsDeviceKey(deviceKey)) return null;
        return store.Devices()
            .Where(d => !Store.IsLegacyDeviceKey(d.Mac) && DeviceInventory.NormalizeMac(d.Mac) is not null)
            .Select(d => d.Mac)
            .FirstOrDefault(m => string.Equals(DeviceKeys.For(store, m), deviceKey, StringComparison.Ordinal));
    }

    /// <summary>The detail for one device, or null when the key names no device.</summary>
    public static DeviceDetail? Build(Store store, DeviceInventory inventory, FakeRouterPoller poller, string? deviceKey,
        DateTimeOffset now)
    {
        if (MacFor(store, deviceKey) is not { } mac) return null;
        var device = store.Devices().First(d => d.Mac == mac);
        var t = now.ToUnixTimeSeconds();

        var router = poller.Last;
        var client = router.Ok
            ? router.Clients.FirstOrDefault(c => DeviceInventory.NormalizeMac(c.Mac) == mac)
            : null;

        return new DeviceDetail
        {
            DeviceKey = deviceKey!,
            // The owner's name, else the router's (when the shared-name guard trusts it), else the
            // maker - the same order the devices tab uses.
            Name = !string.IsNullOrWhiteSpace(device.Name) ? device.Name
                : client is not null && inventory.NameOf(client.Ip) is { } routerName ? routerName
                : device.Vendor,
            Vendor = device.Vendor,
            Online = client is not null || device.Online,
            ConnType = string.IsNullOrWhiteSpace(client?.Type) ? null : client!.Type,
            Signal = client?.Signal,
            T = t,
            SpeedT = client is null ? null : router.Updated?.ToUnixTimeSeconds(),
            DownKbps = client?.DownKbps ?? 0,
            UpKbps = client?.UpKbps ?? 0,
            Live = poller.Rates.Live(mac, t - DeviceDetailLimits.LiveSeconds),
            Hour = poller.Rates.Series(mac, t, 3600, DeviceDetailLimits.HourBucket),
            Day = poller.Rates.Series(mac, t, 86400, DeviceDetailLimits.DayBucket),
            Connections = Connections(store, mac, t),
        };
    }

    /// <summary>
    /// The device's connections over the last <see cref="DeviceDetailLimits.ConnectionSeconds"/>,
    /// from the NetFlow minute rows of the addresses it holds. An address another device has
    /// taken since is left out, so a reused DHCP lease does not hand this device someone else's
    /// traffic. One row per remote host, protocol and port; busiest first.
    /// </summary>
    internal static IReadOnlyList<DeviceConnection> Connections(Store store, string mac, long now)
    {
        var ips = store.DeviceIps(mac).Select(i => i.Ip)
            .Where(ip => string.Equals(store.DeviceForIp(ip), mac, StringComparison.OrdinalIgnoreCase))
            .Distinct().ToList();
        if (ips.Count == 0) return [];
        var since = (now - DeviceDetailLimits.ConnectionSeconds) / 60 * 60;
        var names = string.Join(",", ips.Select((_, i) => $"@ip{i}"));
        var args = new List<(string, object?)> { ("@since", since), ("@limit", DeviceDetailLimits.MaxConnections) };
        args.AddRange(ips.Select((ip, i) => ($"@ip{i}", (object?)ip)));
        var rows = store.Query(
            "SELECT x.remote, x.proto, x.rport, SUM(x.up), SUM(x.down), MAX(x.t), " +
            "MAX(r.org), MAX(r.cc), MAX(r.city), MAX(r.country) " +
            "FROM traffic x LEFT JOIN remotes r ON r.ip = x.remote " +
            $"WHERE x.t >= @since AND x.lan IN ({names}) " +
            "GROUP BY x.remote, x.proto, x.rport ORDER BY SUM(x.up) + SUM(x.down) DESC LIMIT @limit", r =>
            {
                var list = new List<(string Address, DeviceConnection Row)>();
                while (r.Read())
                {
                    var proto = r.GetInt32(1);
                    var port = r.GetInt32(2);
                    list.Add((r.GetString(0), new DeviceConnection
                    {
                        RemoteKey = "",
                        Proto = proto,
                        ProtoName = ServiceNames.ProtocolName(proto),
                        Rport = port,
                        Service = ServiceNames.Name(proto, port),
                        UpBytes = r.GetInt64(3),
                        DownBytes = r.GetInt64(4),
                        Last = r.IsDBNull(5) ? null : r.GetInt64(5),
                        Org = r.IsDBNull(6) ? null : r.GetString(6),
                        Cc = r.IsDBNull(7) ? null : r.GetString(7),
                        City = r.IsDBNull(8) ? null : r.GetString(8),
                        CountryName = r.IsDBNull(9) ? null : r.GetString(9),
                    }));
                }
                return list;
            }, [.. args]);
        // Keys are derived after the reader closes: DeviceKeys reads the secret from the store.
        return [.. rows.Select(x => x.Row with { RemoteKey = DeviceKeys.ForRemote(store, x.Address) })];
    }

    /// <summary>One address of one device, for the eye button: "ip" is the address it holds now
    /// (its most recent), "mac" its MAC. Null when the key names no device or it has no IP yet.</summary>
    public static string? Reveal(Store store, string? kind, string? deviceKey)
    {
        if (MacFor(store, deviceKey) is not { } mac) return null;
        return kind switch
        {
            "mac" => FormatMac(mac),
            "ip" => store.DeviceIps(mac).OrderByDescending(i => i.LastSeen).Select(i => i.Ip).FirstOrDefault(),
            _ => null,
        };
    }

    private static string FormatMac(string mac) =>
        DeviceInventory.NormalizeMac(mac) is { Length: 12 } m
            ? string.Join(":", Enumerable.Range(0, 6).Select(i => m.Substring(i * 2, 2)))
            : mac;
}
