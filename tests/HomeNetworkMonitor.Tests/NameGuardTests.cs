using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The shared-name guard, ported from the Python collector's three layers. The rule that matters:
/// a name the router gives to more than one IP is never used - a repeater in repeater mode
/// rewrites client MACs, so one device's name lands on many unrelated IPs.
/// </summary>
public class NameGuardTests
{
    private static ClientInfo Client(string ip, string? name) => new() { Ip = ip, Name = name };

    [Fact]
    public void A_name_on_exactly_one_ip_is_trusted()
    {
        var clients = new[] { Client("192.168.50.10", "Desktop-PC"), Client("192.168.50.11", "Home-Server") };
        var shared = NameGuard.SharedNames(clients);
        Assert.Empty(shared);
        var names = NameGuard.TrustedNames(clients);
        Assert.Equal("Desktop-PC", names["192.168.50.10"]);
        Assert.Equal("Home-Server", names["192.168.50.11"]);
    }

    [Fact]
    public void A_name_on_several_ips_is_dropped_from_the_map()
    {
        // The repeater case: one device's name attached to many unrelated IPs.
        var clients = new[]
        {
            Client("192.168.50.20", "Repeater"),
            Client("192.168.50.21", "Repeater"),
            Client("192.168.50.22", "Laptop"),
        };
        var shared = NameGuard.SharedNames(clients);
        Assert.Contains("Repeater", shared);
        var names = NameGuard.TrustedNames(clients);
        Assert.False(names.ContainsKey("192.168.50.20"));
        Assert.False(names.ContainsKey("192.168.50.21"));
        Assert.Equal("Laptop", names["192.168.50.22"]);
    }

    [Fact]
    public void A_missing_name_is_not_shared_and_not_trusted()
    {
        var clients = new[] { Client("192.168.50.30", null), Client("192.168.50.31", "  "), Client("192.168.50.32", "Tablet") };
        Assert.Empty(NameGuard.SharedNames(clients));
        var names = NameGuard.TrustedNames(clients);
        Assert.Single(names);
        Assert.Equal("Tablet", names["192.168.50.32"]);
    }

    [Fact]
    public void NameOf_shows_a_unique_router_name()
    {
        var router = new Dictionary<string, string> { ["192.168.50.10"] = "Desktop-PC" };
        Assert.Equal("Desktop-PC", NameGuard.NameOf("192.168.50.10", new Dictionary<string, string>(), router));
    }

    [Fact]
    public void NameOf_refuses_a_router_name_shared_by_another_ip()
    {
        // Layer 3: even if a shared name slipped past the backend, it never reaches the page.
        var router = new Dictionary<string, string>
        {
            ["192.168.50.20"] = "Repeater",
            ["192.168.50.21"] = "Repeater",
        };
        Assert.Null(NameGuard.NameOf("192.168.50.20", new Dictionary<string, string>(), router));
        Assert.Null(NameGuard.NameOf("192.168.50.21", new Dictionary<string, string>(), router));
    }

    [Fact]
    public void NameOf_prefers_the_manual_name_even_when_the_router_name_is_shared()
    {
        // The owner typed it: it is a statement about the device, not an observation about the MAC.
        var manual = new Dictionary<string, string> { ["192.168.50.20"] = "My-Printer" };
        var router = new Dictionary<string, string>
        {
            ["192.168.50.20"] = "Repeater",
            ["192.168.50.21"] = "Repeater",
        };
        Assert.Equal("My-Printer", NameGuard.NameOf("192.168.50.20", manual, router));
    }

    [Fact]
    public void NameOf_returns_null_for_an_unknown_or_blank_ip()
    {
        var router = new Dictionary<string, string> { ["192.168.50.10"] = "Desktop-PC" };
        var empty = new Dictionary<string, string>();
        Assert.Null(NameGuard.NameOf(null, empty, router));
        Assert.Null(NameGuard.NameOf("", empty, router));
        Assert.Null(NameGuard.NameOf("192.168.50.99", empty, router));
    }

    [Fact]
    public void Sharing_ignores_case_and_surrounding_space()
    {
        var clients = new[] { Client("192.168.50.40", "laptop"), Client("192.168.50.41", " Laptop ") };
        Assert.Contains("laptop", NameGuard.SharedNames(clients));
        Assert.Empty(NameGuard.TrustedNames(clients));
    }
}