using MemoryWorkbench.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MemoryWorkbench.Api.Jobs;

public sealed class DurableJobWorker(IServiceScopeFactory scopes, ILogger<DurableJobWorker> logger)
    : BackgroundService, IHealthCheck
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FailureInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(90);
    private long lastSuccessfulPoll;
    private int queueUnavailable = 1;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backfilled = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = PollInterval;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var queue = scope.ServiceProvider.GetRequiredService<DurableJobQueue>();
                if (!backfilled)
                {
                    await queue.BackfillAsync(stoppingToken);
                    backfilled = true;
                }

                var processor = scope.ServiceProvider.GetRequiredService<DurableJobProcessor>();
                var worked = await queue.ProcessNextAsync(async (job, cancellationToken) =>
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(JobTimeout);
                    try
                    {
                        await processor.ExecuteAsync(job, timeout.Token);
                        return true;
                    }
                    catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Database and source exceptions can carry sensitive content.
                        logger.LogError("Durable {Kind} job attempt {Attempt} failed ({ExceptionType}); it will retry.",
                            job.Kind, job.Failures + 1, exception.GetType().Name);
                        return false;
                    }
                }, stoppingToken);

                Interlocked.Exchange(ref lastSuccessfulPoll, Environment.TickCount64);
                Volatile.Write(ref queueUnavailable, 0);
                if (worked) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Volatile.Write(ref queueUnavailable, 1);
                delay = FailureInterval;
                logger.LogWarning("The durable job queue is unavailable ({ExceptionType}).", exception.GetType().Name);
            }

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
        Volatile.Write(ref queueUnavailable, 1);
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var ready = Volatile.Read(ref queueUnavailable) == 0
            && Environment.TickCount64 - Interlocked.Read(ref lastSuccessfulPoll) < TimeSpan.FromMinutes(2).TotalMilliseconds;
        return Task.FromResult(ready
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("The durable job worker has no recent successful queue poll."));
    }
}
