using System.Net;
using System.Text;
using System.Text.Json;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The Peplink client against recorded fixtures: synthetic JSON in the exact shape the router's
/// API answers, served by a fake handler. No network, no router - the brief says no live calls
/// until the cutover, so the fixtures stand in for the recording.
/// </summary>
public class PeplinkClientTests
{
    /// <summary>A fake router: every path answers from this table. Requests are recorded so the
    /// tests can check what the client actually asked for.</summary>
    private sealed class FakeRouter : HttpMessageHandler
    {
        public Dictionary<string, (HttpStatusCode StatusCode, string Body)> Answers { get; } = new();
        public List<string> Requests { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage>? Override;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.Method + " " + request.RequestUri!.AbsolutePath + request.RequestUri!.Query);
            if (Override is not null) return Task.FromResult(Override(request));
            var path = request.RequestUri!.AbsolutePath;
            (HttpStatusCode StatusCode, string Body) answer =
                Answers.TryGetValue(path, out var a) ? a : (HttpStatusCode.NotFound, """{"stat":"error","message":"no such api"}""");
            return Task.FromResult(new HttpResponseMessage(answer.StatusCode)
            {
                Content = new StringContent(answer.Body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static FakeRouter Router(params (string Path, string Body)[] fixtures)
    {
        var router = new FakeRouter();
        foreach (var (path, body) in fixtures) router.Answers[path] = (HttpStatusCode.OK, body);
        return router;
    }

    private static HttpClient Client(FakeRouter router) => new(router) { Timeout = TimeSpan.FromSeconds(5) };

    private const string WanFixture = """
        {
          "stat": "ok",
          "response": {
            "order": [1, 2],
            "1": { "name": "WAN1", "message": "Connected", "statusLed": "green", "ip": "203.0.113.10",
                   "type": "Public IP", "uptime": 86400, "enable": true, "priority": 1 },
            "2": { "name": "WAN2", "message": "Not connected", "statusLed": "off", "ip": null,
                   "type": "Public IP", "uptime": 0, "enable": false, "priority": 2 }
          }
        }
        """;

    private const string ClientFixture = """
        {
          "stat": "ok",
          "response": {
            "list": [
              { "ip": "192.168.50.10", "name": "Desktop-PC", "mac": "00:1B:63:AA:BB:CC",
                "connectionType": "ethernet", "active": true,
                "speed": { "download": 1500, "upload": 300, "unit": "kbps" },
                "signal": { "level": null } },
              { "ip": "192.168.50.20", "name": "Tablet", "mac": "B8:27:EB:00:00:01",
                "connectionType": "wireless", "essid": "Home", "active": true,
                "speed": { "download": 2, "upload": 0.5, "unit": "mbps" },
                "signal": { "level": -55 } },
              { "ip": "192.168.50.30", "name": "Sensor", "mac": "00:1B:63:DD:EE:FF",
                "connectionType": "wireless", "essid": "Home", "active": true,
                "speed": { "download": 250000, "upload": 100000, "unit": "bps" } }
            ]
          }
        }
        """;

    [Fact]
    public async Task A_successful_poll_reads_wan_and_clients()
    {
        var router = Router(("/api/login", """{"stat":"ok"}"""),
                            ("/api/status.wan.connection", WanFixture),
                            ("/api/status.client", ClientFixture));
        var client = new PeplinkClient("https://192.168.50.1", "admin", "hunter2", verifyTls: false, http: Client(router));

        var state = await client.PollAsync();

        Assert.True(state.Ok, "poll failed: " + state.Error + " | requests: " + string.Join("; ", router.Requests));
        Assert.Null(state.Error);
        Assert.NotNull(state.Updated);

        // Parse the same fixture the fake router served, straight through the static parser.
        var direct = PeplinkClient.ParseWan(JsonDocument.Parse(WanFixture).RootElement);
        Assert.Equal(2, direct.Count);

        // WAN: both ports in order, the fields exactly as the router reported them.
        Assert.Equal(2, state.Wan.Count);
        Assert.Equal(1, state.Wan[0].Id);
        Assert.Equal("WAN1", state.Wan[0].Name);
        Assert.Equal("Connected", state.Wan[0].Status);
        Assert.Equal("green", state.Wan[0].Led);
        Assert.Equal("203.0.113.10", state.Wan[0].Ip);
        Assert.Equal(1, state.Wan[0].Priority);
        Assert.Equal("Not connected", state.Wan[1].Status);
        Assert.Null(state.Wan[1].Ip);

        // Clients: busiest first, speeds normalised to kbps (2 Mbps -> 2000, 250 kbps -> 250).
        Assert.Equal(3, state.Clients.Count);
        Assert.Equal("Tablet", state.Clients[0].Name);
        Assert.Equal(2000, state.Clients[0].DownKbps, 3);
        Assert.Equal(500, state.Clients[0].UpKbps, 3);
        Assert.Equal("Desktop-PC", state.Clients[1].Name);
        Assert.Equal("Sensor", state.Clients[2].Name);
        Assert.Equal(250, state.Clients[2].DownKbps, 3);
        Assert.Equal(100, state.Clients[2].UpKbps, 3);
        Assert.Equal(-55, state.Clients[0].Signal);

        // The totals are the sum of every client's live speed: down 1500+2000+250, up 300+500+100.
        Assert.Equal(3750, state.DownKbps, 3);
        Assert.Equal(900, state.UpKbps, 3);

        // The WAN rate is the same sum: `status.wan.connection` reports no per-WAN rate, and the
        // Total card reads the WAN rate, so it shows the client sum rather than a dishonest zero.
        Assert.Equal(3750, state.WanDownKbps, 3);
        Assert.Equal(900, state.WanUpKbps, 3);
    }

    [Fact]
    public async Task The_poll_logs_in_once_and_reuses_the_session()
    {
        var router = Router(("/api/login", """{"stat":"ok"}"""),
                            ("/api/status.wan.connection", WanFixture),
                            ("/api/status.client", ClientFixture));
        var client = new PeplinkClient("https://192.168.50.1", "admin", "hunter2", verifyTls: false, http: Client(router));

        await client.PollAsync();
        await client.PollAsync();

        // The cookie session is kept: login happens on the first poll only.
        Assert.Single(router.Requests, r => r.StartsWith("POST /api/login"));
        Assert.Equal(2, router.Requests.Count(r => r.Contains("status.wan.connection")));
        Assert.Equal(2, router.Requests.Count(r => r.Contains("status.client")));
    }

    [Fact]
    public async Task A_refused_login_fails_the_poll_without_throwing()
    {
        var router = Router(("/api/login", """{"stat":"error","message":"wrong credentials"}"""));
        var client = new PeplinkClient("https://192.168.50.1", "admin", "nope", verifyTls: false, http: Client(router));

        var state = await client.PollAsync();

        Assert.False(state.Ok);
        Assert.Contains("login failed", state.Error);
        Assert.Contains("wrong credentials", state.Error);
        Assert.Empty(state.Clients);
    }

    [Fact]
    public async Task A_refused_status_call_drops_the_session_and_the_next_poll_logs_in_again()
    {
        var router = Router(("/api/login", """{"stat":"ok"}"""),
                            ("/api/status.wan.connection", """{"stat":"error","message":"session expired"}"""),
                            ("/api/status.client", ClientFixture));
        var client = new PeplinkClient("https://192.168.50.1", "admin", "hunter2", verifyTls: false, http: Client(router));

        var first = await client.PollAsync();
        Assert.False(first.Ok);
        Assert.Contains("session expired", first.Error);

        // The session was dropped, so the next poll logs in again before reading the WAN.
        router.Answers["/api/status.wan.connection"] = (HttpStatusCode.OK, WanFixture);
        var second = await client.PollAsync();
        Assert.True(second.Ok);
        // Login happened twice: the first session was dropped when the WAN call was refused.
        Assert.Equal(2, router.Requests.Count(r => r.StartsWith("POST /api/login")));
    }

    [Theory]
    [InlineData("/api/status.wan.connection")]
    [InlineData("/api/status.client")]
    public async Task An_expired_session_logs_in_again_inside_the_same_poll(string expiringPath)
    {
        // The second poll reuses the first poll's session; the router has expired it and refuses
        // one call. The poll logs in again and asks once more, so the poll still succeeds - an
        // expired session must never blank the client list.
        var router = Router(("/api/login", """{"stat":"ok"}"""),
                            ("/api/status.wan.connection", WanFixture),
                            ("/api/status.client", ClientFixture));
        var client = new PeplinkClient("https://192.0.2.1", "admin", "hunter2", verifyTls: false, http: Client(router));
        Assert.True((await client.PollAsync()).Ok);

        var refusedOnce = false;
        router.Override = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var answer = !refusedOnce && path == expiringPath
                ? """{"stat":"fail","code":401,"message":"Unauthorized"}"""
                : router.Answers[path].Body;
            if (path == expiringPath) refusedOnce = true;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        };

        var second = await client.PollAsync();

        Assert.True(second.Ok, second.Error);
        Assert.Equal(3, second.Clients.Count);
        Assert.Equal(2, router.Requests.Count(r => r.StartsWith("POST /api/login")));
    }

    [Fact]
    public async Task A_refusal_right_after_a_fresh_login_is_not_retried()
    {
        // A refusal straight after logging in is not an expired session: the poll fails with the
        // router's words, and nothing loops.
        var router = Router(("/api/login", """{"stat":"ok"}"""),
                            ("/api/status.wan.connection", """{"stat":"fail","message":"permission denied"}"""));
        var client = new PeplinkClient("https://192.0.2.1", "admin", "hunter2", verifyTls: false, http: Client(router));

        var state = await client.PollAsync();

        Assert.False(state.Ok);
        Assert.Contains("permission denied", state.Error);
        Assert.Single(router.Requests, r => r.StartsWith("POST /api/login"));
    }

    [Fact]
    public async Task A_router_that_is_down_fails_the_poll_rather_than_throwing()
    {
        var router = new FakeRouter
        {
            Override = _ => throw new HttpRequestException("connection refused"),
        };
        var client = new PeplinkClient("https://192.168.50.1", "admin", "hunter2", verifyTls: false, http: Client(router));

        var state = await client.PollAsync();

        Assert.False(state.Ok);
        Assert.Contains("connection refused", state.Error);
    }

    [Fact]
    public async Task An_error_page_rather_than_json_fails_the_poll()
    {
        // Some firmwares answer the login page with a 200 and HTML. That must not parse as ok.
        var router = new FakeRouter
        {
            Override = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>login</html>", Encoding.UTF8, "text/html"),
            },
        };
        var client = new PeplinkClient("https://192.168.50.1", "admin", "hunter2", verifyTls: false, http: Client(router));

        var state = await client.PollAsync();

        Assert.False(state.Ok);
        Assert.NotNull(state.Error);
    }

    [Fact]
    public async Task A_missing_router_address_is_refused_before_any_call()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Task.FromResult(new PeplinkClient("", "admin", "hunter2")));
    }

    [Fact]
    public void Speed_units_convert_to_kbps()
    {
        var client = JsonDocument.Parse("""
            { "speed": { "download": 1.5, "upload": 250, "unit": "mbps" } }
            """).RootElement;
        var (down, up) = PeplinkClient.ParseSpeed(client);
        Assert.Equal(1500, down, 3);
        Assert.Equal(250_000, up, 3);

        client = JsonDocument.Parse("""
            { "speed": { "download": 2000, "upload": 1000, "unit": "bps" } }
            """).RootElement;
        (down, up) = PeplinkClient.ParseSpeed(client);
        Assert.Equal(2, down, 3);
        Assert.Equal(1, up, 3);

        // No unit: kbps, the router's default. No speed object at all: zero.
        client = JsonDocument.Parse("""{ "speed": { "download": 10, "upload": 5 } }""").RootElement;
        (down, up) = PeplinkClient.ParseSpeed(client);
        Assert.Equal(10, down, 3);
        Assert.Equal(5, up, 3);
        (down, up) = PeplinkClient.ParseSpeed(JsonDocument.Parse("{}").RootElement);
        Assert.Equal(0, down);
        Assert.Equal(0, up);
    }

    [Fact]
    public void A_wan_answer_with_no_order_array_is_an_empty_list()
    {
        var wan = PeplinkClient.ParseWan(JsonDocument.Parse("""{"stat":"ok","response":{}}""").RootElement);
        Assert.Empty(wan);
        wan = PeplinkClient.ParseWan(JsonDocument.Parse("""{"stat":"ok"}""").RootElement);
        Assert.Empty(wan);
    }

    [Fact]
    public void The_client_list_survives_missing_fields()
    {
        // A router mid-update may answer with half a client object. Nothing may throw.
        var clients = PeplinkClient.ParseClients(JsonDocument.Parse("""
            { "stat": "ok", "response": { "list": [
                { "ip": "192.168.50.40" },
                { "ip": "192.168.50.41", "name": "Phone", "mac": "00:1B:63:11:22:33",
                  "speed": { "download": "120", "upload": "30", "unit": "kbps" } }
            ] } }
            """).RootElement);
        Assert.Equal(2, clients.Count);
        Assert.Equal(120, clients[0].DownKbps, 3); // numbers that arrive as strings still count
        Assert.Equal(30, clients[0].UpKbps, 3);
        Assert.Null(clients[1].Name);
        Assert.Equal(0, clients[1].DownKbps);
    }
}