using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

/// <summary>Shared retry/lease transition logic so File and Oracle repositories behave identically.</summary>
public static class JobRetryPolicy
{
    /// <summary>Applies a failure to the job in place and returns the new status.</summary>
    public static JobStatus ApplyFailure(Job job, string? error, DateTime nowUtc)
    {
        job.LastError = error;
        job.WorkerId = null;
        job.ExecutionId = null;
        job.LeaseExpireUtc = null;
        job.UpdateTimeUtc = nowUtc;

        if (job.RetryCount < job.MaxRetries)
        {
            job.RetryCount++;
            job.Status = JobStatus.Pending;
            // Exponential backoff: 5s, 10s, 20s ... capped at 5 minutes
            var delay = TimeSpan.FromSeconds(Math.Min(5 * Math.Pow(2, job.RetryCount - 1), 300));
            job.ScheduledAtUtc = nowUtc + delay;
        }
        else
        {
            job.Status = JobStatus.Failed;
        }
        return job.Status;
    }
}
