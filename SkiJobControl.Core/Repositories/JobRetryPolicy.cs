using System.Text;
using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

/// <summary>Shared retry/lease transition logic so File and Oracle repositories behave identically.</summary>
public static class JobRetryPolicy
{
    /// <summary>Size of <c>jobs.last_error</c> in <c>docs/sql/jobs_oracle.sql</c>, which Oracle counts in bytes by default.</summary>
    public const int MaxErrorBytes = 2000;

    /// <summary>Cuts an error message to <see cref="MaxErrorBytes"/> of UTF-8 without splitting a character.</summary>
    public static string? TruncateError(string? error)
    {
        if (error is null || Encoding.UTF8.GetByteCount(error) <= MaxErrorBytes) return error;

        int bytes = 0, length = 0;
        foreach (var rune in error.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > MaxErrorBytes) break;
            length += rune.Utf16SequenceLength;
        }
        return error[..length];
    }

    /// <summary>Applies a failure to the job in place and returns the new status.</summary>
    public static JobStatus ApplyFailure(Job job, string? error, DateTime nowUtc)
    {
        job.LastError = TruncateError(error);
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
