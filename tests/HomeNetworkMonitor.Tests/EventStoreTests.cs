using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The event store: parsed syslog lines batched in memory, written on flush. The flusher loop
/// is not tested here (it is a one-second sleep around the same calls); the batching and the
/// row shape are.
/// </summary>
public class EventStoreTests : IDisposable
{
    private readonly Store _store = Store.InMemory();

    public void Dispose() => _store.Dispose();

    private static SyslogEntry Fw(string src, string dst, string action = "Denied") => new()
    {
        Kind = "fw", ReceivedAt = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero),
        Severity = 2, Action = action, Direction = "in", Conn = "wan",
        Src = src, Dst = dst, Proto = "TCP", Spt = 443, Dpt = 51234, Len = 60, Ttl = 54,
    };

    private static SyslogEntry Event(string message) => new()
    {
        Kind = "event", ReceivedAt = new DateTimeOffset(2026, 12, 13, 12, 0, 5, TimeSpan.Zero),
        Severity = 5, Message = message,
    };

    [Fact]
    public void Flush_writes_rows_with_the_parsed_fields()
    {
        var events = new EventStore(_store);
        events.Add(Fw("93.184.216.34", "192.168.50.23"));
        events.Add(Event("router WAN up"));
        Assert.Equal(2, events.Flush());

        // Nullable columns: read them with IsDBNull first, or a null throws.
        var row = _store.Query(
            "SELECT kind, severity, action, direction, conn, src, dst, proto, spt, dpt, len, ttl, message FROM events;",
            r =>
            {
                r.Read();
                return (r.GetString(0), r.GetInt64(1),
                        r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                        r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                        r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7),
                        r.GetInt64(8), r.GetInt64(9), r.GetInt64(10), r.GetInt64(11),
                        r.IsDBNull(12) ? null : r.GetString(12));
            });
        Assert.Equal(("fw", 2L, "Denied", "in", "wan", "93.184.216.34", "192.168.50.23", "TCP",
                      443L, 51234L, 60L, 54L, null), row);

        var eventRow = _store.Query(
            "SELECT kind, message FROM events WHERE kind='event';",
            r => { r.Read(); return (r.GetString(0), r.GetString(1)); });
        Assert.Equal(("event", "router WAN up"), eventRow);
    }

    [Fact]
    public void Flush_of_nothing_writes_nothing()
    {
        var events = new EventStore(_store);
        Assert.Equal(0, events.Flush());
        var count = _store.Query("SELECT COUNT(*) FROM events;", r => { r.Read(); return r.GetInt64(0); });
        Assert.Equal(0, count);
    }

    [Fact]
    public void AddRange_skips_blank_events()
    {
        var events = new EventStore(_store);
        events.AddRange([Event("kept"), new SyslogEntry { Kind = "event", ReceivedAt = DateTimeOffset.UtcNow, Message = "   " }]);
        Assert.Equal(1, events.PendingCount);
        events.Flush();
        var count = _store.Query("SELECT COUNT(*) FROM events;", r => { r.Read(); return r.GetInt64(0); });
        Assert.Equal(1, count);
    }

    [Fact]
    public void Timestamps_are_stored_as_unix_seconds()
    {
        var events = new EventStore(_store);
        var when = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        events.Add(new SyslogEntry { Kind = "event", ReceivedAt = when, Message = "x" });
        events.Flush();
        var t = _store.Query("SELECT t FROM events;", r => { r.Read(); return r.GetInt64(0); });
        Assert.Equal(when.ToUnixTimeSeconds(), t);
    }
}