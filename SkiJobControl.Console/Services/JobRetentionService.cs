using Microsoft.Extensions.Options;
using SkiJobControl.Console.Options;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Services;

/// <summary>Deletes finished jobs that are older than <see cref="RetentionOptions"/> allows, at startup and then every hour.</summary>
public sealed class JobRetentionService : BackgroundService
{
    /// <summary>Jobs deleted per statement, so a large backlog does not hold locks for long.</summary>
    public const int BatchSize = 1000;

    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IJobRepository _repository;
    private readonly QueueStatsCache _stats;
    private readonly ISystemEventLog _events;
    private readonly RetentionOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<JobRetentionService> _logger;

    public JobRetentionService(IJobRepository repository, QueueStatsCache stats, ISystemEventLog events,
        IOptions<RetentionOptions> options, TimeProvider time, ILogger<JobRetentionService> logger)
    {
        _repository = repository;
        _stats = stats;
        _events = events;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.SucceededDays == 0 && _options.FailedDays == 0)
        {
            _logger.LogInformation("Finished jobs are kept forever; set Retention:SucceededDays / Retention:FailedDays to delete old ones.");
            return;
        }

        await Task.Yield(); // the file store works synchronously; do not hold up startup
        using var timer = new PeriodicTimer(Interval, _time);
        try
        {
            do
            {
                try { await PurgeOnceAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Deleting old jobs failed; trying again in {Interval}", Interval); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    public async Task PurgeOnceAsync(CancellationToken ct)
    {
        await PurgeAsync(JobStatus.Succeeded, _options.SucceededDays, ct);
        await PurgeAsync(JobStatus.Failed, _options.FailedDays, ct);
    }

    private async Task PurgeAsync(JobStatus status, int days, CancellationToken ct)
    {
        if (days == 0) return;

        int total = 0, deleted;
        do
        {
            deleted = await _repository.PurgeFinishedJobsAsync(status, TimeSpan.FromDays(days), BatchSize, ct);
            total += deleted;
        }
        while (deleted == BatchSize);
        if (total == 0) return;

        _stats.Invalidate();
        _logger.LogInformation("Deleted {Count} {Status} job(s) older than {Days} day(s)", total, status, days);
        await _events.WriteAsync(SystemEventLevel.Info, $"Deleted {total} {status} job(s) older than {days} day(s)", ct);
    }
}
