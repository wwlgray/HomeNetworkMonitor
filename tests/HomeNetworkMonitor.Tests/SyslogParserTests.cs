using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// Syslog parsing, checked against the Python collector's parse_line rules: firewall events
/// with SRC+DST become "fw", everything else a plain event; same action folding, same
/// direction rules.
/// </summary>
public class SyslogParserTests
{
    private static readonly DateTimeOffset When = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Firewall_line_becomes_an_fw_entry()
    {
        var entry = SyslogParser.Parse(
            "<34>Dec 13 12:00:00 router Denied CONN=wan SRC=93.184.216.34 DST=192.168.50.23 PROTO=TCP SPT=443 DPT=51234 LEN=60 TTL=54",
            When);
        Assert.Equal("fw", entry.Kind);
        Assert.Equal(2, entry.Severity); // 34 & 7
        Assert.Equal("Denied", entry.Action);
        Assert.Equal("in", entry.Direction); // CONN=wan
        Assert.Equal("wan", entry.Conn);
        Assert.Equal("93.184.216.34", entry.Src);
        Assert.Equal("192.168.50.23", entry.Dst);
        Assert.Equal("TCP", entry.Proto);
        Assert.Equal(443, entry.Spt);
        Assert.Equal(51234, entry.Dpt);
        Assert.Equal(60, entry.Len);
        Assert.Equal(54, entry.Ttl);
    }

    [Fact]
    public void Action_words_are_folded_like_python()
    {
        foreach (var (word, expected) in new[]
        {
            ("Dropped", "Denied"), ("Rejected", "Denied"), ("Blocked", "Denied"),
            ("Accepted", "Allowed"), ("Allowed", "Allowed"), ("Denied", "Denied"),
        })
        {
            var entry = SyslogParser.Parse($"{word} SRC=93.184.216.34 DST=192.168.50.23 PROTO=TCP", When);
            Assert.Equal(expected, entry.Action);
        }
    }

    [Fact]
    public void No_action_word_means_logged()
    {
        var entry = SyslogParser.Parse("SRC=93.184.216.34 DST=192.168.50.23 PROTO=TCP", When);
        Assert.Equal("Logged", entry.Action);
    }

    [Theory]
    [InlineData("SRC=93.184.216.34 DST=192.168.50.23 PROTO=TCP", "in")]   // public src -> in
    [InlineData("SRC=192.168.50.23 DST=93.184.216.34 PROTO=TCP", "out")]  // public dst -> out
    [InlineData("CONN=lan SRC=192.168.50.23 DST=192.168.50.40 PROTO=TCP", "local")]
    [InlineData("CONN=wan SRC=192.168.50.23 DST=93.184.216.34 PROTO=TCP", "in")] // wan wins
    public void Direction_rules(string line, string expected)
    {
        Assert.Equal(expected, SyslogParser.Parse(line, When).Direction);
    }

    [Fact]
    public void Non_firewall_line_becomes_an_event_with_the_timestamp_stripped()
    {
        // Only the BSD timestamp is stripped; the host name stays, as in the Python collector.
        var entry = SyslogParser.Parse("<13>Dec 13 09:15:22 router WAN up: 93.184.216.34", When);
        Assert.Equal("event", entry.Kind);
        Assert.Equal(5, entry.Severity); // 13 & 7
        Assert.Equal("router WAN up: 93.184.216.34", entry.Message);
    }

    [Fact]
    public void Long_event_messages_are_cut_at_500()
    {
        var entry = SyslogParser.Parse("event " + new string('x', 600), When);
        Assert.Equal(500, entry.Message!.Length);
    }

    [Fact]
    public void Bad_numbers_become_null_not_a_crash()
    {
        var entry = SyslogParser.Parse("SRC=93.184.216.34 DST=192.168.50.23 PROTO=TCP SPT=abc DPT=443", When);
        Assert.Null(entry.Spt);
        Assert.Equal(443, entry.Dpt);
    }

    [Theory]
    [InlineData("192.168.50.23", false)]
    [InlineData("100.64.0.1", false)]     // CGNAT
    [InlineData("169.254.1.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("224.0.0.1", false)]      // multicast: not global, but local
    [InlineData("93.184.216.34", true)]
    [InlineData("8.8.8.8", true)]
    public void IsPublic_matches_python_is_global_for_v4(string ip, bool expected)
    {
        Assert.Equal(expected, SyslogParser.IsPublic(ip));
        if (!expected && !ip.StartsWith("224.")) Assert.True(SyslogParser.IsLocal(ip));
    }

    [Fact]
    public void Multicast_is_local_but_not_public()
    {
        Assert.True(SyslogParser.IsLocal("224.0.0.1"));
        Assert.False(SyslogParser.IsPublic("224.0.0.1"));
        Assert.True(SyslogParser.IsLocal("ff02::1"));
        Assert.False(SyslogParser.IsPublic("ff02::1"));
    }

    [Fact]
    public void IsPublic_v6()
    {
        Assert.False(SyslogParser.IsPublic("fd00::1"));   // unique local
        Assert.False(SyslogParser.IsPublic("fe80::1"));   // link-local
        Assert.True(SyslogParser.IsPublic("2001:4860:4860::8888"));
        Assert.False(SyslogParser.IsPublic("2001:db8::1")); // documentation
        Assert.False(SyslogParser.IsPublic("::1"));
    }
}