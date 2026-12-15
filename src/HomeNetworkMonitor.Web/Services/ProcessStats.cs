using System.Diagnostics;
using System.Globalization;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// Once a minute, one line of the site's own resource use to logs/process-yyyyMMdd.csv in the data
/// folder: working set, private bytes, the GC heap, whether the process is 64-bit, and when it
/// started (a new start time is a restart or a pool recycle). On a shared host that is the only way
/// to see whether a memory limit is biting. Nothing about the network or the visitor; kept as long as
/// the other logs. A write that fails is skipped.
/// </summary>
public sealed class ProcessStatsLog(DataFolderPath dataFolder) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var folder = Path.Combine(dataFolder.Path, "logs");
        using var timer = new PeriodicTimer(Interval);
        do
        {
            Write(folder, DateTime.UtcNow);
        }
        while (await NextAsync(timer, stoppingToken));
    }

    private static async Task<bool> NextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    internal static string Line(DateTime utc)
    {
        using var p = Process.GetCurrentProcess();
        static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);
        var gc = GC.GetGCMemoryInfo();
        return string.Join(',',
            utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            Mb(p.WorkingSet64), Mb(p.PrivateMemorySize64), Mb(GC.GetTotalMemory(false)),
            Mb(gc.TotalAvailableMemoryBytes), Environment.Is64BitProcess ? "64" : "32",
            p.StartTime.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            p.Threads.Count.ToString(CultureInfo.InvariantCulture));
    }

    public const string Header = "utc,working_set_mb,private_mb,gc_heap_mb,gc_available_mb,bits,process_started_utc,threads";

    internal static void Write(string folder, DateTime utc)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"process-{utc:yyyyMMdd}.csv");
            var line = Line(utc) + Environment.NewLine;
            File.AppendAllText(path, File.Exists(path) ? line : Header + Environment.NewLine + line);
            foreach (var old in Directory.GetFiles(folder, "process-*.csv").Where(f => File.GetLastWriteTimeUtc(f) < utc.AddDays(-FileLogProvider.KeepDays)))
                File.Delete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
