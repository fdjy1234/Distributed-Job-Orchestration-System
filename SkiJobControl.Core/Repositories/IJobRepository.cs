using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

public readonly record struct QueueStats(int Pending, int Processing, int Succeeded, int Failed);

public interface IJobRepository
{
    /// <summary>
    /// Atomically claims the next due <see cref="JobStatus.Pending"/> job (highest priority, oldest first),
    /// marks it <see cref="JobStatus.Processing"/> and grants a lease of <paramref name="leaseDuration"/>.
    /// </summary>
    Task<Job?> DequeueJobAsync(string workerId, TimeSpan leaseDuration, CancellationToken ct = default);

    /// <summary>Extends the lease of a processing job. Returns false if the job is no longer owned by <paramref name="workerId"/>.</summary>
    Task<bool> RenewLeaseAsync(string jobId, string workerId, TimeSpan leaseDuration, CancellationToken ct = default);

    Task CompleteJobAsync(string jobId, CancellationToken ct = default);

    /// <summary>
    /// Marks the job failed. If <c>RetryCount &lt; MaxRetries</c> the job is re-queued as Pending
    /// (with incremented RetryCount) instead. Returns the resulting status.
    /// </summary>
    Task<JobStatus> FailJobAsync(string jobId, string? error, CancellationToken ct = default);

    /// <summary>Returns expired Processing jobs to Pending (or Failed when retries are exhausted). Returns the number of jobs reclaimed.</summary>
    Task<int> ReclaimExpiredLeasesAsync(CancellationToken ct = default);

    Task UpdateJobStatusAsync(string jobId, JobStatus status, string? workerId = null, CancellationToken ct = default);

    /// <summary>
    /// Atomically moves a <see cref="JobStatus.Failed"/> job back to Pending with a fresh retry budget
    /// (RetryCount=0, no schedule delay, no owner). Returns false when the job does not exist or is not Failed.
    /// </summary>
    Task<bool> RequeueFailedJobAsync(string jobId, CancellationToken ct = default);

    Task<Job?> GetJobByIdAsync(string jobId, CancellationToken ct = default);

    /// <summary>Adds a new job. Throws <see cref="InvalidOperationException"/> if the JobId already exists.</summary>
    Task EnqueueJobAsync(Job job, CancellationToken ct = default);

    /// <summary>Lists jobs (optionally filtered by status), most recently updated first.</summary>
    Task<IReadOnlyList<Job>> ListJobsAsync(JobStatus? status = null, int take = 100, CancellationToken ct = default);

    Task<QueueStats> GetQueueStatsAsync(CancellationToken ct = default);
}
