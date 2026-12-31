using Microsoft.Extensions.Options;

namespace LlmGateway;

/// <summary>Deletes old usage records at start and once a day.</summary>
public sealed class Retention(Store store, IOptions<GatewayOptions> options, TimeProvider time, ILogger<Retention> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.UsageRetentionDays == 0)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), time);
        do
        {
            try
            {
                var deleted = store.DeleteUsage(time.GetUtcNow().AddDays(-options.Value.UsageRetentionDays));
                if (deleted > 0)
                    logger.LogInformation("Deleted {Count} usage records older than {Days} days", deleted, options.Value.UsageRetentionDays);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not delete old usage records");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
