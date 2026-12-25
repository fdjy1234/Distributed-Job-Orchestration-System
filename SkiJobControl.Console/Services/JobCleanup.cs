using Microsoft.Extensions.Options;
using SkiJobControl.Console.Options;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Services;

/// <summary>Deletes finished jobs and system events older than <see cref="ConsoleOptions.JobRetentionDays"/>, at startup and then every hour.</summary>
public sealed class JobCleanup(
    IJobRepository repository, ISystemEventStore eventStore, ISystemEventLog events, IOptions<ConsoleOptions> options, ILogger<JobCleanup> logger, TimeProvider time) : BackgroundService
{
    /// <summary>Small enough that a first run on a large table does not hold locks for long.</summary>
    public const int BatchSize = 1000;
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly int _days = options.Value.JobRetentionDays;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_days == 0) return;
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                try { await CleanOnceAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not delete old jobs and events; next attempt in {Interval}", Interval);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    public async Task CleanOnceAsync(CancellationToken ct)
    {
        var cutoff = time.GetUtcNow().UtcDateTime.AddDays(-_days);
        int total = 0, deleted;
        do
        {
            deleted = await repository.DeleteFinishedJobsAsync(cutoff, BatchSize, ct);
            total += deleted;
        }
        while (deleted == BatchSize);

        while (await eventStore.DeleteAsync(cutoff, BatchSize, ct) == BatchSize) { }

        if (total == 0) return;
        logger.LogInformation("Deleted {Count} finished job(s) last updated before {Cutoff:u}", total, cutoff);
        await events.WriteAsync(SystemEventLevel.Info, $"{total} finished job(s) older than {_days} days deleted", ct);
    }
}
