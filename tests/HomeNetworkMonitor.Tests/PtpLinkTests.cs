using System.Text.Json;
using System.Text.Json.Nodes;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The PTP Link tab's details: read from airOS's status.cgi (only fields airOS names - the
/// fixture's shape), kept by the poller, served by /api/link without MACs, and one MAC per click
/// through the reveal.
/// </summary>
public class PtpLinkTests : IDisposable
{
    private readonly Store _store = Store.InMemory();

    public void Dispose()
    {
        _store.Dispose();
        GC.SuppressFinalize(this);
    }

    private static JsonElement Fixture(Action<JsonNode>? change = null)
    {
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "airos8-loco5ac-ap-ptp.json")))!;
        change?.Invoke(node);
        return JsonDocument.Parse(node.ToJsonString()).RootElement;
    }

    [Fact]
    public void The_details_are_read_from_status_cgi_and_the_far_end_mirrors_the_bytes()
    {
        var info = AirOsStatus.Info(Fixture(), "a", 1_000);

        Assert.Equal("a", info.Radio);
        Assert.Equal("DemoLink", info.Ssid);
        Assert.Equal(48, info.AirtimePercent);
        var local = info.Local!;
        Assert.Equal("NanoStation 5AC loco", local.Model);
        Assert.Equal("v8.7.18", local.Firmware);
        Assert.Equal("bridge", local.NetworkMode);
        Assert.Equal("ap-ptp", local.WirelessMode);
        Assert.Equal(-3, local.TxPowerDbm);
        Assert.Equal(31, local.CinrDb);
        Assert.Equal(10.1, local.CpuPercent);
        Assert.Equal(5265602739, local.TxBytes);
        Assert.Equal(206938324814, local.RxBytes);
        Assert.Equal(18, local.CableLengthM);
        Assert.Equal("02:00:5E:10:00:A2", local.Mac); // the wireless interface's

        var remote = info.Remote!;
        Assert.Equal("NanoStation 5AC loco", remote.Model);
        Assert.Equal("WA.ar934x.v8.7.18", remote.Firmware);
        Assert.Equal("sta-ptp", remote.WirelessMode);
        Assert.Equal(local.RxBytes, remote.TxBytes);  // what this end receives, the far end sent
        Assert.Equal(local.TxBytes, remote.RxBytes);
        Assert.Equal(14, remote.CableLengthM);
        Assert.Equal("02:00:5E:10:00:B2", remote.Mac);
        // The fields the real captures carry (python-airos fixtures and a live Loco5AC):
        // chain dBm = chainrssi + (signal - rssi), the radio page's own offset (-96 here).
        Assert.Equal([-61.0, -64.0], local.ChainDbm!);
        Assert.Equal([-63.0, -59.0], remote.ChainDbm!);
        Assert.Equal(74.6, local.MemoryPercent);   // (total - free) / total
        Assert.Equal(64.5, remote.MemoryPercent);
        Assert.Equal("WPA2", local.Security);
        Assert.Equal("MCS 9", local.ExpectedRxRate);  // the access point receives the uplink
        Assert.Null(remote.ExpectedRxRate);           // dl_rate_expect did not match the radio's page
        Assert.Equal(2, local.LatencyMs);
        Assert.Equal(29, local.CableSnrDb);          // the weakest pair
        Assert.Equal(29, remote.CableSnrDb);
        Assert.Equal(12, remote.TxPowerDbm);
        Assert.Equal(2.5, remote.CpuPercent);
        Assert.Equal("bridge", remote.NetworkMode);
    }

    [Fact]
    public void A_short_loco5ac_link_reports_distance_1_which_is_kept_and_shown_as_under_the_radios_floor()
    {
        // The shape real Loco5AC captures have on a short link (and what the live radios sent):
        // wireless.distance 0, sta.distance 1, sta.remote.distance 1. Shown as "1 m · 3 ft" it was
        // wrong. The radio's page shows it as 0.3 km, its floor.
        var (local, remote) = AirOsStatus.Parse(Fixture(n =>
        {
            n["wireless"]!["distance"] = 0;
            n["wireless"]!["sta"]![0]!["distance"] = 1;
            n["wireless"]!["sta"]![0]!["remote"]!["distance"] = 1;
        }), "a", 1_000);
        // Kept as reported: the radio's own page floors anything under 300 m to "0.3 km", and the
        // dashboard says "under 0.3 km".
        Assert.Equal(1, local.DistanceM);
        Assert.Equal(1, remote!.DistanceM);
    }

    [Theory]
    [InlineData(3450)] // a real LiteBeam 5AC PtP capture
    [InlineData(1200)] // a real NanoStation PtP capture
    [InlineData(750)]
    public void A_measured_distance_is_metres_as_reported(int metres)
    {
        var (local, remote) = AirOsStatus.Parse(Fixture(n =>
        {
            n["wireless"]!["distance"] = metres;
            n["wireless"]!["sta"]![0]!["distance"] = metres;
            n["wireless"]!["sta"]![0]!["remote"]!["distance"] = metres;
        }), "a", 1_000);
        Assert.Equal(metres, local.DistanceM);
        Assert.Equal(metres, remote!.DistanceM);
        Assert.Equal(1, AirOsStatus.Metres(1));
        Assert.Null(AirOsStatus.Metres(0));
        Assert.Null(AirOsStatus.Metres(null));
    }

    [Fact]
    public void A_status_without_a_far_end_has_no_remote_details()
    {
        var info = AirOsStatus.Info(Fixture(n => n["wireless"]!["sta"] = new JsonArray()), "b", 1_000);
        Assert.NotNull(info.Local);
        Assert.Null(info.Remote);
    }

    [Fact]
    public async Task The_link_api_carries_the_details_without_macs_and_the_eye_reveals_one_at_a_time()
    {
        using var radios = new RadioPoller(_store);
        radios.UseFake(DemoData.LinkReading);
        radios.UseFakeInfo(DemoData.LinkInfo);
        var now = DateTimeOffset.UtcNow;
        await radios.PollOnceAsync(now, CancellationToken.None);

        var payload = LinkApi.Build(_store, radios, "live", now);
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        using var doc = JsonDocument.Parse(json);
        var radio = doc.RootElement.GetProperty("radios").EnumerateArray().First();
        Assert.Equal("Demo PTP 5AC", radio.GetProperty("info").GetProperty("local").GetProperty("model").GetString());
        Assert.True(radio.GetProperty("mac_reveal").GetBoolean());
        Assert.DoesNotMatch(@"(?i)([0-9a-f]{2}:){5}[0-9a-f]{2}", json);

        Assert.Equal("02:00:5E:10:01:A2", LinkApi.RevealMac(radios, "a", "local"));
        Assert.Equal("02:00:5E:10:01:B2", LinkApi.RevealMac(radios, "a", "remote"));
        Assert.Null(LinkApi.RevealMac(radios, "a", "both"));
        Assert.Null(LinkApi.RevealMac(radios, "z", "local"));
        Assert.Null(LinkApi.RevealMac(radios, null, "local"));
    }

    [Fact]
    public void Without_status_cgi_there_are_no_details_and_no_eye()
    {
        using var radios = new RadioPoller(_store);
        Assert.Null(radios.InfoOf("a"));
        Assert.Null(LinkApi.RevealMac(radios, "a", "local"));
    }
}
