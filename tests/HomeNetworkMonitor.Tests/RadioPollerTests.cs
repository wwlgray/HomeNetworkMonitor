using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The radio poller and the link tab's payload, with a fake radio: the poll stores both ends, the
/// first certificate is pinned and kept, SNMP takes over when HTTPS fails, "trust again" clears
/// the pins, and nothing in the payload is an address or a host name.
/// </summary>
public class RadioPollerTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private static readonly X509Certificate2 RadioCertificate = SelfSigned();

    public void Dispose() => _store.Dispose();

    private static X509Certificate2 SelfSigned()
    {
        using var key = ECDsa.Create();
        return new CertificateRequest("CN=radio", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    /// <summary>A radio that answers like airOS 8 - and "presents" its certificate to the pin, the
    /// way the TLS handshake would - or fails every request.</summary>
    private sealed class FakeRadio(CertificatePin pin, bool down) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (down || !pin.Validate(RadioCertificate)) throw new HttpRequestException("no route to the radio");
            var body = request.RequestUri!.AbsolutePath == "/api/auth"
                ? "{}"
                : File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "airos8-loco5ac-ap-ptp.json"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private RadioPoller Poller(bool down = false, Func<string, string, CancellationToken, Task<IReadOnlyDictionary<string, long>>>? snmp = null) =>
        new(_store, (host, user, password, pin) => new AirOsClient(host, user, password, pin, new HttpClient(new FakeRadio(pin, down))),
            snmp ?? ((_, _, _) => throw new TimeoutException("snmp off")));

    private void Configure(string? hostB = null)
    {
        _store.SetSetting(SettingsStore.RadioAHostKey, "192.0.2.21");
        if (hostB is not null) _store.SetSetting(SettingsStore.RadioBHostKey, hostB);
        _store.SetSetting(SettingsStore.RadioUserKey, "viewer");
        _store.SetSetting(SettingsStore.RadioPasswordKey, "secret");
    }

    [Fact]
    public async Task A_configured_radio_is_polled_both_ends_stored_and_its_certificate_pinned()
    {
        Configure();
        using var poller = Poller();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        await poller.PollOnceAsync(now, CancellationToken.None);

        var latest = _store.LatestRadioSamples();
        Assert.Equal(["local", "remote"], latest.Where(s => s.Radio == "a").Select(s => s.End).Order());
        Assert.DoesNotContain(latest, s => s.Radio == "b"); // no host: not polled
        var status = poller.StatusOf("a");
        Assert.True(status.Ok);
        Assert.Equal(AirOsStatus.SourceHttp, status.Source);
        Assert.Equal(CertificatePin.Fingerprint(RadioCertificate), _store.GetSetting(SettingsStore.RadioPinKey("a")));
        Assert.False(poller.StatusOf("b").Configured);
    }

    [Fact]
    public async Task The_link_payload_carries_the_readings_and_no_address_or_host_name()
    {
        Configure();
        using var poller = Poller();
        await poller.PollOnceAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        var payload = LinkApi.Build(_store, poller, "24h", DateTimeOffset.UtcNow);

        var radio = Assert.Single(payload.Radios);
        Assert.Equal("Radio A", radio.Label);
        var local = radio.Latest.Single(e => e.End == "local");
        Assert.Equal(30, local.MarginDb);
        Assert.True(local.EthSlow);                   // 100 Mbps: flagged
        Assert.False(radio.Latest.Single(e => e.End == "remote").EthSlow);
        Assert.Equal(Math.Round(9907.0 / 540540 * 100, 1), local.UsePercent);
        Assert.Single(radio.Series["local"]);
        var json = JsonSerializer.Serialize(payload);
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", json);
        Assert.DoesNotContain("radio-b", json);
        Assert.DoesNotMatch(@"(?i)([0-9a-f]{2}:){5}[0-9a-f]{2}", json);
    }

    [Fact]
    public async Task When_https_fails_the_snmp_fallback_takes_over()
    {
        Configure();
        _store.SetSetting(SettingsStore.RadioSnmpCommunityKey, "readonly");
        string? askedHost = null;
        using var poller = Poller(down: true, snmp: (host, community, _) =>
        {
            askedHost = host;
            Assert.Equal("readonly", community);
            return Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>
            {
                [AirMaxSnmp.WlSignal] = -61, [AirMaxSnmp.WlNoiseFloor] = -90, [AirMaxSnmp.StaSignal] = -60,
            });
        });

        await poller.PollOnceAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal("192.0.2.21", askedHost);
        var status = poller.StatusOf("a");
        Assert.True(status.Ok);
        Assert.Equal(AirOsStatus.SourceSnmp, status.Source);
        Assert.Contains("no route", status.Error);   // why HTTPS was not used, kept for the health page
        Assert.Equal(29, _store.LatestRadioSamples().Single(s => s.End == "local").MarginDb);
    }

    [Fact]
    public async Task A_radio_that_answers_nothing_is_reported_and_stores_nothing()
    {
        Configure();
        using var poller = Poller(down: true);
        await poller.PollOnceAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.False(poller.StatusOf("a").Ok);
        Assert.Contains("no route", poller.StatusOf("a").Error);
        Assert.Empty(_store.LatestRadioSamples());
    }

    [Fact]
    public void Trust_again_clears_the_pins_and_turns_itself_off()
    {
        _store.SetSetting(SettingsStore.RadioPinKey("a"), "ABC123");
        _store.SetSetting(SettingsStore.RadioRepinKey, "1");
        using var poller = Poller();

        poller.ApplySettings();

        Assert.True(string.IsNullOrEmpty(_store.GetSetting(SettingsStore.RadioPinKey("a"))));
        Assert.Equal("0", _store.GetSetting(SettingsStore.RadioRepinKey));
    }

    [Fact]
    public async Task A_pinned_radio_presenting_another_certificate_is_refused()
    {
        Configure();
        _store.SetSetting(SettingsStore.RadioPinKey("a"), "00FF00FF");
        using var poller = Poller();

        await poller.PollOnceAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        var status = poller.StatusOf("a");
        Assert.False(status.Ok);
        Assert.True(status.CertificateChanged);
        Assert.Contains("certificate changed", status.Error);
        Assert.Equal("00FF00FF", _store.GetSetting(SettingsStore.RadioPinKey("a"))); // the pin is not overwritten
        Assert.Empty(_store.LatestRadioSamples());
    }
}
