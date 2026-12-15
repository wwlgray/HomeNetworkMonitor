using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

public class SettingsStoreTests
{
    /// <summary>The secret, in plain text, exactly as a browser would post it.</summary>
    private const string RouterPassword = "router-hunter2-hunter2";

    private static SettingDefinition Definition(string key) =>
        SettingsStore.Find(key) ?? throw new InvalidOperationException($"No setting named {key}.");

    [Fact]
    public void A_secret_never_comes_back_out_of_the_view()
    {
        using var store = Store.InMemory();
        Assert.True(SettingsStore.Apply(store, Definition(SettingsStore.RouterPasswordKey), RouterPassword));

        var secret = SettingsStore.View(store).Single(s => s.Key == SettingsStore.RouterPasswordKey);

        // This is the guarantee the whole settings page rests on.
        Assert.Null(secret.Value);
        Assert.True(secret.Set);
        Assert.Equal(RouterPassword, store.GetSetting(SettingsStore.RouterPasswordKey));

        // And it is not in the serialised form either.
        var json = System.Text.Json.JsonSerializer.Serialize(SettingsStore.View(store));
        Assert.DoesNotContain(RouterPassword, json);
    }

    [Fact]
    public void A_blank_secret_keeps_what_is_stored()
    {
        using var store = Store.InMemory();
        SettingsStore.Apply(store, Definition(SettingsStore.RouterPasswordKey), RouterPassword);

        // An empty password field on the page means "I'm not changing it", never "clear it".
        Assert.False(SettingsStore.Apply(store, Definition(SettingsStore.RouterPasswordKey), ""));
        Assert.False(SettingsStore.Apply(store, Definition(SettingsStore.RouterPasswordKey), null));
        Assert.Equal(RouterPassword, store.GetSetting(SettingsStore.RouterPasswordKey));
        Assert.True(SettingsStore.View(store).Single(s => s.Key == SettingsStore.RouterPasswordKey).Set);
    }

    [Fact]
    public void A_real_secret_replaces_the_stored_one()
    {
        using var store = Store.InMemory();
        SettingsStore.Apply(store, Definition(SettingsStore.RouterPasswordKey), RouterPassword);
        SettingsStore.Apply(store, Definition(SettingsStore.RouterPasswordKey), "a-different-password");
        Assert.Equal("a-different-password", store.GetSetting(SettingsStore.RouterPasswordKey));
    }

    [Fact]
    public void An_unset_secret_reports_not_set_and_no_value()
    {
        using var store = Store.InMemory();
        var secret = SettingsStore.View(store).Single(s => s.Key == SettingsStore.RouterPasswordKey);
        Assert.Null(secret.Value);
        Assert.False(secret.Set);
    }

    [Fact]
    public void An_ordinary_setting_reads_back_with_its_value()
    {
        using var store = Store.InMemory();
        SettingsStore.Apply(store, Definition(SettingsStore.TitleKey), "Home Network");
        var title = SettingsStore.View(store).Single(s => s.Key == SettingsStore.TitleKey);
        Assert.Equal("Home Network", title.Value);
        Assert.True(title.Set);
        Assert.False(title.FromDefault);
    }

    [Fact]
    public void An_unset_ordinary_setting_shows_its_default_and_says_so()
    {
        using var store = Store.InMemory();
        var title = SettingsStore.View(store).Single(s => s.Key == SettingsStore.TitleKey);
        Assert.Equal("Home Network Monitor", title.Value);
        Assert.True(title.FromDefault);
        Assert.Null(store.GetSetting(SettingsStore.TitleKey));
    }

    [Fact]
    public void A_choice_outside_its_list_is_refused_and_nothing_is_written()
    {
        using var store = Store.InMemory();
        var router = Definition(SettingsStore.RouterKey);
        Assert.Throws<SettingException>(() => SettingsStore.Apply(store, router, "mikrotik"));
        // Nothing was written: the key is still absent, so the view falls back to the default.
        Assert.Null(store.GetSetting(SettingsStore.RouterKey));
        Assert.True(SettingsStore.View(store).Single(s => s.Key == SettingsStore.RouterKey).FromDefault);
        Assert.Equal("peplink", SettingsStore.Clean(router, " peplink "));
    }

    [Fact]
    public void An_address_without_a_scheme_is_refused()
    {
        var address = Definition(SettingsStore.RouterAddressKey);
        Assert.Equal("https://192.168.50.1", SettingsStore.Clean(address, "https://192.168.50.1"));
        Assert.Equal("http://192.168.50.1", SettingsStore.Clean(address, "http://192.168.50.1"));
        Assert.Equal("", SettingsStore.Clean(address, ""));
        Assert.Throws<SettingException>(() => SettingsStore.Clean(address, "192.168.50.1"));
        Assert.Throws<SettingException>(() => SettingsStore.Clean(address, "ftp://192.168.50.1"));
    }

    [Theory]
    [InlineData("1", "1")]
    [InlineData("true", "1")]
    [InlineData("ON", "1")]
    [InlineData("yes", "1")]
    [InlineData("0", "0")]
    [InlineData("", "0")]
    [InlineData("maybe", "0")]
    public void A_boolean_collapses_to_zero_or_one(string raw, string expected) =>
        Assert.Equal(expected, SettingsStore.Clean(Definition(SettingsStore.VerifyTlsKey), raw));

    [Fact]
    public void An_over_long_value_is_refused()
    {
        Assert.Throws<SettingException>(() => SettingsStore.Clean(Definition(SettingsStore.TitleKey), new string('x', 301)));
        Assert.Throws<SettingException>(() => SettingsStore.Clean(Definition(SettingsStore.RouterPasswordKey), new string('x', 301)));
    }

    [Fact]
    public void Every_definition_is_usable()
    {
        using var store = Store.InMemory();
        var keys = SettingsStore.Definitions.Select(d => d.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());

        foreach (var definition in SettingsStore.Definitions)
        {
            Assert.False(string.IsNullOrWhiteSpace(definition.Label));
            Assert.False(string.IsNullOrWhiteSpace(definition.Help));
            if (definition.Kind == SettingKind.Choice) Assert.NotEmpty(definition.Choices!);

            // Whatever the kind, applying a value must not throw for a well-formed input. The address
            // needs its scheme and the home location a lat/lon pair, so the value depends on which key it is.
            var raw = definition.Kind switch
            {
                SettingKind.Choice => definition.Choices!.First(),
                SettingKind.Bool => "1",
                SettingKind.Secret => "generated-key-material",
                SettingKind.Lines => "Name = 1",
                _ => definition.Key.EndsWith("_address", StringComparison.Ordinal) ? "https://192.168.50.1"
                   : definition.Key.EndsWith("_port", StringComparison.Ordinal) ? "2055"
                   : definition.Key.EndsWith("_url", StringComparison.Ordinal) ? "https://example.com"
                   : definition.Key.EndsWith("_percent", StringComparison.Ordinal) ? "80"
                   : definition.Key.EndsWith("_day", StringComparison.Ordinal) ? "1"
                   : definition.Key == SettingsStore.HomeLocationKey ? "39.10, -94.58"
                   : "192.168.50.1",
            };
            Assert.True(SettingsStore.Apply(store, definition, raw));
        }

        // The view covers every definition, in order.
        Assert.Equal(keys, SettingsStore.View(store).Select(v => v.Key));
    }

    [Fact]
    public void Depends_on_names_a_choice_of_another_setting()
    {
        // DependsOn is the value of another setting this one only applies for - "peplink" here means
        // the router setting must be "peplink". It is not the name of a setting, so the check is that
        // some setting offers that value among its choices.
        var offered = SettingsStore.Definitions
            .Where(d => d.Choices is not null)
            .SelectMany(d => d.Choices!)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var definition in SettingsStore.Definitions.Where(d => d.DependsOn is not null))
            Assert.Contains(definition.DependsOn!, offered);
    }
}