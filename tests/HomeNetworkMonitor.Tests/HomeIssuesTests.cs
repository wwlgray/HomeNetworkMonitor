using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>The status line's issues: what counts as wrong, the worst first, and an issue keeps
/// the time it was first seen until it clears.</summary>
public class HomeIssuesTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private readonly DeviceInventory _inventory;
    private readonly GeoIp _geo = new(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
    private readonly FakeRouterPoller _router;
    private readonly RadioPoller _radios;
    private readonly SitePublisher _publisher;
    private RouterState _state = Ok();

    public HomeIssuesTests()
    {
        _inventory = new DeviceInventory(_store);
        _router = new FakeRouterPoller(_store, _inventory);
        _router.UseFake(() => _state);
        _radios = new RadioPoller(_store);
        _publisher = new SitePublisher(_store, new IngestHost(_store, _geo, new LiveState()), _inventory, _router);
    }

    public void Dispose()
    {
        _publisher.Dispose();
        _radios.Dispose();
        _router.Dispose();
        _geo.Dispose();
        _store.Dispose();
        GC.SuppressFinalize(this);
    }

    private static RouterState Ok(params WanStatus[] wans) => new()
    {
        Ok = true, Updated = DateTimeOffset.UtcNow,
        Wan = wans.Length > 0 ? wans : [new WanStatus { Id = 1, Name = "Starlink", Status = "Connected", Led = "green", Enable = true }],
    };

    private HomeIssues Issues() => new(_store, _router, _radios, _publisher);

    [Fact]
    public void A_healthy_home_is_all_clear()
    {
        _router.FreezeAfterFirstPoll();
        _router.WaitForFirstPoll();
        Assert.Empty(Issues().Current(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_red_wan_is_critical_standby_is_not_an_issue_and_the_first_seen_time_holds()
    {
        _state = Ok(new WanStatus { Id = 1, Name = "Starlink", Status = "No Cable Detected", Led = "red", Enable = true },
                    new WanStatus { Id = 2, Name = "TMobile", Status = "Standby", Led = "yellow", Enable = true });
        _router.FreezeAfterFirstPoll();
        _router.WaitForFirstPoll();
        var issues = Issues();
        var t0 = DateTimeOffset.UtcNow;
        var first = Assert.Single(issues.Current(t0));
        Assert.Equal(("wan-down:1", "critical", "Starlink is down"), (first.Key, first.Severity, first.Title));
        Assert.Equal(t0, issues.Current(t0.AddMinutes(3)).Single().Since);
        // No address in an issue, ever.
        Assert.DoesNotMatch(@"\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}", first.Title + first.Detail);
    }

    [Fact]
    public void Issues_sort_worst_first()
    {
        Assert.True(HomeIssues.Rank("critical") < HomeIssues.Rank("warning"));
        Assert.True(HomeIssues.Rank("warning") < HomeIssues.Rank("info"));
    }
}
