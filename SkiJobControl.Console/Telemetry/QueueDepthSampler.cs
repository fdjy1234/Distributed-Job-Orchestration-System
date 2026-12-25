using Microsoft.Extensions.Options;
using SkiJobControl.Console.Options;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Telemetry;

/// <summary>
/// Reads the queue depth for <see cref="ConsoleMetrics"/> at a fixed interval, so the load on the job store
/// does not depend on how often, or by whom, the anonymous <c>/metrics</c> endpoint is called.
/// </summary>
public sealed class QueueDepthSampler(
    IJobRepository repository, ConsoleMetrics metrics, IOptions<ConsoleOptions> options, ILogger<QueueDepthSampler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.QueueMetricsIntervalSeconds));
        try
        {
            do await SampleOnceAsync(stoppingToken);
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    public async Task SampleOnceAsync(CancellationToken ct)
    {
        try
        {
            metrics.QueueDepth = await repository.GetQueueDepthAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            metrics.QueueDepth = null; // no value rather than an outdated one
            logger.LogWarning(ex, "Could not read the queue depth");
        }
    }
}
