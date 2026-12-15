using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// Reads airOS 8's <c>status.cgi</c> into two <see cref="RadioSample"/>s: the radio polled
/// ("local") and the far end as it reports it ("remote"). The field names are airOS 8's own, as a
/// Loco5AC answers (see the test fixture). airOS reports capacity and throughput in kbps,
/// distance in metres, and rates as an MCS index and a stream count - shown as reported, not
/// turned into a rate the radio never gave.
/// </summary>
public static class AirOsStatus
{
    public const string SourceHttp = "airos";
    public const string SourceSnmp = "snmp";

    public static (RadioSample Local, RadioSample? Remote) Parse(JsonElement root, string radio, long t)
    {
        var wireless = Get(root, "wireless");
        var sta = Get(wireless, "sta") is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() > 0
            ? list[0] : default;
        var remote = Get(sta, "remote");

        // airOS names the link's two directions from the access point's side: dl is AP -> station,
        // ul is station -> AP. What each end receives follows from which end this radio is.
        var isAp = (Str(wireless, "mode") ?? "").StartsWith("ap", StringComparison.OrdinalIgnoreCase);
        var (localRx, remoteRx) = isAp ? ("ul", "dl") : ("dl", "ul");
        var polling = Get(wireless, "polling");
        var airmax = Get(sta, "airmax");
        double? Capacity(string dir) => Num(polling, $"{dir}_capacity") ?? Num(airmax, $"{dir}_capacity");

        var freq = Int(wireless, "frequency");
        var chan = Int(wireless, "chanbw");
        var distance = Metres(Int(sta, "distance")) ?? Metres(Int(wireless, "distance"));
        var throughput = Get(wireless, "throughput");

        var local = new RadioSample(t, radio, "local", SourceHttp,
            SignalDbm: Num(sta, "signal"),
            NoiseDbm: Num(wireless, "noisef") ?? Num(sta, "noisefloor"),
            LinkScore: Num(sta, $"{localRx}_linkscore"),
            CapacityKbps: Capacity(localRx),
            RxKbps: Num(throughput, "rx"),
            TxKbps: Num(throughput, "tx"),
            TxRate: Mcs(Int(sta, "tx_idx"), Int(sta, "tx_nss")),
            RxRate: Mcs(Int(sta, "rx_idx"), Int(sta, "rx_nss")),
            FrequencyMhz: freq, ChannelMhz: chan, DistanceM: distance,
            UptimeS: Long(Get(root, "host"), "uptime"),
            EthMbps: EthernetSpeed(Get(root, "interfaces")));

        if (remote.ValueKind != JsonValueKind.Object) return (local, null);
        var remoteSample = new RadioSample(t, radio, "remote", SourceHttp,
            SignalDbm: Num(remote, "signal"),
            NoiseDbm: Num(remote, "noisefloor"),
            LinkScore: Num(sta, $"{remoteRx}_linkscore"),
            CapacityKbps: Capacity(remoteRx),
            RxKbps: Num(remote, "rx_throughput"),
            TxKbps: Num(remote, "tx_throughput"),
            // The far end sends what this end receives, and receives what this end sends.
            TxRate: local.RxRate, RxRate: local.TxRate,
            FrequencyMhz: freq, ChannelMhz: chan, DistanceM: Metres(Int(remote, "distance")) ?? distance,
            UptimeS: Long(remote, "uptime"),
            EthMbps: EthernetSpeed(Get(remote, "ethlist")));
        return (local, remoteSample);
    }

    /// <summary>
    /// The link's details for the PTP Link tab: model, firmware, modes, TX power, CINR, CPU, bytes,
    /// cable length, SSID and air time - only fields airOS 8 names in status.cgi (see the test
    /// fixture), null where absent. The far end's come from what this radio reports about it, so
    /// it has fewer (no CPU, network mode or TX power). Both MACs are kept for home's reveal eye.
    /// </summary>
    public static RadioInfo Info(JsonElement root, string radio, long t)
    {
        var host = Get(root, "host");
        var wireless = Get(root, "wireless");
        var sta = Get(wireless, "sta") is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() > 0
            ? list[0] : default;
        var remote = Get(sta, "remote");
        var airmax = Get(sta, "airmax");
        var stats = Get(sta, "stats");
        long? sent = Long(stats, "tx_bytes"), received = Long(stats, "rx_bytes");
        // What each end receives, named from the access point's side: dl is AP -> station.
        var isAp = (Str(wireless, "mode") ?? "").StartsWith("ap", StringComparison.OrdinalIgnoreCase);
        var localRx = isAp ? "ul" : "dl";
        return new RadioInfo
        {
            Radio = radio, T = t,
            Ssid = Str(wireless, "essid"),
            AirtimePercent = Num(Get(wireless, "polling"), "use"),
            Local = new RadioEndInfo
            {
                Model = Str(host, "devmodel"), Firmware = Str(host, "fwversion"), NetworkMode = Str(host, "netrole"),
                WirelessMode = Str(wireless, "mode"), TxPowerDbm = Num(wireless, "txpower"),
                CinrDb = Num(Get(airmax, "rx"), "cinr"), CpuPercent = Num(host, "cpuload"),
                MemoryPercent = Memory(host),
                Security = Str(wireless, "security"),
                ChainDbm = Chains(sta),
                ExpectedRxRate = Int(sta, $"{localRx}_rate_expect") is { } localExpect ? $"MCS {localExpect}" : null,
                LatencyMs = Num(sta, "tx_latency"),
                TxBytes = sent, RxBytes = received,
                CableLengthM = CableLength(Get(root, "interfaces")),
                CableSnrDb = CableSnr(Get(root, "interfaces")),
                Mac = Interface(Get(root, "interfaces"), "ath") is { } ath ? Str(ath, "hwaddr") : null,
            },
            Remote = remote.ValueKind != JsonValueKind.Object ? null : new RadioEndInfo
            {
                Model = Str(remote, "platform"), Firmware = Str(remote, "version"), WirelessMode = Str(remote, "mode"),
                NetworkMode = Str(remote, "netrole"), TxPowerDbm = Num(remote, "tx_power"),
                CpuPercent = Num(remote, "cpuload"), MemoryPercent = Memory(remote),
                CinrDb = Num(Get(airmax, "tx"), "cinr"),
                ChainDbm = Chains(remote),
                // No expected rate for the far end: the downlink figure (dl_rate_expect) did not match what
                // the radio's own page shows for it on a live link (4 against 8x), so it is left out.
                // The far end sends what this end receives.
                TxBytes = received, RxBytes = sent,
                CableLengthM = CableLength(Get(remote, "ethlist")),
                CableSnrDb = CableSnr(Get(remote, "ethlist")),
                Mac = Str(sta, "mac"),
            },
        };
    }

    /// <summary>Memory in use, percent: (total - free) / total, as the radio's page shows it.</summary>
    private static double? Memory(JsonElement e) =>
        Num(e, "totalram") is { } total and > 0 && Num(e, "freeram") is { } free
            ? Math.Round((total - free) / total * 100, 1) : null;

    /// <summary>Each receive chain's signal in dBm. airOS gives chainrssi per chain and rssi/signal
    /// for the sum; the radio's page turns an RSSI into dBm by the same offset (signal - rssi), so
    /// the chains do too. Chains reading 0 are not fitted (a third, unused chain).</summary>
    private static IReadOnlyList<double>? Chains(JsonElement end)
    {
        if (Get(end, "chainrssi") is not { ValueKind: JsonValueKind.Array } chains) return null;
        if (Num(end, "signal") is not { } signal || Num(end, "rssi") is not { } rssi) return null;
        var list = chains.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Number && c.GetDouble() > 0)
            .Select(c => c.GetDouble() + (signal - rssi)).ToList();
        return list.Count > 0 ? list : null;
    }

    /// <summary>The plugged-in Ethernet port's weakest pair SNR, dB.</summary>
    private static double? CableSnr(JsonElement interfaces)
    {
        if (interfaces.ValueKind != JsonValueKind.Array) return null;
        foreach (var i in interfaces.EnumerateArray())
        {
            if (!(Str(i, "ifname") ?? "").StartsWith("eth", StringComparison.Ordinal)) continue;
            var status = Get(i, "status").ValueKind == JsonValueKind.Object ? Get(i, "status") : i;
            if (Bool(status, "plugged") == false) continue;
            if (Get(status, "snr") is { ValueKind: JsonValueKind.Array } snr)
            {
                var pairs = snr.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Number && p.GetDouble() > 0).Select(p => p.GetDouble()).ToList();
                if (pairs.Count > 0) return pairs.Min();
            }
        }
        return null;
    }

    private static JsonElement? Interface(JsonElement interfaces, string prefix)
    {
        if (interfaces.ValueKind != JsonValueKind.Array) return null;
        foreach (var i in interfaces.EnumerateArray())
            if ((Str(i, "ifname") ?? "").StartsWith(prefix, StringComparison.Ordinal)) return i;
        return null;
    }

    /// <summary>The plugged-in Ethernet port's cable length, metres, as the radio measures it.</summary>
    private static int? CableLength(JsonElement interfaces)
    {
        if (interfaces.ValueKind != JsonValueKind.Array) return null;
        foreach (var i in interfaces.EnumerateArray())
        {
            if (!(Str(i, "ifname") ?? "").StartsWith("eth", StringComparison.Ordinal)) continue;
            var status = Get(i, "status").ValueKind == JsonValueKind.Object ? Get(i, "status") : i;
            if (Bool(status, "plugged") == false) continue;
            if (Int(status, "cable_len") is { } length) return length;
        }
        return null;
    }

    /// <summary>The first wired port's speed: the radio's eth0, plugged in. 100 means a cable or
    /// a switch port is holding the link back.</summary>
    private static int? EthernetSpeed(JsonElement interfaces)
    {
        if (interfaces.ValueKind != JsonValueKind.Array) return null;
        foreach (var i in interfaces.EnumerateArray())
        {
            if (!(Str(i, "ifname") ?? "").StartsWith("eth", StringComparison.Ordinal)) continue;
            var status = Get(i, "status").ValueKind == JsonValueKind.Object ? Get(i, "status") : i;
            if (Bool(status, "plugged") == false) continue;
            if (Int(status, "speed") is { } speed and > 0) return speed;
        }
        return null;
    }

    /// <summary>airOS's link distance, in metres (python-airos documents it so; real longer links
    /// read 750, 1200, 3450). A Loco5AC on a short link reports 1 in sta.distance and 0 in
    /// wireless.distance: under the radio's own floor. The radio's page shows anything under 300 m
    /// as 300 m ("0.2 miles (0.3 km)", MIN_DISTANCE = 300 in its script), so the value is kept and
    /// the dashboard says "under 0.3 km". 0 or nothing is "not measured".</summary>
    public static int? Metres(int? reported) => reported is > 0 ? reported : null;

    private static string? Mcs(int? index, int? streams) =>
        index is null ? null : streams is > 0 ? $"MCS {index} x{streams}" : $"MCS {index}";

    // ---------------------------------------------------------------- loose JSON readers
    internal static JsonElement Get(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
    private static string? Str(JsonElement e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static bool? Bool(JsonElement e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } v ? v.GetBoolean() : null;
    private static double? Num(JsonElement e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;
    private static int? Int(JsonElement e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var i) ? i : null;
    private static long? Long(JsonElement e, string name) =>
        Get(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var l) ? l : null;
}

/// <summary>
/// A radio's certificate, pinned on first contact. airOS ships a self-signed certificate, so the
/// usual chain check cannot pass; trusting every certificate would let anything on the wire
/// answer as the radio. Instead the first certificate seen is remembered (its SHA-256) and every
/// later connection must present the same one. A changed certificate is refused until the owner
/// says to trust the radio again.
/// </summary>
public sealed class CertificatePin(string? pinned)
{
    /// <summary>The pinned fingerprint, or null before first contact.</summary>
    public string? Pinned { get; private set; } = pinned;

    /// <summary>The fingerprint the last connection presented.</summary>
    public string? Seen { get; private set; }

    /// <summary>True when the last connection was refused because the certificate changed.</summary>
    public bool Mismatch { get; private set; }

    public static string Fingerprint(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>The TLS check: first contact pins, afterwards only the pinned certificate passes.</summary>
    public bool Validate(X509Certificate? certificate)
    {
        if (certificate is null) return false;
        Seen = Fingerprint(certificate);
        if (Pinned is null) { Pinned = Seen; Mismatch = false; return true; }
        Mismatch = !string.Equals(Pinned, Seen, StringComparison.OrdinalIgnoreCase);
        return !Mismatch;
    }
}

/// <summary>
/// One airOS 8 radio over HTTPS: log in with a read-only user (<c>POST /api/auth</c>, which
/// answers with an AIROS_ session cookie and an X-CSRF-ID header), then read <c>/status.cgi</c>
/// with both. The session is kept between polls and renewed when the radio refuses it.
/// </summary>
public sealed class AirOsClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _base;
    private readonly string _user, _password;
    private string? _csrf;
    private bool _loggedIn;

    public CertificatePin Pin { get; }

    public AirOsClient(string host, string user, string password, CertificatePin pin, HttpClient? http = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        _base = host.Contains("://", StringComparison.Ordinal) ? host.TrimEnd('/') : $"https://{host.Trim()}";
        _user = user ?? "";
        _password = password ?? "";
        Pin = pin;
        if (http is not null) { _http = http; return; }
        var handler = new SocketsHttpHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) => pin.Validate(certificate),
            },
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        _ownsHttp = true;
    }

    /// <summary>Reads the radio's status. Throws with a reason fit for the health page on failure.</summary>
    public async Task<JsonElement> StatusAsync(CancellationToken cancellation = default)
    {
        if (!_loggedIn) await LoginAsync(cancellation);
        var status = await GetStatusAsync(cancellation);
        if (status is { } ok) return ok;
        // The session expired: log in again and ask once more.
        await LoginAsync(cancellation);
        return await GetStatusAsync(cancellation) ?? throw new InvalidOperationException("the radio refused the status request");
    }

    private async Task LoginAsync(CancellationToken cancellation)
    {
        _loggedIn = false;
        using var response = await _http.PostAsJsonAsync($"{_base}/api/auth",
            new { username = _user, password = _password }, cancellation);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"login refused ({(int)response.StatusCode}): check the radio user and password");
        _csrf = response.Headers.TryGetValues("X-CSRF-ID", out var values) ? values.FirstOrDefault() : null;
        _loggedIn = true;
    }

    private async Task<JsonElement?> GetStatusAsync(CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_base}/status.cgi");
        if (_csrf is not null) request.Headers.TryAddWithoutValidation("X-CSRF-ID", _csrf);
        using var response = await _http.SendAsync(request, cancellation);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"status.cgi answered {(int)response.StatusCode}");
        var text = await response.Content.ReadAsStringAsync(cancellation);
        try { return JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { return null; } // a login page instead of JSON: the session is gone
    }

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}

/// <summary>
/// The radio's SNMP read, v2c read-only - the first source when a community is set. The airMAX
/// figures come from Ubiquiti's UBNT-AirMAX-MIB (enterprise 41112); throughput from IF-MIB's
/// 64-bit octet counters on the wireless interface (a rate needs two readings, so the poller
/// works it out), the Ethernet port's speed from ifHighSpeed, and uptime from sysUpTime. SNMP has
/// no per-direction link score, no capacity in kbps and nothing of the far end's own port or
/// uptime; those come from status.cgi when a login is set, or stay null rather than guessed.
/// </summary>
public static class AirMaxSnmp
{
    public const string RadioFreq = "1.3.6.1.4.1.41112.1.4.1.1.4";
    public const string RadioDistance = "1.3.6.1.4.1.41112.1.4.1.1.7";
    public const string WlSignal = "1.3.6.1.4.1.41112.1.4.5.1.5";
    public const string WlNoiseFloor = "1.3.6.1.4.1.41112.1.4.5.1.8";
    public const string WlTxRate = "1.3.6.1.4.1.41112.1.4.5.1.9";
    public const string WlRxRate = "1.3.6.1.4.1.41112.1.4.5.1.10";
    public const string WlChanWidth = "1.3.6.1.4.1.41112.1.4.5.1.14";
    public const string AirMaxQuality = "1.3.6.1.4.1.41112.1.4.6.1.3";
    public const string AirMaxCapacity = "1.3.6.1.4.1.41112.1.4.6.1.4";
    public const string StaSignal = "1.3.6.1.4.1.41112.1.4.7.1.3";
    public const string StaNoiseFloor = "1.3.6.1.4.1.41112.1.4.7.1.4";
    public const string StaDistance = "1.3.6.1.4.1.41112.1.4.7.1.5";

    // IF-MIB / SNMPv2-MIB.
    public const string IfName = "1.3.6.1.2.1.31.1.1.1.1";
    public const string IfHcInOctets = "1.3.6.1.2.1.31.1.1.1.6";
    public const string IfHcOutOctets = "1.3.6.1.2.1.31.1.1.1.10";
    public const string IfHighSpeed = "1.3.6.1.2.1.31.1.1.1.15";
    public const string SysUpTime = "1.3.6.1.2.1.1.3.0";

    /// <summary>Keys the read adds next to the airMAX columns: the wireless interface's octet
    /// counters, the Ethernet port's speed (Mbps) and the uptime (hundredths of a second).</summary>
    public const string WirelessInKey = "if.wireless.in";
    public const string WirelessOutKey = "if.wireless.out";
    public const string EthernetSpeedKey = "if.eth.speed";
    public const string UptimeKey = "sys.uptime";

    public static readonly string[] Columns =
        [RadioFreq, RadioDistance, WlSignal, WlNoiseFloor, WlTxRate, WlRxRate, WlChanWidth,
         AirMaxQuality, AirMaxCapacity, StaSignal, StaNoiseFloor, StaDistance];

    /// <summary>
    /// Builds the two samples from a walk: column OID -> the first row's value. Pure, so it is
    /// tested without a radio.
    /// </summary>
    public static (RadioSample Local, RadioSample? Remote) FromColumns(IReadOnlyDictionary<string, long> first,
        string radio, long t, double? rxKbps = null, double? txKbps = null)
    {
        double? D(string oid) => first.TryGetValue(oid, out var v) ? v : null;
        int? I(string oid) => first.TryGetValue(oid, out var v) ? (int)v : null;
        string? R(string oid) => first.TryGetValue(oid, out var v) ? v.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var local = new RadioSample(t, radio, "local", AirOsStatus.SourceSnmp,
            SignalDbm: D(WlSignal), NoiseDbm: D(WlNoiseFloor), LinkScore: D(AirMaxQuality), CapacityKbps: null,
            RxKbps: rxKbps, TxKbps: txKbps, TxRate: R(WlTxRate), RxRate: R(WlRxRate),
            FrequencyMhz: I(RadioFreq), ChannelMhz: I(WlChanWidth), DistanceM: I(RadioDistance),
            UptimeS: first.TryGetValue(UptimeKey, out var ticks) ? ticks / 100 : null,
            EthMbps: first.TryGetValue(EthernetSpeedKey, out var speed) && speed > 0 ? (int)speed : null);
        if (!first.ContainsKey(StaSignal)) return (local, null);
        var remote = new RadioSample(t, radio, "remote", AirOsStatus.SourceSnmp,
            SignalDbm: D(StaSignal), NoiseDbm: D(StaNoiseFloor), LinkScore: null, CapacityKbps: null,
            // A point-to-point link: the far end receives what this end sends, and sends what it
            // receives.
            RxKbps: txKbps, TxKbps: rxKbps, TxRate: local.RxRate, RxRate: local.TxRate,
            FrequencyMhz: local.FrequencyMhz, ChannelMhz: local.ChannelMhz, DistanceM: I(StaDistance) ?? local.DistanceM,
            UptimeS: null, EthMbps: null);
        return (local, remote);
    }

    /// <summary>The wireless interface (airOS names it ath0; wlan0 on some builds) and the first
    /// wired port (eth0), by ifName. Pure, so it is tested without a radio.</summary>
    public static (uint? Wireless, uint? Ethernet) PickInterfaces(IEnumerable<(uint Index, string Name)> interfaces)
    {
        var list = interfaces.ToList();
        uint? Find(Func<string, bool> match) => list.Where(i => match(i.Name)).Select(i => (uint?)i.Index).FirstOrDefault();
        return (Find(n => n.StartsWith("ath", StringComparison.Ordinal)) ?? Find(n => n.StartsWith("wlan", StringComparison.Ordinal)),
                Find(n => n == "eth0") ?? Find(n => n.StartsWith("eth", StringComparison.Ordinal)));
    }

    /// <summary>A rate in kbps from two octet-counter readings, or null when there is no earlier
    /// reading, no time passed, or the counter went backwards (the radio restarted).</summary>
    public static double? RateKbps(long? before, long? now, double seconds) =>
        before is { } b && now is { } n && n >= b && seconds > 0 ? Math.Round((n - b) * 8 / 1000.0 / seconds, 1) : null;

    /// <summary>Fills what SNMP left empty from a status.cgi reading of the same end: capacity,
    /// the per-direction link score, the far end's uptime and Ethernet speed. SNMP's own figures
    /// win where both have one.</summary>
    public static RadioSample Fill(RadioSample snmp, RadioSample? http) => http is null ? snmp : snmp with
    {
        SignalDbm = snmp.SignalDbm ?? http.SignalDbm,
        NoiseDbm = snmp.NoiseDbm ?? http.NoiseDbm,
        LinkScore = http.LinkScore ?? snmp.LinkScore,
        CapacityKbps = snmp.CapacityKbps ?? http.CapacityKbps,
        RxKbps = snmp.RxKbps ?? http.RxKbps,
        TxKbps = snmp.TxKbps ?? http.TxKbps,
        TxRate = snmp.TxRate ?? http.TxRate,
        RxRate = snmp.RxRate ?? http.RxRate,
        FrequencyMhz = snmp.FrequencyMhz ?? http.FrequencyMhz,
        ChannelMhz = snmp.ChannelMhz ?? http.ChannelMhz,
        DistanceM = snmp.DistanceM ?? http.DistanceM,
        UptimeS = snmp.UptimeS ?? http.UptimeS,
        EthMbps = snmp.EthMbps ?? http.EthMbps,
    };

    /// <summary>Walks each airMAX column and keeps its first row, then reads the wireless
    /// interface's counters, the Ethernet port's speed and the uptime. Throws on timeout or
    /// refusal of the airMAX walk; the IF-MIB figures are best-effort.</summary>
    public static async Task<IReadOnlyDictionary<string, long>> ReadAsync(string host, string community,
        CancellationToken cancellation)
    {
        var address = IPAddress.TryParse(host, out var ip) ? ip
            : (await Dns.GetHostAddressesAsync(host, cancellation)).First(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
        var endpoint = new IPEndPoint(address, 161);
        var result = new Dictionary<string, long>();
        foreach (var column in Columns)
        {
            var rows = new List<Variable>();
            await Task.Run(() => Messenger.Walk(VersionCode.V2, endpoint, new OctetString(community),
                new ObjectIdentifier(column), rows, 3000, WalkMode.WithinSubtree), cancellation);
            var value = rows.Select(r => r.Data).FirstOrDefault();
            if (value is Integer32 i) result[column] = i.ToInt32();
            else if (value is Gauge32 g) result[column] = g.ToUInt32();
            else if (value is Counter32 c) result[column] = c.ToUInt32();
        }
        try
        {
            var names = new List<Variable>();
            await Task.Run(() => Messenger.Walk(VersionCode.V2, endpoint, new OctetString(community),
                new ObjectIdentifier(IfName), names, 3000, WalkMode.WithinSubtree), cancellation);
            var interfaces = names.Select(v => (Index: v.Id.ToNumerical()[^1], Name: v.Data.ToString())).ToList();
            var (wireless, ethernet) = PickInterfaces(interfaces);
            var ask = new List<Variable> { new(new ObjectIdentifier(SysUpTime)) };
            if (wireless is { } w)
            {
                ask.Add(new Variable(new ObjectIdentifier($"{IfHcInOctets}.{w}")));
                ask.Add(new Variable(new ObjectIdentifier($"{IfHcOutOctets}.{w}")));
            }
            if (ethernet is { } e) ask.Add(new Variable(new ObjectIdentifier($"{IfHighSpeed}.{e}")));
            var got = await Task.Run(() => Messenger.Get(VersionCode.V2, endpoint, new OctetString(community), ask, 3000), cancellation);
            foreach (var v in got)
            {
                var oid = v.Id.ToString();
                long? n = v.Data switch
                {
                    Counter64 c64 => unchecked((long)c64.ToUInt64()),
                    TimeTicks tt => tt.ToUInt32(),
                    Gauge32 g32 => g32.ToUInt32(),
                    Integer32 i32 => i32.ToInt32(),
                    _ => null,
                };
                if (n is null) continue;
                if (oid == SysUpTime) result[UptimeKey] = n.Value;
                else if (oid.StartsWith(IfHcInOctets + ".", StringComparison.Ordinal)) result[WirelessInKey] = n.Value;
                else if (oid.StartsWith(IfHcOutOctets + ".", StringComparison.Ordinal)) result[WirelessOutKey] = n.Value;
                else if (oid.StartsWith(IfHighSpeed + ".", StringComparison.Ordinal)) result[EthernetSpeedKey] = n.Value;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // IF-MIB is extra: the airMAX figures stand on their own without it.
        }
        return result;
    }
}
