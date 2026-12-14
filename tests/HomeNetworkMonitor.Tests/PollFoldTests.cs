using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// What the dashboard reads when polls fail. A router that refuses one call in three still has a
/// known client list: the last good picture is held for a minute, the failures are counted, and
/// past the minute the failure shows as it is.
/// </summary>
public class PollFoldTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static RouterState Good(DateTimeOffset at, int clients) => new()
    {
        Ok = true,
        Updated = at,
        Wan = [new WanStatus { Id = 1, Name = "WAN 1", Status = "Connected" }],
        Clients = [.. Enumerable.Range(1, clients).Select(i => new ClientInfo { Ip = $"192.0.2.{i}", Mac = $"02:00:5E:00:00:{i:X2}" })],
        WanDownKbps = 1200,
    };

    private static RouterState Failed(string error) => new() { Ok = false, Error = error };

    [Fact]
    public void A_good_poll_is_shown_as_it_is()
    {
        var fold = new PollFold();
        var shown = fold.Apply(Good(T0, 5), T0);
        Assert.True(shown.Ok);
        Assert.Equal(5, shown.Clients.Count);
        Assert.Equal(0, fold.Health.Failures);
    }

    [Fact]
    public void A_failed_poll_within_the_hold_keeps_the_last_good_clients_and_carries_the_error()
    {
        var fold = new PollFold();
        fold.Apply(Good(T0, 7), T0);

        var shown = fold.Apply(Failed("client list: Unauthorized"), T0.AddSeconds(8));

        Assert.True(shown.Ok);
        Assert.Equal(7, shown.Clients.Count);
        Assert.Single(shown.Wan);
        Assert.Equal(1200, shown.WanDownKbps);
        Assert.Equal(T0, shown.Updated); // the picture's own time, not the failed poll's
        Assert.Equal("client list: Unauthorized", shown.Error);

        var health = fold.Health;
        Assert.Equal(2, health.Polls);
        Assert.Equal(1, health.Failures);
        Assert.Equal(1, health.ConsecutiveFailures);
        Assert.Equal("client list: Unauthorized", health.LastError);
        Assert.Equal(T0, health.LastOkAt);
    }

    [Fact]
    public void Past_the_hold_the_failure_is_shown_as_it_is()
    {
        var fold = new PollFold();
        fold.Apply(Good(T0, 7), T0);

        var shown = fold.Apply(Failed("router down"), T0 + PollFold.HoldLastGoodFor + TimeSpan.FromSeconds(1));

        Assert.False(shown.Ok);
        Assert.Empty(shown.Clients);
        Assert.Equal("router down", shown.Error);
    }

    [Fact]
    public void A_failure_with_no_good_poll_before_it_is_shown_as_it_is()
    {
        var fold = new PollFold();
        var shown = fold.Apply(Failed("login failed"), T0);
        Assert.False(shown.Ok);
        Assert.Empty(shown.Clients);
    }

    [Fact]
    public void A_good_poll_ends_the_run_of_failures()
    {
        var fold = new PollFold();
        fold.Apply(Good(T0, 3), T0);
        fold.Apply(Failed("x"), T0.AddSeconds(7));
        fold.Apply(Failed("x"), T0.AddSeconds(14));
        Assert.Equal(2, fold.Health.ConsecutiveFailures);

        var shown = fold.Apply(Good(T0.AddSeconds(21), 4), T0.AddSeconds(21));

        Assert.Equal(4, shown.Clients.Count);
        Assert.Null(shown.Error);
        Assert.Equal(0, fold.Health.ConsecutiveFailures);
        Assert.Equal(2, fold.Health.Failures);
    }
}
