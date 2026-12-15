using System.Globalization;
using HomeNetworkMonitor.Database;

namespace HomeNetworkMonitor.Service;

/// <summary>A key machine from Settings: the name everything shows, the host it is checked at
/// (stays home), and the TCP port to try instead of a ping, when one is given.</summary>
public sealed record KeyMachine(string Name, string Host, int? Port)
{
    public string Method => Port is null ? "ping" : "tcp";
}

/// <summary>
/// The Health tab's settings, parsed. Key machines are one per line, "Name = host" (checked by
/// ping) or "Name = host:port" (checked by opening that TCP port - Windows does not answer pings
/// unless its firewall is told to). Data caps are one per line, "WAN name or number = GB".
/// </summary>
public static class HealthSettings
{
    public const string MachinesKey = "health_machines";
    public const string CapsKey = "data_caps";
    public const string CapWarnKey = "data_cap_warn_percent";
    public const string CapResetDayKey = "data_cap_reset_day";

    public const int MaxMachines = 40;
    public const int DefaultWarnPercent = 80;
    public const int DefaultResetDay = 1;

    public static IReadOnlyList<KeyMachine> Machines(Store store) =>
        ParseMachines(store.GetSetting(MachinesKey) ?? "");

    /// <summary>Parses the key machines. Throws <see cref="SettingException"/> naming the line
    /// when one does not read; a name given twice keeps the first.</summary>
    public static IReadOnlyList<KeyMachine> ParseMachines(string text)
    {
        var list = new List<KeyMachine>();
        var lineNo = 0;
        foreach (var raw in Lines(text))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) throw new SettingException($"Key machines, line {lineNo}: write it as Name = host.");
            var name = line[..eq].Trim();
            var target = line[(eq + 1)..].Trim();
            if (name.Length is 0 or > 60) throw new SettingException($"Key machines, line {lineNo}: the name must be 1 to 60 characters.");
            if (target.Length == 0) throw new SettingException($"Key machines, line {lineNo}: no host after the =.");
            var (host, port) = SplitPort(target, lineNo);
            if (host.Length > 253 || host.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@'))
                throw new SettingException($"Key machines, line {lineNo}: \"{host}\" is not a host name or address.");
            if (list.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(new KeyMachine(name, host, port));
            if (list.Count > MaxMachines) throw new SettingException($"Key machines: at most {MaxMachines}.");
        }
        return list;
    }

    private static (string Host, int? Port) SplitPort(string target, int lineNo)
    {
        // [v6]:port, host:port, or a bare host / v4 / v6 address.
        if (target.StartsWith('['))
        {
            var close = target.IndexOf(']');
            if (close < 0) throw new SettingException($"Key machines, line {lineNo}: a [ with no ].");
            var rest = target[(close + 1)..];
            return (target[1..close], rest.StartsWith(':') ? Port(rest[1..], lineNo) : null);
        }
        var colons = target.Count(c => c == ':');
        if (colons == 1)
        {
            var at = target.IndexOf(':');
            return (target[..at], Port(target[(at + 1)..], lineNo));
        }
        return (target, null);
    }

    private static int Port(string text, int lineNo) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535
            ? port
            : throw new SettingException($"Key machines, line {lineNo}: \"{text}\" is not a port from 1 to 65535.");

    /// <summary>The monthly caps: (WAN name or number as written, GB).</summary>
    public static IReadOnlyList<(string Wan, double Gb)> Caps(Store store) =>
        ParseCaps(store.GetSetting(CapsKey) ?? "");

    public static IReadOnlyList<(string Wan, double Gb)> ParseCaps(string text)
    {
        var list = new List<(string, double)>();
        var lineNo = 0;
        foreach (var raw in Lines(text))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) throw new SettingException($"Data caps, line {lineNo}: write it as WAN name or number = GB.");
            var wan = line[..eq].Trim();
            var amount = line[(eq + 1)..].Trim();
            if (amount.EndsWith("GB", StringComparison.OrdinalIgnoreCase)) amount = amount[..^2].Trim();
            if (!double.TryParse(amount, NumberStyles.Float, CultureInfo.InvariantCulture, out var gb) || gb <= 0 || gb > 1_000_000)
                throw new SettingException($"Data caps, line {lineNo}: \"{amount}\" is not a number of gigabytes.");
            list.Add((wan, gb));
        }
        return list;
    }

    /// <summary>The cap for a WAN: a line naming it by number, else by name (any case).</summary>
    public static double? CapFor(IReadOnlyList<(string Wan, double Gb)> caps, int id, string? name)
    {
        foreach (var (wan, gb) in caps)
            if (wan == id.ToString(CultureInfo.InvariantCulture) ||
                string.Equals(wan, $"WAN {id}", StringComparison.OrdinalIgnoreCase)) return gb;
        foreach (var (wan, gb) in caps)
            if (name is not null && string.Equals(wan, name, StringComparison.OrdinalIgnoreCase)) return gb;
        return null;
    }

    public static int WarnPercent(Store store) =>
        int.TryParse(store.GetSetting(CapWarnKey), out var v) && v is >= 1 and <= 100 ? v : DefaultWarnPercent;

    public static int ResetDay(Store store) =>
        int.TryParse(store.GetSetting(CapResetDayKey), out var v) && v is >= 1 and <= 28 ? v : DefaultResetDay;

    /// <summary>The first day of the allowance period that holds <paramref name="today"/>.</summary>
    public static DateOnly PeriodStart(DateOnly today, int resetDay) =>
        today.Day >= resetDay
            ? new DateOnly(today.Year, today.Month, resetDay)
            : new DateOnly(today.Year, today.Month, 1).AddMonths(-1).AddDays(resetDay - 1);

    /// <summary>Checks a value for one of these settings; the settings page calls it through
    /// <see cref="SettingsStore.Clean"/>.</summary>
    public static void Validate(string key, string value)
    {
        switch (key)
        {
            case MachinesKey: ParseMachines(value); break;
            case CapsKey: ParseCaps(value); break;
            case CapWarnKey:
                if (value.Length > 0 && !(int.TryParse(value, out var w) && w is >= 1 and <= 100))
                    throw new SettingException("Data cap warning: a percent from 1 to 100.");
                break;
            case CapResetDayKey:
                if (value.Length > 0 && !(int.TryParse(value, out var d) && d is >= 1 and <= 28))
                    throw new SettingException("Data cap starts on: a day of the month from 1 to 28.");
                break;
        }
    }

    private static string[] Lines(string text) => text.Replace("\r\n", "\n").Split('\n');
}
