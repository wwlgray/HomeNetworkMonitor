using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// Warnings and errors to a file a day under the data folder (logs/site-yyyyMMdd.log), kept for
/// <see cref="KeepDays"/> days. On a shared host the site's own logs are often out of reach; this
/// is what says why a request answered 500. Only what the site logs goes here - never a request
/// body, a connection string or a password (nothing in the site logs those). A file that cannot be
/// written is skipped quietly: logging never takes the site down.
/// </summary>
public sealed class FileLogProvider(string directory) : ILoggerProvider
{
    public const int KeepDays = 14;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private DateOnly _pruned;

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    public void Dispose() { }

    internal void Write(string category, LogLevel level, string message, Exception? exception)
    {
        var now = DateTime.UtcNow;
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append(' ')
            .Append(level.ToString().ToUpperInvariant()).Append(' ')
            .Append(category).Append(": ").Append(message.Replace('\n', ' '));
        if (exception is not null) line.Append(Environment.NewLine).Append(exception);
        line.Append(Environment.NewLine);
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, $"site-{now:yyyyMMdd}.log"), line.ToString());
                var today = DateOnly.FromDateTime(now);
                if (_pruned != today)
                {
                    _pruned = today;
                    foreach (var old in Directory.GetFiles(directory, "site-*.log").Where(f => File.GetLastWriteTimeUtc(f) < now.AddDays(-KeepDays)))
                        File.Delete(old);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* no log beats no site */ }
        }
    }

    private sealed class FileLogger(FileLogProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            provider.Write(category, logLevel, formatter(state, exception), exception);
        }
    }
}

/// <summary>Whether the site can write to its data folder (the sign-in keys and the log live there).</summary>
public static class DataFolder
{
    public static bool IsWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
