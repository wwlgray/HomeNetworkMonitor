using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The radio link readers against a fixture in the shape a Loco5AC's airOS 8 status.cgi answers
/// (the field layout follows a published Loco5AC recording; every value here is our own -
/// documentation-range addresses, made-up MACs). No radio, no network.
/// </summary>
public class AirOsTests
{
    private static string FixtureText() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "airos8-loco5ac-ap-ptp.json"));

    private static JsonElement Fixture(Action<JsonNode>? change = null)
    {
        var node = JsonNode.Parse(FixtureText())!;
        change?.Invoke(node);
        return JsonDocument.Parse(node.ToJsonString()).RootElement;
    }

    [Fact]
    public void The_access_point_end_and_the_far_end_are_read_from_status_cgi()
    {
        var (local, remote) = AirOsStatus.Parse(Fixture(), "a", 1_000);

        // This radio is the access point: it receives the uplink (ul).
        Assert.Equal(-59, local.SignalDbm);
        Assert.Equal(-89, local.NoiseDbm);
        Assert.Equal(30, local.MarginDb);
        Assert.Equal(86, local.LinkScore);
        Assert.Equal(540540, local.CapacityKbps);
        Assert.Equal(9907, local.RxKbps);
        Assert.Equal(222, local.TxKbps);
        Assert.Equal("MCS 9 x2", local.TxRate);
        Assert.Equal("MCS 8 x2", local.RxRate);
        Assert.Equal(5500, local.FrequencyMhz);
        Assert.Equal(80, local.ChannelMhz);
        Assert.Equal(150, local.DistanceM);
        Assert.Equal(264888, local.UptimeS);
        Assert.Equal(100, local.EthMbps); // the fixture's eth0 runs at 100 Mbps: the tab flags it

        Assert.NotNull(remote);
        Assert.Equal(-58, remote!.SignalDbm);
        Assert.Equal(-90, remote.NoiseDbm);
        Assert.Equal(32, remote.MarginDb);
        Assert.Equal(100, remote.LinkScore);      // the station receives the downlink (dl)
        Assert.Equal(647400, remote.CapacityKbps);
        Assert.Equal(251, remote.RxKbps);
        Assert.Equal(16023, remote.TxKbps);
        Assert.Equal("MCS 8 x2", remote.TxRate);  // the far end sends what this end receives
        Assert.Equal(1000, remote.EthMbps);
        Assert.Equal(265320, remote.UptimeS);
    }

    [Fact]
    public void A_station_end_reads_the_directions_the_other_way_round()
    {
        var (local, remote) = AirOsStatus.Parse(Fixture(n => n["wireless"]!["mode"] = "sta-ptp"), "b", 1_000);
        Assert.Equal(100, local.LinkScore);
        Assert.Equal(647400, local.CapacityKbps);
        Assert.Equal(86, remote!.LinkScore);
        Assert.Equal(540540, remote.CapacityKbps);
    }

    [Fact]
    public void Nothing_in_a_sample_is_an_address()
    {
        var (local, remote) = AirOsStatus.Parse(Fixture(), "a", 1_000);
        var json = JsonSerializer.Serialize(new[] { local, remote });
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", json);
        Assert.DoesNotMatch(@"(?i)([0-9a-f]{2}:){5}[0-9a-f]{2}", json);
        Assert.DoesNotContain("radio-b", json); // hostnames stay home too
    }

    [Fact]
    public void A_status_with_no_station_gives_the_local_end_only()
    {
        var (local, remote) = AirOsStatus.Parse(Fixture(n => n["wireless"]!["sta"] = new JsonArray()), "a", 1_000);
        Assert.Null(remote);
        Assert.Null(local.SignalDbm);
        Assert.Equal(-89, local.NoiseDbm);
    }

    // ---------------------------------------------------------------- the certificate pin

    private static X509Certificate2 SelfSigned(string name)
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    [Fact]
    public void The_first_certificate_is_pinned_and_a_different_one_is_refused()
    {
        using var first = SelfSigned("radio");
        using var other = SelfSigned("radio");
        var pin = new CertificatePin(null);

        Assert.True(pin.Validate(first));              // first contact pins
        Assert.Equal(CertificatePin.Fingerprint(first), pin.Pinned);
        Assert.True(pin.Validate(first));              // the same certificate passes
        Assert.False(pin.Validate(other));             // a different one is refused
        Assert.True(pin.Mismatch);
        Assert.False(pin.Validate(null));

        var restored = new CertificatePin(CertificatePin.Fingerprint(first)); // pin read back from settings
        Assert.False(restored.Validate(other));
        Assert.True(restored.Validate(first));
    }

    // ---------------------------------------------------------------- the HTTPS session

    private sealed class FakeRadio : HttpMessageHandler
    {
        public List<string> Log { get; } = [];
        public int RefuseStatusTimes;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var csrf = request.Headers.TryGetValues("X-CSRF-ID", out var v) ? v.First() : "-";
            Log.Add($"{request.Method} {path} csrf={csrf}");
            if (path == "/api/auth")
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                ok.Headers.Add("X-CSRF-ID", $"token{Log.Count(l => l.Contains("/api/auth"))}");
                return Task.FromResult(ok);
            }
            if (RefuseStatusTimes-- > 0) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(FixtureText(), Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public async Task The_client_logs_in_sends_the_csrf_token_and_renews_an_expired_session()
    {
        var radio = new FakeRadio();
        using var client = new AirOsClient("192.0.2.21", "viewer", "secret", new CertificatePin(null), new HttpClient(radio));

        var first = await client.StatusAsync();
        Assert.Equal("ap-ptp", first.GetProperty("wireless").GetProperty("mode").GetString());
        Assert.Equal(["POST /api/auth csrf=-", "GET /status.cgi csrf=token1"], radio.Log);

        radio.RefuseStatusTimes = 1; // the session expired
        await client.StatusAsync();
        Assert.Equal(["GET /status.cgi csrf=token1", "POST /api/auth csrf=-", "GET /status.cgi csrf=token2"], radio.Log.Skip(2));
    }

    // ---------------------------------------------------------------- the SNMP fallback

    [Fact]
    public void The_snmp_columns_become_the_same_two_samples()
    {
        var first = new Dictionary<string, long>
        {
            [AirMaxSnmp.WlSignal] = -60, [AirMaxSnmp.WlNoiseFloor] = -91, [AirMaxSnmp.AirMaxQuality] = 92,
            [AirMaxSnmp.RadioFreq] = 5500, [AirMaxSnmp.WlChanWidth] = 80, [AirMaxSnmp.RadioDistance] = 150,
            [AirMaxSnmp.WlTxRate] = 866700, [AirMaxSnmp.WlRxRate] = 780000,
            [AirMaxSnmp.StaSignal] = -57, [AirMaxSnmp.StaNoiseFloor] = -90,
        };
        var (local, remote) = AirMaxSnmp.FromColumns(first, "a", 5);
        Assert.Equal(AirOsStatus.SourceSnmp, local.Source);
        Assert.Equal(31, local.MarginDb);
        Assert.Equal(92, local.LinkScore);
        Assert.Equal("866700", local.TxRate);
        Assert.Null(local.EthMbps); // SNMP does not say: left empty, not guessed
        Assert.Equal(-57, remote!.SignalDbm);
        Assert.Equal("780000", remote.TxRate);
        Assert.Equal(150, remote.DistanceM);
    }

    [Fact]
    public void Snmp_gives_throughput_port_speed_and_uptime_and_the_far_end_mirrors_the_traffic()
    {
        var first = new Dictionary<string, long>
        {
            [AirMaxSnmp.WlSignal] = -60, [AirMaxSnmp.StaSignal] = -57,
            [AirMaxSnmp.EthernetSpeedKey] = 1000, [AirMaxSnmp.UptimeKey] = 36_000_000, // 100 hours in ticks
        };
        var (local, remote) = AirMaxSnmp.FromColumns(first, "a", 5, rxKbps: 8000, txKbps: 800);
        Assert.Equal(8000, local.RxKbps);
        Assert.Equal(800, local.TxKbps);
        Assert.Equal(1000, local.EthMbps);
        Assert.Equal(360_000, local.UptimeS);
        // Point to point: what this end sends, the far end receives.
        Assert.Equal(800, remote!.RxKbps);
        Assert.Equal(8000, remote.TxKbps);
        Assert.Null(remote.EthMbps); // the far end's own port: not in this radio's SNMP
    }

    [Fact]
    public void A_rate_needs_two_readings_time_between_and_a_counter_that_went_up()
    {
        Assert.Equal(8.0, AirMaxSnmp.RateKbps(1_000, 6_000, 5));   // 5000 bytes in 5 s = 8 kbps
        Assert.Null(AirMaxSnmp.RateKbps(null, 6_000, 5));          // first reading
        Assert.Null(AirMaxSnmp.RateKbps(6_000, 1_000, 5));         // the radio restarted
        Assert.Null(AirMaxSnmp.RateKbps(1_000, 6_000, 0));         // no time passed
    }

    [Fact]
    public void The_wireless_interface_and_the_wired_port_are_found_by_name()
    {
        Assert.Equal((5u, 2u), AirMaxSnmp.PickInterfaces([(1, "lo"), (2, "eth0"), (3, "br0"), (5, "ath0")]));
        Assert.Equal((7u, 4u), AirMaxSnmp.PickInterfaces([(4, "eth1"), (7, "wlan0")]));
        Assert.Equal(((uint?)null, (uint?)null), AirMaxSnmp.PickInterfaces([(1, "lo")]));
    }

    [Fact]
    public void Status_cgi_fills_only_what_snmp_left_empty()
    {
        var snmp = new RadioSample(10, "a", "local", AirOsStatus.SourceSnmp, -60, -90, 92, null, 8000, 800,
            "866700", "780000", 5500, 80, 150, 360000, 1000);
        var http = new RadioSample(5, "a", "local", AirOsStatus.SourceHttp, -70, -95, 88, 540540, 9, 9,
            "MCS 9 x2", "MCS 8 x2", 5600, 40, 200, 1, 100);
        var merged = AirMaxSnmp.Fill(snmp, http);
        Assert.Equal(540540, merged.CapacityKbps);   // SNMP had none
        Assert.Equal(88, merged.LinkScore);          // status.cgi's per-direction score is the better figure
        Assert.Equal(-60, merged.SignalDbm);         // SNMP's own figures win
        Assert.Equal(8000, merged.RxKbps);
        Assert.Equal(1000, merged.EthMbps);
        Assert.Equal(10, merged.T);
        Assert.Equal(AirOsStatus.SourceSnmp, merged.Source);
        Assert.Same(snmp, AirMaxSnmp.Fill(snmp, null));
    }

    [Fact]
    public void The_snmp_oids_are_the_airmax_mibs()
    {
        // From UBNT-AirMAX-MIB: ubntWlStatSignal .1.4.5.1.5, ubntWlStatNoiseFloor .1.4.5.1.8,
        // ubntAirMaxQuality .1.4.6.1.3, ubntStaSignal .1.4.7.1.3 - all under enterprise 41112.
        Assert.All(AirMaxSnmp.Columns, oid => Assert.StartsWith("1.3.6.1.4.1.41112.1.4.", oid));
        Assert.Equal("1.3.6.1.4.1.41112.1.4.5.1.5", AirMaxSnmp.WlSignal);
        Assert.Equal("1.3.6.1.4.1.41112.1.4.5.1.8", AirMaxSnmp.WlNoiseFloor);
        Assert.Equal("1.3.6.1.4.1.41112.1.4.6.1.3", AirMaxSnmp.AirMaxQuality);
        Assert.Equal("1.3.6.1.4.1.41112.1.4.7.1.3", AirMaxSnmp.StaSignal);
    }

    // ---------------------------------------------------------------- storage

    [Fact]
    public void Samples_are_stored_and_bucketed_for_the_charts()
    {
        using var store = Store.InMemory();
        var (local, remote) = AirOsStatus.Parse(Fixture(), "a", 3600);
        store.AddRadioSample(local);
        store.AddRadioSample(remote!);
        store.AddRadioSample(local with { T = 3620, SignalDbm = -61 });
        store.AddRadioSample(local with { T = 7300, SignalDbm = -70 });

        var latest = store.LatestRadioSamples();
        Assert.Equal(2, latest.Count);
        Assert.Equal(7300, latest.Single(s => s.End == "local").T);

        var hourly = store.RadioSeries("a", "local", 0, 3600);
        Assert.Equal(2, hourly.Count);
        Assert.Equal(-60, hourly[0].SignalDbm);        // (-59 + -61) / 2
        Assert.Equal(-70, hourly[1].SignalDbm);
        Assert.Equal(100, hourly[0].EthMbps);
    }
}
