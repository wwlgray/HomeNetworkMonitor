namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// Every 30 seconds: checks whether home has gone quiet (or come back), then mails whatever
/// alerts are waiting. A fresh scope per pass, failures logged and backed off like the other
/// monitors.
/// </summary>
public sealed class NetworkAlertService(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    ILogger<NetworkAlertService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = clock.GetUtcNow().UtcDateTime;
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var alerts = scope.ServiceProvider.GetRequiredService<NetworkAlerts>();
                await alerts.CheckHomeSilentAsync(started, stoppingToken);
                await alerts.DispatchEmailsAsync(stoppingToken);
                if (failures > 0) logger.LogInformation("Network alerts recovered after {Failures} failed pass(es).", failures);
                failures = 0;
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
                failures++;
                // The tables may not exist yet (script 030 not applied): say it once in a while,
                // not every 30 seconds.
                if (failures == 1 || failures % 120 == 0)
                    logger.LogError(ex, "Network alerts pass failed ({Failures} consecutive).", failures);
            }
            var delay = failures == 0 ? Interval : TimeSpan.FromSeconds(Math.Min(600, 30 * Math.Pow(2, Math.Min(failures, 5))));
            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
