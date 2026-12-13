using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The IEEE OUI vendor lookup. The real list ships in assets/oui.txt; these tests use small
/// synthetic tables plus a couple of lines from the real file to prove the parser reads it.
/// </summary>
public class OuiLookupTests
{
    private static OuiLookup Sample() => new(new Dictionary<string, string>
    {
        ["001B63"] = "Apple, Inc.",
        ["F8DB4C"] = "Apple, Inc.",
        ["B827EB"] = "Raspberry Pi Foundation",
    });

    [Fact]
    public void A_known_prefix_finds_its_vendor()
    {
        var oui = Sample();
        Assert.Equal("Apple, Inc.", oui.Lookup("00:1B:63:XX:XX:XX".Replace("XX", "AA")));
        Assert.Equal("Raspberry Pi Foundation", oui.Lookup("b8-27-eb-00-00-00"));
    }

    [Fact]
    public void Formatting_does_not_matter()
    {
        var oui = Sample();
        Assert.Equal(oui.Lookup("001B63AA0000"), oui.Lookup("00:1B:63:AA:00:00"));
        Assert.Equal(oui.Lookup("001B63AA0000"), oui.Lookup("00-1b-63-aa-00-00"));
    }

    [Fact]
    public void An_unknown_prefix_or_bad_mac_yields_null()
    {
        var oui = Sample();
        Assert.Null(oui.Lookup("DE:AD:BE:EF:00:00"));
        Assert.Null(oui.Lookup(null));
        Assert.Null(oui.Lookup(""));
        Assert.Null(oui.Lookup("not-a-mac"));
        Assert.Null(oui.Lookup("001B63")); // too short: no device address, no lookup
    }

    [Fact]
    public void The_parser_reads_the_real_file_format()
    {
        // Two lines in the exact shape of assets/oui.txt: prefix, tab, name.
        var parsed = OuiLookup.Parse([
            "700258\t01DB-METRAVIB",
            "C49313\t100fio networks technology llc",
            "",
            "garbage line without a tab",
            "ZZZZZZ\tnot hex",
        ]);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("01DB-METRAVIB", parsed["700258"]);
        Assert.Equal("100fio networks technology llc", parsed["C49313"]);
    }

    [Fact]
    public void The_bundled_list_loads_and_covers_thousands_of_prefixes()
    {
        var oui = new OuiLookup();
        Assert.True(oui.Count > 20000, $"expected the full IEEE list, got {oui.Count} prefixes");
        // A prefix that is certainly in the IEEE list: Xerox.
        Assert.NotNull(oui.Lookup("08:00:24:00:00:00"));
    }
}