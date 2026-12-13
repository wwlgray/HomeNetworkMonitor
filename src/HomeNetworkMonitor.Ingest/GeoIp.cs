using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using MaxMind.Db;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// Offline GeoIP: the db-ip lite city and ASN mmdb files, downloaded monthly at runtime exactly
/// as the Python collector did (db-ip.com, CC BY 4.0 - the attribution must stay visible in the
/// UI and README). The mmdb files themselves are never committed.
///
/// Lookups go through the MaxMind.Db reader (MIT). A missing file or a missing entry simply
/// yields nulls: geolocation is decoration, never a reason to drop a flow.
/// </summary>
public sealed class GeoIp : IDisposable
{
    /// <summary>How long a downloaded file is trusted before a refresh is attempted (35 days).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(35);

    private readonly string _geoDirectory;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, GeoLocation> _cache = new(StringComparer.Ordinal);
    private readonly object _loadGate = new();

    private Reader? _city;
    private Reader? _asn;
    private string? _cityPath;
    private string? _asnPath;

    public GeoIp(string geoDirectory, HttpClient? http = null)
    {
        ArgumentNullException.ThrowIfNull(geoDirectory);
        _geoDirectory = geoDirectory;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("homenetworkmonitor/1.0 (+self-hosted)");
    }

    public string CityPath => Path.Combine(_geoDirectory, "dbip-city-lite.mmdb");
    public string AsnPath => Path.Combine(_geoDirectory, "dbip-asn-lite.mmdb");

    public bool CityLoaded { get; private set; }
    public bool AsnLoaded { get; private set; }

    /// <summary>
    /// Makes sure both databases exist and are fresh, then loads them. Downloads at most the
    /// current and previous month's file (the same two the Python collector tried), so a monthly
    /// release that slips a week does not break the download. Returns without throwing: a
    /// machine with no internet still runs, it just has no geolocation.
    /// </summary>
    public void Ensure()
    {
        Directory.CreateDirectory(_geoDirectory);
        foreach (var (kind, path) in new[] { ("city", CityPath), ("asn", AsnPath) })
        {
            var stale = !File.Exists(path) ||
                        (DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(path)) > StaleAfter;
            if (stale && !Download(kind, path)) continue;
        }
        Load();
    }

    private bool Download(string kind, string destination)
    {
        var today = DateTime.UtcNow.Date;
        var months = new[] { today, today.AddDays(1 - today.Day).AddDays(-1) }; // this month, last month
        foreach (var month in months)
        {
            var url = $"https://download.db-ip.com/free/dbip-{kind}-lite-{month:yyyy-MM}.mmdb.gz";
            try
            {
                using var response = _http.GetAsync(url).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode) continue;
                var gzippedBytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                using var gzipped = new MemoryStream(gzippedBytes);
                using var gzipStream = new System.IO.Compression.GZipStream(gzipped, System.IO.Compression.CompressionMode.Decompress);
                using var plain = new MemoryStream();
                gzipStream.CopyTo(plain);
                var temp = destination + ".tmp";
                File.WriteAllBytes(temp, plain.ToArray());
                File.Move(temp, destination, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or IOException)
            {
                // Try the previous month; give up silently if neither exists.
            }
        }
        return false;
    }

    /// <summary>(Re)opens the mmdb files. Safe to call repeatedly; clears the lookup cache.</summary>
    public void Load()
    {
        lock (_loadGate)
        {
            _city?.Dispose();
            _asn?.Dispose();
            _city = OpenIfPresent(CityPath, out _cityPath);
            _asn = OpenIfPresent(AsnPath, out _asnPath);
            CityLoaded = _city is not null;
            AsnLoaded = _asn is not null;
            _cache.Clear();
        }
    }

    private static Reader? OpenIfPresent(string path, out string? openedPath)
    {
        openedPath = null;
        if (!File.Exists(path)) return null;
        try
        {
            openedPath = path;
            return new Reader(path, FileAccessMode.MemoryMapped);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            openedPath = null;
            return null;
        }
    }

    /// <summary>
    /// Looks up one address. Never throws; a missing database, a missing entry or a malformed
    /// address all come back as an all-null <see cref="GeoLocation"/>.
    /// </summary>
    public GeoLocation Lookup(string? ip)
    {
        if (string.IsNullOrEmpty(ip)) return GeoLocation.Empty;
        if (!_cache.TryGetValue(ip, out var location))
        {
            location = Query(ip);
            if (_cache.Count > 50_000) _cache.Clear(); // same bound as the Python collector
            _cache[ip] = location;
        }
        return location;
    }

    private GeoLocation Query(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address)) return GeoLocation.Empty;
        string? cc = null, country = null, city = null, region = null, org = null;
        double? lat = null, lon = null;
        long? asn = null;
        try
        {
            Reader? cityReader, asnReader;
            lock (_loadGate) { cityReader = _city; asnReader = _asn; }

            if (cityReader is not null)
            {
                var record = cityReader.Find<CityRecord>(address);
                if (record is not null)
                {
                    cc = record.Country?.IsoCode;
                    country = record.Country?.Names?.En;
                    city = record.City?.En;
                    region = record.Subdivisions is { Count: > 0 }
                        ? record.Subdivisions[0].Names?.En
                        : null;
                    lat = record.Location?.Latitude;
                    lon = record.Location?.Longitude;
                }
            }
            if (asnReader is not null)
            {
                var record = asnReader.Find<AsnRecord>(address);
                if (record is not null)
                {
                    asn = record.Asn;
                    org = record.Org;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or DeserializationException or InvalidDataException)
        {
            // Bad data in the file or a weird address: treat as unknown.
        }
        return new GeoLocation
        {
            Ip = ip, Cc = cc, Country = country, City = city, Region = region,
            Lat = lat, Lon = lon, Asn = asn, Org = org,
        };
    }

    public void Dispose()
    {
        lock (_loadGate)
        {
            _city?.Dispose();
            _asn?.Dispose();
            _city = null;
            _asn = null;
        }
        _http.Dispose();
    }

    // ------------------------------------------------------------- mmdb record models
    // Property names follow the db-ip / GeoIP2 schema; only the fields the collector used.

    // The MaxMind.Db source generator needs these public.
    public sealed class CityRecord
    {
        [MapKey("country")] public CountryRecord? Country { get; init; }
        [MapKey("city")] public NameRecord? City { get; init; }
        [MapKey("subdivisions")] public List<SubdivisionRecord>? Subdivisions { get; init; }
        [MapKey("location")] public LocationRecord? Location { get; init; }
    }

    public sealed class CountryRecord
    {
        [MapKey("iso_code")] public string? IsoCode { get; init; }
        [MapKey("names")] public NameRecord? Names { get; init; }
    }

    public sealed class SubdivisionRecord
    {
        [MapKey("names")] public NameRecord? Names { get; init; }
    }

    public sealed class NameRecord
    {
        [MapKey("en")] public string? En { get; init; }
    }

    public sealed class LocationRecord
    {
        [MapKey("latitude")] public double? Latitude { get; init; }
        [MapKey("longitude")] public double? Longitude { get; init; }
    }

    public sealed class AsnRecord
    {
        [MapKey("autonomous_system_number")] public long? Asn { get; init; }
        [MapKey("autonomous_system_organization")] public string? Org { get; init; }
    }
}

/// <summary>Everything the collector knew about one address. Nulls mean "the database did not say".</summary>
public sealed record GeoLocation
{
    public static readonly GeoLocation Empty = new() { Ip = "" };

    public required string Ip { get; init; }
    public string? Cc { get; init; }
    public string? Country { get; init; }
    public string? City { get; init; }
    public string? Region { get; init; }
    public double? Lat { get; init; }
    public double? Lon { get; init; }
    public long? Asn { get; init; }
    public string? Org { get; init; }
}