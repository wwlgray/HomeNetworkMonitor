using System.Net.Http.Json;
using System.Text.Json;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// The Peplink router's local API, port of <c>app/routers/peplink.py</c>. Balance, MAX, B One:
/// the router's own HTTP endpoints, a cookie session, and nothing else. Peplink has no flow or
/// firewall API, so traffic comes from NetFlow and blocked connections from syslog.
///
/// The session cookie is kept between polls, and a poll that comes back "not ok" drops the
/// session and the next poll logs in again - exactly what the Python poller did.
/// </summary>
public sealed class PeplinkClient : IRouterBackendOwner
{
    private readonly HttpClient _http;
    private readonly SocketsHttpHandler? _handler;
    private readonly string _url;
    private readonly string _user;
    private readonly string _password;
    private bool _loggedIn;

    /// <summary>How the settings page and the snapshot name this backend.</summary>
    public const string BackendName = "peplink";

    /// <summary>
    /// <param name="url">The router's address, e.g. https://192.168.50.1. A trailing slash is trimmed.</param>
    /// <param name="verifyTls">False for the router's self-signed certificate, the normal case.
    /// When off, certificate validation is turned off for this client only - the settings page
    /// decides whether that is acceptable.</param>
    /// <param name="http">An already-configured client. Tests pass one with a fake handler; it is
    /// never disposed here, the caller owns it.</param>
    public PeplinkClient(string url, string user, string password, bool verifyTls = false,
                         HttpClient? http = null)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("The router address is empty.", nameof(url));
        _url = url.TrimEnd('/');
        _user = user ?? "";
        _password = password ?? "";
        if (http is not null)
        {
            _http = http;
        }
        else
        {
            _handler = new SocketsHttpHandler
            {
                // CookieContainer keeps the session between polls, like aiohttp's jar.
                UseCookies = true,
                CookieContainer = new System.Net.CookieContainer(),
                SslOptions = new System.Net.Security.SslClientAuthenticationOptions(),
            };
            if (!verifyTls)
                _handler.SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    // The router's certificate is self-signed; the settings page decides whether
                    // to accept it. Off for this client only.
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                };
            _http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(10) };
        }
    }

    public string Name => BackendName;

    /// <summary>
    /// One poll: WAN status, then connected clients. A failed login or a refused call comes back
    /// as <c>Ok = false</c> with the message the router gave; the poller never throws.
    /// </summary>
    public async Task<RouterState> PollAsync(CancellationToken cancellation = default)
    {
        try
        {
            // A session reused from an earlier poll may have expired (the router's web-admin idle
            // timeout governs it). A refused call on a reused session logs in again and asks once
            // more, inside this poll - instead of failing the poll and leaving the next one to
            // log in, which turned every expiry into a blank dashboard.
            var freshLogin = false;
            if (!_loggedIn)
            {
                var error = await LoginAsync(cancellation);
                if (error is not null) return Failed(error);
                freshLogin = true;
            }

            var wan = await GetJsonAsync("/api/status.wan.connection", cancellation);
            if (!IsOk(wan) && !freshLogin)
            {
                var error = await LoginAsync(cancellation);
                if (error is not null) return Failed(error);
                freshLogin = true;
                wan = await GetJsonAsync("/api/status.wan.connection", cancellation);
            }
            if (!IsOk(wan))
            {
                _loggedIn = false; // the next poll logs in again
                return Failed($"wan status: {ErrorMessage(wan) ?? "the router refused the call"}");
            }

            const string clientPath = "/api/status.client?outputWeight=full&activeOnly=yes";
            var clientsJson = await GetJsonAsync(clientPath, cancellation);
            if (!IsOk(clientsJson) && !freshLogin)
            {
                var error = await LoginAsync(cancellation);
                if (error is not null) return Failed(error);
                clientsJson = await GetJsonAsync(clientPath, cancellation);
            }
            if (!IsOk(clientsJson))
            {
                _loggedIn = false;
                return Failed($"client list: {ErrorMessage(clientsJson) ?? "the router refused the call"}");
            }

            var state = new RouterState { Ok = true, Updated = DateTimeOffset.UtcNow };
            state.Wan = ParseWan(wan);
            var clients = ParseClients(clientsJson);
            state.Clients = clients;
            state.DownKbps = clients.Sum(c => c.DownKbps);
            state.UpKbps = clients.Sum(c => c.UpKbps);
            // The WAN cards read per-WAN rates, and `status.wan.connection` does not report any
            // - neither the Python poller nor this port ever read them. Rather than leave the
            // Total card at zero while the client list below it shows live speeds, the sum of
            // the clients' live speeds is reported as the WAN rate: every client rides a WAN,
            // so the sum is the WAN's rate. The per-WAN cards still show a dash - the router
            // does not say which WAN carries which client, and inventing a split would be a
            // guess dressed as data.
            state.WanDownKbps = state.DownKbps;
            state.WanUpKbps = state.UpKbps;
            return state;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            // The router is down, slow, or said something we cannot parse. The Python poller
            // truncated the message to 200 characters; same here.
            _loggedIn = false;
            var message = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message;
            return Failed(message);
        }
    }

    /// <summary>Logs in. Null on success; the reason, ready for the health line, on refusal.</summary>
    private async Task<string?> LoginAsync(CancellationToken cancellation)
    {
        _loggedIn = false;
        var login = await PostJsonAsync("/api/login", new { username = _user, password = _password }, cancellation);
        if (!IsOk(login)) return $"login failed: {ErrorMessage(login) ?? "check the username and password"}";
        _loggedIn = true;
        return null;
    }

    /// <summary>
    /// `status.wan.connection`: the order array names the WAN ids, each id is a key holding the
    /// connection's fields. Port of the <c>wan</c> loop in peplink.py.
    /// </summary>
    public static IReadOnlyList<WanStatus> ParseWan(JsonElement root)
    {
        var wan = new List<WanStatus>();
        // The router wraps every answer in {"stat": "ok", "response": {...}}; the WAN data sits
        // under "response", not at the top level (peplink.py read j["response"]["order"]).
        if (!TryObject(root, out var doc)) return wan;
        if (!doc.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object) return wan;
        if (!response.TryGetProperty("order", out var order) || order.ValueKind != JsonValueKind.Array) return wan;
        foreach (var idElement in order.EnumerateArray())
        {
            var id = idElement.ValueKind == JsonValueKind.Number ? idElement.GetInt32() : 0;
            var key = idElement.ValueKind == JsonValueKind.String ? idElement.GetString()! : id.ToString();
            if (!response.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object) continue;
            wan.Add(new WanStatus
            {
                Id = id,
                Name = GetString(w, "name"),
                Status = GetString(w, "message"),
                Led = GetString(w, "statusLed"),
                Ip = GetString(w, "ip"),
                Type = GetString(w, "type"),
                Mac = GetString(w, "mac"),
                Uptime = GetInt64(w, "uptime"),
                Enable = GetBool(w, "enable"),
                Priority = GetInt32(w, "priority"),
            });
        }
        return wan;
    }

    /// <summary>
    /// `status.client`: the connected-client list. Speeds arrive in the router's own unit
    /// (bps, kbps, Mbps) and are normalised to kbps here, so everything downstream speaks one
    /// unit - the same conversion peplink.py did.
    /// </summary>
    public static IReadOnlyList<ClientInfo> ParseClients(JsonElement root)
    {
        var clients = new List<ClientInfo>();
        // Same envelope as the WAN call: the client list lives under "response", not at the top.
        if (!TryObject(root, out var doc)) return clients;
        if (!doc.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object) return clients;
        if (!response.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array) return clients;
        foreach (var c in list.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object) continue;
            var (down, up) = ParseSpeed(c);
            clients.Add(new ClientInfo
            {
                Ip = GetString(c, "ip"),
                Name = GetString(c, "name"),
                Mac = GetString(c, "mac"),
                Type = GetString(c, "connectionType"),
                Essid = GetString(c, "essid"),
                Active = GetBool(c, "active"),
                DownKbps = down,
                UpKbps = up,
                Signal = c.TryGetProperty("signal", out var signal) && signal.ValueKind == JsonValueKind.Object
                    ? GetInt32(signal, "level")
                    : null,
            });
        }
        // The Python poller sorted by total live speed, busiest first.
        return [.. clients.OrderByDescending(c => c.DownKbps + c.UpKbps)];
    }

    /// <summary>
    /// The speed object: a number plus a unit. Missing fields are zero, an unknown unit is taken
    /// as kbps (the Python default), and the result is in kbps either way.
    /// </summary>
    public static (double Down, double Up) ParseSpeed(JsonElement client)
    {
        if (!client.TryGetProperty("speed", out var speed) || speed.ValueKind != JsonValueKind.Object)
            return (0, 0);
        var unit = (GetString(speed, "unit") ?? "kbps").Trim().ToLowerInvariant();
        var multiplier = unit switch
        {
            "bps" => 1.0 / 1000,
            "kbps" => 1.0,
            "mbps" => 1000.0,
            _ => 1.0,
        };
        return (GetDouble(speed, "download") * multiplier, GetDouble(speed, "upload") * multiplier);
    }

    // ---------------------------------------------------------------- the wire

    private async Task<JsonElement> PostJsonAsync(string path, object body, CancellationToken cancellation)
    {
        using var response = await _http.PostAsJsonAsync(_url + path, body, cancellation);
        return await ReadJsonAsync(response, cancellation);
    }

    private async Task<JsonElement> GetJsonAsync(string path, CancellationToken cancellation)
    {
        using var response = await _http.GetAsync(_url + path, cancellation);
        return await ReadJsonAsync(response, cancellation);
    }

    /// <summary>
    /// The router answers JSON even on HTTP errors, and sometimes answers an HTML error page
    /// with a 200. Both come back as a JsonElement that is not an object, which IsOk treats as
    /// failure - the same as the Python `j.get("stat") != "ok"` guard.
    /// </summary>
    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        var text = await response.Content.ReadAsStringAsync(cancellation);
        try
        {
            // No using: the document must outlive this method - the caller reads its elements
            // after the response has been disposed. The JsonDocument is released when the
            // returned (cloned) element and its document are collected; routers answer small
            // JSON, so the garbage is tiny.
            return JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException)
        {
            return default; // not JSON at all: IsOk fails, the message is the status code
        }
    }

    private static bool IsOk(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("stat", out var stat) &&
        stat.ValueKind == JsonValueKind.String &&
        stat.GetString() == "ok";

    private static string? ErrorMessage(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var message) &&
        message.ValueKind == JsonValueKind.String ? message.GetString() : null;

    private static RouterState Failed(string error) => new()
    {
        Ok = false,
        Error = error.Length > 200 ? error[..200] : error,
    };

    // ---------------------------------------------------------------- json helpers
    // The router's JSON is loose: fields come and go, numbers arrive as strings. Every reader
    // takes what it can and leaves the rest null.

    private static bool TryObject(JsonElement element, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        value = element;
        return true;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? GetBool(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static long? GetInt64(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetInt64(),
            JsonValueKind.String when long.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }

    private static int? GetInt32(JsonElement element, string name)
    {
        var value = GetInt64(element, name);
        return value is > int.MaxValue or < int.MinValue ? null : (int?)value;
    }

    private static double GetDouble(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), out var parsed) => parsed,
            _ => 0,
        };
    }

    /// <summary>
    /// The settings page's "Test" button: log in with the given settings and count the active
    /// clients. Returns the sentence for the page; throws with the reason on refusal, the same
    /// way peplink.py's <c>test()</c> did.
    /// </summary>
    public static async Task<string> TestConnectionAsync(string url, string user, string password,
                                                         bool verifyTls, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("Enter the router address first.");
        var client = new PeplinkClient(url, user, password, verifyTls);
        try
        {
            var state = await client.PollAsync(cancellation);
            if (!state.Ok) throw new InvalidOperationException($"Login refused: {state.Error}");
            return $"Logged in. {state.Clients.Count} active client(s).";
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>
    /// Releases the client's own HTTP handler and client. A client built around a caller-supplied
    /// <see cref="HttpClient"/> is left alone - the caller owns it.
    /// </summary>
    public void Dispose()
    {
        if (_handler is not null) _http.Dispose();
    }
}