using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>The home location for the map: what is accepted, what is refused, and where it goes.</summary>
public class HomeLocationTests
{
    [Theory]
    [InlineData("39.1, -94.58", 39.1, -94.58)]
    [InlineData("39.1,-94.58", 39.1, -94.58)]
    [InlineData(" 39.1   -94.58 ", 39.1, -94.58)]
    [InlineData("39.1°, -94.58°", 39.1, -94.58)]
    [InlineData("-33.868820, 151.209290", -33.8688, 151.2093)] // pasted from a map: rounded to four places
    [InlineData("90, 180", 90, 180)]
    [InlineData("-90; -180", -90, -180)]
    public void A_pasted_pair_is_read(string text, double lat, double lon)
    {
        var location = HomeLocation.TryParse(text, out var error);
        Assert.Null(error);
        Assert.Equal(new HomeLocation(lat, lon), location);
    }

    [Theory]
    [InlineData("90.5, 10", "Latitude")]
    [InlineData("-91, 10", "Latitude")]
    [InlineData("10, 180.01", "Longitude")]
    [InlineData("10, -200", "Longitude")]
    [InlineData("somewhere nice", "two numbers")]
    [InlineData("39.1", "two numbers")]
    [InlineData("39.1, -94.58, 12", "two numbers")]
    [InlineData("", "two numbers")]
    public void A_pair_that_cannot_be_used_says_why(string text, string reason)
    {
        Assert.Null(HomeLocation.TryParse(text, out var error));
        Assert.Contains(reason, error);
    }

    [Fact]
    public void The_setting_stores_the_pair_tidied_refuses_a_bad_one_and_may_be_empty()
    {
        var definition = SettingsStore.Find(SettingsStore.HomeLocationKey)!;
        Assert.Equal("39.1, -94.58", SettingsStore.Clean(definition, " 39.1,-94.58 "));
        Assert.Equal("", SettingsStore.Clean(definition, ""));
        Assert.Contains("Latitude", Assert.Throws<SettingException>(() => SettingsStore.Clean(definition, "95, 10")).Message);
    }

    [Fact]
    public void The_map_uses_the_setting_and_keeps_its_default_spot_without_one()
    {
        using var store = Store.InMemory();
        var fallback = DashboardConfig.ForLocalService(store);
        Assert.Contains($"lat: {DemoData.Home.Lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}", fallback);

        store.SetSetting(SettingsStore.HomeLocationKey, "39.1, -94.58");
        var config = DashboardConfig.ForLocalService(store);
        Assert.Contains("window.HNM.home = { lat: 39.1, lon: -94.58 };", config);
    }
}
