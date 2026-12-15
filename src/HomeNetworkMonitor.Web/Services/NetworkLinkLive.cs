using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The site's near-live radio link: who is watching, and the last few minutes of readings home
/// sends while they are. Process memory only - the near-live readings are a view, not history
/// (the five-minute link pushes are stored). When the Link tab asks with viewing=1, the viewer
/// flag stays up for <see cref="ViewerFor"/>; every push answer carries it, and home pushes the
/// link every two seconds while it is up.
/// </summary>
public static class NetworkLinkLive
{
    /// <summary>How long one "I am watching" keeps the flag up. The tab asks every two seconds.</summary>
    public static readonly TimeSpan ViewerFor = TimeSpan.FromSeconds(10);

    /// <summary>How much of the near-live readings is kept.</summary>
    public const int LiveSeconds = 300;

    private static readonly object Gate = new();
    private static DateTimeOffset _viewedUntil;
    private static readonly Dictionary<(string Radio, string End), LinkedList<LinkEnd>> Readings = [];

    /// <summary>Someone has the Link tab open.</summary>
    public static void MarkViewed(DateTimeOffset now)
    {
        lock (Gate) _viewedUntil = now + ViewerFor;
    }

    /// <summary>True while someone has the Link tab open.</summary>
    public static bool ViewerActive(DateTimeOffset now)
    {
        lock (Gate) return now < _viewedUntil;
    }

    /// <summary>Keeps one near-live push's readings; drops what is older than five minutes.</summary>
    public static void Add(IEnumerable<LinkEnd> ends, long nowUnix)
    {
        lock (Gate)
        {
            foreach (var e in ends)
            {
                if (!Readings.TryGetValue((e.Radio, e.End), out var list)) Readings[(e.Radio, e.End)] = list = new();
                if (list.Last is { } last && last.Value.T >= e.T) continue; // repeated or out of order
                list.AddLast(e);
            }
            foreach (var list in Readings.Values)
                while (list.First is { } first && first.Value.T < nowUnix - LiveSeconds) list.RemoveFirst();
        }
    }

    /// <summary>One end's near-live readings since <paramref name="since"/>, oldest first.</summary>
    public static IReadOnlyList<LinkEnd> Since(string radio, string end, long since)
    {
        lock (Gate)
            return Readings.TryGetValue((radio, end), out var list) ? [.. list.Where(e => e.T >= since)] : [];
    }

    private static readonly Dictionary<string, RadioInfo> Info = [];

    /// <summary>Keeps each radio's newest details (model, firmware, modes, CPU, bytes) for the PTP
    /// Link cards. Memory only: after a restart the cards fill in again with home's next link push.
    /// Any MAC is dropped here too, whatever home sent.</summary>
    public static void AddInfo(IEnumerable<RadioInfo> info)
    {
        lock (Gate)
            foreach (var i in info)
                if (i.Radio is "a" or "b" && (!Info.TryGetValue(i.Radio, out var had) || had.T <= i.T)) Info[i.Radio] = i.WithoutMacs();
    }

    /// <summary>A radio's newest details, or null before home has sent any.</summary>
    public static RadioInfo? InfoOf(string radio) { lock (Gate) return Info.TryGetValue(radio, out var i) ? i : null; }

    /// <summary>For the tests: forget everything.</summary>
    public static void Reset()
    {
        lock (Gate) { _viewedUntil = default; Readings.Clear(); Info.Clear(); }
    }
}
