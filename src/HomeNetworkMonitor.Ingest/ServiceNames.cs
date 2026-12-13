namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// Well-known port to service name, port of the SERVICES table in <c>app/collector.py</c>.
/// Same table, same two special cases: UDP/443 is QUIC and protocol 1 is ICMP.
/// </summary>
public static class ServiceNames
{
    private static readonly Dictionary<int, string> Services = new()
    {
        [20] = "FTP-data", [21] = "FTP", [22] = "SSH", [23] = "Telnet", [25] = "SMTP", [53] = "DNS",
        [80] = "HTTP", [81] = "HTTP-alt", [110] = "POP3", [111] = "RPC", [123] = "NTP",
        [135] = "MS-RPC", [137] = "NetBIOS", [139] = "NetBIOS", [143] = "IMAP", [161] = "SNMP",
        [389] = "LDAP", [443] = "HTTPS", [445] = "SMB", [465] = "SMTPS", [500] = "IKE",
        [502] = "Modbus", [587] = "SMTP", [631] = "IPP", [993] = "IMAPS", [995] = "POP3S",
        [1080] = "SOCKS", [1194] = "OpenVPN", [1433] = "MSSQL", [1521] = "Oracle", [1723] = "PPTP",
        [1883] = "MQTT", [1900] = "SSDP", [2222] = "SSH-alt", [2323] = "Telnet-alt",
        [2375] = "Docker", [2376] = "Docker", [3128] = "Proxy", [3306] = "MySQL", [3389] = "RDP",
        [3478] = "STUN", [4444] = "Metasploit", [5000] = "UPnP", [5060] = "SIP", [5061] = "SIP-TLS",
        [5432] = "Postgres", [5555] = "ADB", [5900] = "VNC", [5985] = "WinRM", [6379] = "Redis",
        [6443] = "K8s API", [7547] = "TR-069", [8000] = "HTTP-alt", [8008] = "HTTP-alt",
        [8080] = "HTTP-proxy", [8081] = "HTTP-alt", [8443] = "HTTPS-alt", [8888] = "HTTP-alt",
        [9000] = "HTTP-alt", [9090] = "HTTP-alt", [9200] = "Elastic", [10000] = "Webmin",
        [11211] = "Memcached", [27017] = "MongoDB", [37215] = "Huawei", [49152] = "UPnP",
        [51820] = "WireGuard", [4001] = "IPFS / P2P", [853] = "DNS-over-TLS", [5228] = "Google Push",
        [5223] = "Apple Push", [1935] = "RTMP", [8801] = "Zoom", [3479] = "STUN", [3480] = "STUN",
        [3481] = "STUN", [19302] = "Google Meet", [4500] = "IPsec NAT-T", [41641] = "Tailscale",
        [9993] = "ZeroTier", [27015] = "Steam", [3074] = "Xbox Live", [3659] = "PlayStation",
        [6881] = "BitTorrent", [554] = "RTSP", [8883] = "MQTT-TLS", [5353] = "mDNS",
    };

    /// <summary>Service name for a flow's protocol and remote port; empty when unknown.</summary>
    public static string Name(int proto, int port)
    {
        if (proto == 17 && port == 443) return "QUIC";
        if (proto == 1) return "ICMP";
        return Services.GetValueOrDefault(port, "");
    }

    /// <summary>Service name for a firewall event's destination port (proto is a name, not a number).</summary>
    public static string NameForPort(int? port) =>
        port is > 0 ? Services.GetValueOrDefault(port.Value, "") : "";

    /// <summary>IP protocol number to name, for the traffic breakdowns.</summary>
    public static string ProtocolName(int proto) => proto switch
    {
        1 => "ICMP",
        6 => "TCP",
        17 => "UDP",
        58 => "ICMPv6",
        _ => proto.ToString(),
    };
}