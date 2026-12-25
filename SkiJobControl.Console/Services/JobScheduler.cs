using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Services;

/// <summary>
/// Queues the jobs of due schedules. Several Consoles may do this at once: the job id is derived from the run,
/// so a run is queued once whoever comes first.
/// </summary>
public sealed class JobScheduler(
    IScheduleRepository schedules, IJobRepository jobs, ISystemEventLog events, QueueStatsCache stats, TimeProvider time, ILogger<JobScheduler> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // the file store works synchronously; do not hold up startup
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(ex, "Could not read the schedules"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var schedule in (await schedules.ListAsync(ct)).Where(s => s.Enabled && s.NextRunUtc <= now))
        {
            try { await RunAsync(schedule, now, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Schedule {ScheduleId} could not run; trying again in {Interval}", schedule.ScheduleId, Interval);
            }
        }
    }

    private async Task RunAsync(JobSchedule schedule, DateTime now, CancellationToken ct)
    {
        // From now, not from the missed run: after an outage a schedule runs once instead of catching up on every run.
        var next = CronSchedule.Next(schedule.Cron, schedule.TimeZone, now);
        var jobId = $"{schedule.ScheduleId}_{schedule.NextRunUtc:yyyyMMddHHmm}";

        if (schedule.LastJobId is { } last && last != jobId
            && await jobs.GetJobByIdAsync(last, ct) is { } previous && !previous.Status.IsTerminal())
        {
            if (await schedules.AdvanceAsync(schedule.ScheduleId, schedule.NextRunUtc, next, null, ct))
            {
                await events.WriteAsync(SystemEventLevel.Warn, $"Schedule {schedule.ScheduleId} skipped a run: {last} is still {previous.Status}", ct);
            }
            return;
        }

        try { await jobs.EnqueueJobAsync(CreateJob(schedule, jobId), ct); }
        catch (InvalidOperationException) { } // queued by another Console, or by this one just before it was stopped

        if (await schedules.AdvanceAsync(schedule.ScheduleId, schedule.NextRunUtc, next, jobId, ct))
        {
            stats.Invalidate();
            await events.WriteAsync(SystemEventLevel.Info, $"Schedule {schedule.ScheduleId} queued {jobId}", ct);
        }
    }

    public static Job CreateJob(JobSchedule schedule, string jobId) => new()
    {
        JobId = jobId,
        JobType = schedule.JobType,
        Payload = schedule.Payload,
        Priority = schedule.Priority,
        MaxRetries = schedule.MaxRetries,
        TimeoutSeconds = schedule.TimeoutSeconds
    };
}
