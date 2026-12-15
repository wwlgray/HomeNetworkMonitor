using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// Where home is, for the map: the point traffic arcs start from, the globe centres on, and the
/// HOME marker sits on. Set at home and pushed with each snapshot, so the hosted map uses it too.
/// It is never shown on a public page, and nothing logs it. A nearby point is enough - the map is
/// drawn at country scale and never needs a street.
/// </summary>
public sealed partial record HomeLocation(
    [property: JsonPropertyName("lat")] double Lat,
    [property: JsonPropertyName("lon")] double Lon)
{
    /// <summary>How many decimals are kept: four is about ten metres, more than the map can show.</summary>
    public const int Decimals = 4;

    /// <summary>
    /// Reads "lat, lon" as typed or pasted from a map: "28.3, -81.6", "28.3 -81.6",
    /// "28.3,-81.6", or with a degree sign. Latitude -90..90, longitude -180..180.
    /// Returns null and a reason when it cannot be used.
    /// </summary>
    public static HomeLocation? TryParse(string? text, out string? error)
    {
        error = null;
        var value = (text ?? "").Trim().Replace("°", "", StringComparison.Ordinal);
        var match = Pair().Match(value);
        if (!match.Success)
        {
            error = "Enter latitude and longitude as two numbers, for example 39.10, -94.58.";
            return null;
        }
        if (!double.TryParse(match.Groups["lat"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
            || !double.TryParse(match.Groups["lon"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
        {
            error = "Enter latitude and longitude as two numbers, for example 39.10, -94.58.";
            return null;
        }
        return Validate(lat, lon, out error);
    }

    /// <summary>The location when both numbers are in range (and finite), else null and a reason.</summary>
    public static HomeLocation? Validate(double lat, double lon, out string? error)
    {
        error = null;
        if (!double.IsFinite(lat) || lat is < -90 or > 90)
        {
            error = "Latitude must be from -90 to 90.";
            return null;
        }
        if (!double.IsFinite(lon) || lon is < -180 or > 180)
        {
            error = "Longitude must be from -180 to 180.";
            return null;
        }
        return new HomeLocation(Math.Round(lat, Decimals), Math.Round(lon, Decimals));
    }

    /// <summary>"lat, lon", the form it is stored and shown in.</summary>
    public override string ToString() =>
        Lat.ToString(CultureInfo.InvariantCulture) + ", " + Lon.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^(?<lat>[-+]?\d+(?:\.\d+)?)\s*[,;\s]\s*(?<lon>[-+]?\d+(?:\.\d+)?)$")]
    private static partial Regex Pair();
}
