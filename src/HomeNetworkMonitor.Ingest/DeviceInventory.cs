using HomeNetworkMonitor.Database;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// The device inventory, keyed by MAC: the owner's names, the vendor from the IEEE OUI list, the
/// IP history, first and last seen, tags, and online/offline state. Port of the name handling in
/// the Python collector (<c>STATE.names</c>, <c>STATE.client_names</c>, <c>name_of</c>) with the
/// shared-name guard kept exactly as it was - see <see cref="NameGuard"/>.
///
/// The router-reported names are NOT stored: they change every poll, and a name that is shared by
/// several IPs must never be shown, so it is filtered at the source (<see cref="ApplyClients"/>)
/// and again at display time (<see cref="NameOf"/>). Only the owner's typed names are persisted.
/// </summary>
public sealed class DeviceInventory
{
    private readonly Store _store;
    private readonly OuiLookup _oui;
    private readonly Dictionary<string, string> _routerNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public DeviceInventory(Store store, OuiLookup? oui = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _oui = oui ?? new OuiLookup();
    }

    /// <summary>
    /// Folds one router client list into the inventory: every client's MAC gets a sighting (and an
    /// IP history entry), the router's trusted names replace the previous poll's, and devices the
    /// router did not report go offline. Clients without a MAC are ignored - the inventory is keyed
    /// by MAC, and a name without one cannot be trusted to belong to a device.
    /// </summary>
    public void ApplyClients(IReadOnlyList<ClientInfo> clients, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(clients);
        var seen = new List<string>();
        foreach (var client in clients)
        {
            var mac = NormalizeMac(client.Mac);
            if (mac is null) continue;
            if (string.IsNullOrWhiteSpace(client.Ip)) continue;
            _store.TouchDevice(mac, client.Ip, now);
            // A legacy stand-in keyed by this IP (the import had no MACs) is this device's past:
            // fold it in, so the owner's name, tags and history land on the real device.
            _store.MergeLegacyDevice(client.Ip, mac);
            var vendor = _oui.Lookup(client.Mac);
            if (vendor is not null) SetVendor(mac, vendor);
            seen.Add(mac);
        }
        _store.MarkOthersOffline(seen);

        lock (_gate)
        {
            _routerNames.Clear();
            foreach (var (ip, name) in NameGuard.TrustedNames(clients))
                _routerNames[ip] = name;
        }
    }

    /// <summary>
    /// Layer 3 of the guard: the name to show for an IP. The owner's name wins; a router name is
    /// shown only when no other IP shares it. Null means show the bare IP.
    /// </summary>
    public string? NameOf(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return null;
        lock (_gate)
        {
            // The owner's names live in the devices table, keyed by MAC; resolve the IP to its
            // device first, then fall through to the guard on the router-reported names.
            var mac = _store.DeviceForIp(ip);
            if (mac is not null)
            {
                var manual = _store.Devices()
                    .FirstOrDefault(d => string.Equals(d.Mac, mac, StringComparison.OrdinalIgnoreCase))?.Name;
                if (!string.IsNullOrWhiteSpace(manual)) return manual!.Trim();
            }
            var emptyManual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            return NameGuard.NameOf(ip, emptyManual, _routerNames);
        }
    }

    /// <summary>The owner's name for a device, or null.</summary>
    public string? ManualName(string mac) =>
        _store.Devices().FirstOrDefault(d => string.Equals(d.Mac, mac, StringComparison.OrdinalIgnoreCase))?.Name;

    /// <summary>Sets or clears a device's owner-typed name.</summary>
    /// <summary>Sets or clears a device's owner-typed name. False when the MAC is unknown.</summary>
    public bool SetName(string mac, string? name) => _store.SetDeviceName(mac, name);

    /// <summary>Sets a device's vendor (from the OUI list, or by hand).</summary>
    public void SetVendor(string mac, string vendor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mac);
        _store.Execute("""
            INSERT INTO devices (mac, vendor, first_seen, last_seen) VALUES (@mac, @vendor, @now, @now)
            ON CONFLICT(mac) DO UPDATE SET vendor = excluded.vendor
            """,
            ("@mac", mac), ("@vendor", vendor.Trim()), ("@now", DateTimeOffset.UtcNow.ToString("O")));
    }

    /// <summary>
    /// Brings a MAC to the inventory's canonical form: upper-case hex, no separators. The OUI list
    /// uses bare six-digit hex; routers report colons, dashes or nothing. Null when the MAC is not
    /// six byte pairs.
    /// </summary>
    public static string? NormalizeMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var digits = new string(mac.Where(c => !char.IsWhiteSpace(c) && c is not ':' and not '-' and not '.').ToArray());
        if (digits.Length != 12) return null;
        foreach (var c in digits)
            if (!Uri.IsHexDigit(c)) return null;
        return digits.ToUpperInvariant();
    }
}