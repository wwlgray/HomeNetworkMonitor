namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// Runs <see cref="NetworkRetention.PruneAsync"/> once a day, the way the rest of the
/// hosted services run: a loop over a delay, a fresh scope per pass, failures logged and
/// backed off rather than fatal. The prune is idempotent - running it twice in a day
/// deletes nothing the second time - so a missed pass costs nothing.
/// </summary>
public sealed class NetworkRetentionService(
    IServiceScopeFactory scopeFactory,
    ILogger<NetworkRetentionService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Consecutive failures back off like the other monitors: a database that is down
        // is not pruned, and the log should not fill with the same error every hour.
        const int maxBackoffHours = 24;
        var consecutiveFailures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var retention = scope.ServiceProvider.GetRequiredService<NetworkRetention>();
                var removed = await retention.PruneAsync(stoppingToken);
                if (removed > 0)
                {
                    logger.LogInformation("Network retention pruned {Removed} row(s).", removed);
                }

                if (consecutiveFailures > 0)
                {
                    _ = consecutiveFailures = 0;
                    logger.LogInformation("Network retention recovered after a failed pass.");
                }
            }
            catch (Exception ex) when (stoppingToken.IsCancellationRequested || ex is ObjectDisposedException)
            {
                // Shutting down (or a start that failed and is unwinding): the scope's services
                // are going away. Stop quietly; an error logged now can itself fail and take the
                // host down with an unrelated-looking BackgroundService failure.
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                logger.LogError(ex, "Network retention failed ({FailureCount} consecutive).", consecutiveFailures);
            }

            var hours = consecutiveFailures == 0
                ? Interval.TotalHours
                : Math.Min(maxBackoffHours, Interval.TotalHours * Math.Pow(2, Math.Min(consecutiveFailures, 4)));

            try
            {
                await Task.Delay(TimeSpan.FromHours(hours), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
