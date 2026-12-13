using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The live ticker state: recent flows merged per conversation, the rate window, the
/// last-packet timestamps.
/// </summary>
public class LiveStateTests
{
    private static FlowClassification Flow(string lan, string remote, int rport, long up, long down, int proto = 6) =>
        new(lan, remote, rport, proto, up, down);

    [Fact]
    public void Both_directions_of_one_connection_merge_into_one_live_item()
    {
        var live = new LiveState();
        var now = DateTimeOffset.UtcNow;
        live.AddFlow(Flow("192.168.50.23", "93.184.216.34", 443, 500, 0), now);
        live.AddFlow(Flow("192.168.50.23", "93.184.216.34", 443, 0, 1500), now.AddSeconds(1));

        var recent = live.RecentFlows;
        Assert.Single(recent);
        Assert.Equal(500, recent[0].Up);
        Assert.Equal(1500, recent[0].Down);
    }

    [Fact]
    public void The_recent_list_is_capped_and_newest_first()
    {
        var live = new LiveState();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 80; i++)
            live.AddFlow(Flow("192.168.50.23", $"93.184.{i / 256}.{i % 256}", 443, 10, 0), now.AddSeconds(i));

        var recent = live.RecentFlows;
        Assert.Equal(60, recent.Count); // the Python collector kept 60
        Assert.Equal("93.184.0.79", recent[0].Remote); // newest first
    }

    [Fact]
    public void The_rate_window_counts_recent_bytes_only()
    {
        var live = new LiveState();
        var now = DateTimeOffset.UtcNow;
        live.AddRate(now, 1000);
        live.AddRate(now.AddSeconds(-30), 2000);
        live.AddRate(now.AddSeconds(-RateWindowSeconds - 10), 999_999); // outside the window

        // 3000 bytes in the last minute, spread over 60 seconds -> 3000*8/60 bits per second.
        Assert.Equal(3000 * 8.0 / 60, live.BitsPerSecond, precision: 6);
    }

    [Fact]
    public void Last_flow_and_syslog_are_recorded_with_the_sender()
    {
        var live = new LiveState();
        var when = DateTimeOffset.UtcNow;
        live.NoteFlow(when, "192.168.50.1");
        live.NoteSyslog(when.AddSeconds(1), "192.168.50.1");
        Assert.Equal(("192.168.50.1", when), (live.LastFlow!.Value.From, live.LastFlow!.Value.When));
        Assert.Equal("192.168.50.1", live.LastSyslog!.Value.From);
    }

    // The window length the rate tests rely on; keep in step with LiveState.
    private const int RateWindowSeconds = 600;
}