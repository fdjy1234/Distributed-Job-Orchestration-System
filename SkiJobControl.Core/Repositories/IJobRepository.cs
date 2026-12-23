using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

public readonly record struct QueueStats(int Pending, int Processing, int Succeeded, int Failed);

/// <summary>Unfinished jobs.</summary>
/// <param name="Due">Pending jobs that could run now, if a worker were free.</param>
/// <param name="Scheduled">Pending jobs whose time has not come: scheduled for later, or backing off before a retry.</param>
/// <param name="OldestWait">How long the longest-waiting due job has been due; zero if there is none.</param>
public sealed record QueueDepth(int Due, int Scheduled, int Processing, TimeSpan OldestWait);

public interface IJobRepository
{
    /// <summary>
    /// Atomically claims the next due <see cref="JobStatus.Pending"/> job (highest priority, oldest first),
    /// marks it <see cref="JobStatus.Processing"/>, grants a lease of <paramref name="leaseDuration"/> and
    /// issues a new <see cref="Job.ExecutionId"/>, which every later call about this execution must present.
    /// </summary>
    Task<Job?> DequeueJobAsync(string workerId, TimeSpan leaseDuration, CancellationToken ct = default);

    /// <summary>Extends the lease. Returns false if <paramref name="executionId"/> no longer owns the job.</summary>
    Task<bool> RenewLeaseAsync(string jobId, string executionId, TimeSpan leaseDuration, CancellationToken ct = default);

    /// <summary>Marks the job succeeded. Returns false, changing nothing, if <paramref name="executionId"/> no longer owns the job.</summary>
    Task<bool> CompleteJobAsync(string jobId, string executionId, CancellationToken ct = default);

    /// <summary>
    /// Marks the job failed. If <c>RetryCount &lt; MaxRetries</c> the job is re-queued as Pending
    /// (with incremented RetryCount) instead. Returns the resulting status, or null, changing nothing,
    /// if <paramref name="executionId"/> no longer owns the job.
    /// </summary>
    Task<JobStatus?> FailJobAsync(string jobId, string executionId, string? error, CancellationToken ct = default);

    /// <summary>
    /// Marks the job permanently failed, whatever its retry budget (operator intent).
    /// Returns false, changing nothing, if <paramref name="executionId"/> no longer owns the job.
    /// </summary>
    Task<bool> AbortJobAsync(string jobId, string executionId, string? error, CancellationToken ct = default);

    /// <summary>
    /// Gives the job back to the queue through no fault of its own (e.g. the Host is stopping): Pending again, due now,
    /// without using a retry. Returns false, changing nothing, if <paramref name="executionId"/> no longer owns the job.
    /// </summary>
    Task<bool> ReleaseJobAsync(string jobId, string executionId, CancellationToken ct = default);

    /// <summary>Returns expired Processing jobs to Pending (or Failed when retries are exhausted). Returns the number of jobs reclaimed.</summary>
    Task<int> ReclaimExpiredLeasesAsync(CancellationToken ct = default);

    /// <summary>
    /// Atomically moves a <see cref="JobStatus.Failed"/> job back to Pending with a fresh retry budget
    /// (RetryCount=0, no schedule delay, no owner). Returns false when the job does not exist or is not Failed.
    /// </summary>
    Task<bool> RequeueFailedJobAsync(string jobId, CancellationToken ct = default);

    /// <summary>
    /// Deletes up to <paramref name="limit"/> Succeeded or Failed jobs that were last updated before <paramref name="finishedBeforeUtc"/>.
    /// Returns how many were deleted. Unfinished jobs are never deleted, however old they are.
    /// </summary>
    Task<int> DeleteFinishedJobsAsync(DateTime finishedBeforeUtc, int limit, CancellationToken ct = default);

    Task<Job?> GetJobByIdAsync(string jobId, CancellationToken ct = default);

    /// <summary>Adds a new job. Throws <see cref="InvalidOperationException"/> if the JobId already exists.</summary>
    Task EnqueueJobAsync(Job job, CancellationToken ct = default);

    /// <summary>Lists jobs (optionally filtered by status), most recently updated first.</summary>
    Task<IReadOnlyList<Job>> ListJobsAsync(JobStatus? status = null, int take = 100, CancellationToken ct = default);

    Task<QueueStats> GetQueueStatsAsync(CancellationToken ct = default);

    /// <summary>Counts unfinished jobs only, so its cost does not grow with the number of finished ones.</summary>
    Task<QueueDepth> GetQueueDepthAsync(CancellationToken ct = default);
}
