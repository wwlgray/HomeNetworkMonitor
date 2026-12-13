using System.Reflection;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// MAC address to vendor, from the IEEE registration authority's OUI list (assets/oui.txt,
/// bundled with the service). The list is roughly 26k lines of " hexadecimal MAC prefix TAB
/// vendor name"; it is parsed once, lazily, into a dictionary keyed by the six-digit prefix.
///
/// The file is a snapshot of the IEEE list and is never modified at runtime - a new vendor shows
/// up when the file is refreshed, not silently. Lookup of an unknown prefix returns null: the
/// inventory shows the MAC, never a guess.
/// </summary>
public sealed class OuiLookup
{
    private readonly Dictionary<string, string> _vendors;

    public OuiLookup()
    {
        _vendors = LoadBundled();
    }

    /// <summary>Builds a lookup from an already-parsed table. For tests.</summary>
    public OuiLookup(IDictionary<string, string> vendors)
    {
        ArgumentNullException.ThrowIfNull(vendors);
        _vendors = new Dictionary<string, string>(vendors, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The vendor for a MAC, or null when the prefix is not in the list. Accepts any common
    /// formatting (colons, dashes, spaces, lower case); unparseable MACs yield null.
    /// </summary>
    public string? Lookup(string? mac)
    {
        var normalized = DeviceInventory.NormalizeMac(mac);
        if (normalized is null || normalized.Length < 6) return null;
        return _vendors.GetValueOrDefault(normalized[..6]);
    }

    /// <summary>How many prefixes the list covers. Shown on the health page.</summary>
    public int Count => _vendors.Count;

    private static Dictionary<string, string> LoadBundled()
    {
        // The file ships next to the assembly: the csproj copies assets/oui.txt to the output.
        var path = Path.Combine(AppContext.BaseDirectory, "oui.txt");
        if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return Parse(File.ReadLines(path));
    }

    /// <summary>Parses "prefix&lt;tab&gt;name" lines. Blank lines and comments are skipped.</summary>
    public static Dictionary<string, string> Parse(IEnumerable<string> lines)
    {
        var vendors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            var prefix = line[..tab].Trim();
            var name = line[(tab + 1)..].Trim();
            if (prefix.Length != 6) continue;
            var valid = true;
            foreach (var c in prefix)
                if (!Uri.IsHexDigit(c)) { valid = false; break; }
            if (!valid || name.Length == 0) continue;
            vendors[prefix.ToUpperInvariant()] = name;
        }
        return vendors;
    }
}