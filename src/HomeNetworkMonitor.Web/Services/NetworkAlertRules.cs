using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The alert rules as home last reported them, and the changes asked for on this site that have
/// not reached home yet. Home owns the rules: a change made here waits in this queue until the next
/// push answer carries it home (within half a minute while home is pushing), and home's next alerts
/// push shows the result. Process memory only.
/// </summary>
public static class NetworkAlertRules
{
    /// <summary>The most changes held for home at once; older ones give way.</summary>
    public const int MaxPending = 20;

    private static readonly object Gate = new();
    private static IReadOnlyList<AlertRuleState>? _rules;
    private static readonly List<AlertRuleChange> Pending = [];

    /// <summary>The rules from home's last alerts push, or null before the first.</summary>
    public static IReadOnlyList<AlertRuleState>? Rules { get { lock (Gate) return _rules; } }

    public static int PendingCount { get { lock (Gate) return Pending.Count; } }

    public static void SetFromHome(IReadOnlyList<AlertRuleState> rules)
    {
        lock (Gate) _rules = [.. rules.Where(r => AlertRules.IsRule(r.Rule)).Take(AlertRules.All.Count)];
    }

    /// <summary>Queues a change for home. False for an unknown rule or a change that changes nothing.</summary>
    public static bool Enqueue(AlertRuleChange change)
    {
        if (change is null || !AlertRules.IsRule(change.Rule) || (change.Enabled is null && change.SnoozeMinutes is null)) return false;
        var clean = change with
        {
            SnoozeMinutes = change.SnoozeMinutes is { } m ? Math.Clamp(m, 0, AlertRules.MaxSnoozeMinutes) : null,
        };
        lock (Gate)
        {
            Pending.Add(clean);
            if (Pending.Count > MaxPending) Pending.RemoveRange(0, Pending.Count - MaxPending);
        }
        return true;
    }

    /// <summary>Hands the queued changes to a push answer, and empties the queue.</summary>
    public static IReadOnlyList<AlertRuleChange> Drain()
    {
        lock (Gate)
        {
            var list = Pending.ToList();
            Pending.Clear();
            return list;
        }
    }

    public static void Reset()
    {
        lock (Gate) { _rules = null; Pending.Clear(); }
    }
}
