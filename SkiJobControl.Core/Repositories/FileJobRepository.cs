using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

/// <summary>JSON-file based repository intended for development and tests; see <see cref="JsonFileStore{T}"/> for how processes share it.</summary>
public class FileJobRepository : IJobRepository
{
    /// <summary>Environment variable used to share the jobs file path between Host and Worker processes.</summary>
    public const string JobsFileEnvVar = "SKIJOB_JOBS_FILE";

    private readonly string _filePath;
    private readonly JsonFileStore<Job> _store;
    private readonly TimeProvider _time;

    public FileJobRepository(string? filePath = null, TimeProvider? timeProvider = null, bool seedSampleJobs = true)
    {
        _time = timeProvider ?? TimeProvider.System;
        filePath ??= Environment.GetEnvironmentVariable(JobsFileEnvVar) ?? "jobs_mock.json";
        _filePath = Path.IsPathRooted(filePath)
            ? filePath
            : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filePath));

        _store = new JsonFileStore<Job>(_filePath, () => seedSampleJobs ? SampleJobs(NowUtc) : []);
    }

    public string FilePath => _filePath;

    private DateTime NowUtc => _time.GetUtcNow().UtcDateTime;

    private static List<Job> SampleJobs(DateTime now) =>
    [
        new() { JobId = "JOB_001", JobType = "sync", Payload = "{\"data\":\"user_records\"}", UpdateTimeUtc = now },
        new() { JobId = "JOB_002", JobType = "report", Payload = "{\"data\":\"monthly_sales\"}", UpdateTimeUtc = now },
        new() { JobId = "JOB_003", JobType = "cleanup", Payload = "{\"data\":\"temp_files\"}", UpdateTimeUtc = now },
        new() { JobId = "JOB_004", JobType = "email", Payload = "{\"data\":\"welcome_sequence\"}", UpdateTimeUtc = now },
        new() { JobId = "JOB_005", JobType = "backup", Payload = "{\"data\":\"db_logs\"}", UpdateTimeUtc = now }
    ];

    private Task<T> RunLocked<T>(Func<List<Job>, (T result, bool dirty)> body) => _store.RunAsync(body);

    public Task<Job?> DequeueJobAsync(string workerId, TimeSpan leaseDuration, IReadOnlyCollection<string>? jobTypes = null, CancellationToken ct = default)
    {
        return RunLocked<Job?>(jobs =>
        {
            var now = NowUtc;
            var job = jobs
                .Where(j => j.Status == JobStatus.Pending && j.IsDue(now) && j.WaitingFor.Count == 0
                            && (jobTypes is not { Count: > 0 } || jobTypes.Contains(j.JobType, StringComparer.OrdinalIgnoreCase)))
                .OrderByDescending(j => j.Priority)
                .ThenBy(j => j.UpdateTimeUtc)
                .FirstOrDefault();
            if (job is null) return (null, false);

            job.Status = JobStatus.Processing;
            job.WorkerId = workerId;
            job.ExecutionId = Job.NewExecutionId();
            job.LeaseExpireUtc = now + leaseDuration;
            job.UpdateTimeUtc = now;
            job.Executions = [.. job.Executions ?? [], new JobExecution { ExecutionId = job.ExecutionId, WorkerId = workerId, StartedUtc = now }];
            return (job, true);
        });
    }

    public Task<bool> RenewLeaseAsync(string jobId, string executionId, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var job = FindOwned(jobs, jobId, executionId);
            if (job is null) return (false, false);
            job.LeaseExpireUtc = NowUtc + leaseDuration;
            return (true, true);
        });
    }

    private static Job? FindOwned(List<Job> jobs, string jobId, string executionId) =>
        jobs.FirstOrDefault(j => j.JobId == jobId && j.IsOwnedBy(executionId));

    // Before the job is changed, as that clears ExecutionId.
    private static void FinishExecution(Job job, ExecutionOutcome outcome, string? error, DateTime now)
    {
        if (job.Executions?.FirstOrDefault(e => e.ExecutionId == job.ExecutionId) is not { } execution) return;
        execution.FinishedUtc = now;
        execution.Outcome = outcome;
        execution.Error = JobRetryPolicy.TruncateError(error);
    }

    public Task<bool> CompleteJobAsync(string jobId, string executionId, CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var job = FindOwned(jobs, jobId, executionId);
            if (job is null) return (false, false);
            FinishExecution(job, ExecutionOutcome.Succeeded, null, NowUtc);
            foreach (var next in jobs.Where(j => j.WaitingFor.Contains(jobId)))
            {
                next.WaitingFor = next.WaitingFor.Where(id => id != jobId).ToList();
                if (next.Status == JobStatus.Pending) next.UpdateTimeUtc = NowUtc; // it has been waiting for a worker only from now on
            }
            job.Status = JobStatus.Succeeded;
            job.ExecutionId = null;
            job.LeaseExpireUtc = null;
            job.LastError = null;
            job.UpdateTimeUtc = NowUtc;
            return (true, true);
        });
    }

    public Task<JobStatus?> FailJobAsync(string jobId, string executionId, string? error, CancellationToken ct = default)
    {
        return RunLocked<JobStatus?>(jobs =>
        {
            var job = FindOwned(jobs, jobId, executionId);
            if (job is null) return (null, false);
            FinishExecution(job, ExecutionOutcome.Failed, error, NowUtc);
            return (JobRetryPolicy.ApplyFailure(job, error, NowUtc), true);
        });
    }

    public Task<bool> AbortJobAsync(string jobId, string executionId, string? error, CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var job = FindOwned(jobs, jobId, executionId);
            if (job is null) return (false, false);
            FinishExecution(job, ExecutionOutcome.Terminated, error, NowUtc);
            job.Status = JobStatus.Failed;
            job.ExecutionId = null;
            job.LeaseExpireUtc = null;
            job.LastError = JobRetryPolicy.TruncateError(error);
            job.UpdateTimeUtc = NowUtc;
            return (true, true);
        });
    }

    public Task<bool> ReleaseJobAsync(string jobId, string executionId, CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var job = FindOwned(jobs, jobId, executionId);
            if (job is null) return (false, false);
            FinishExecution(job, ExecutionOutcome.Released, null, NowUtc);
            job.Status = JobStatus.Pending;
            job.WorkerId = null;
            job.ExecutionId = null;
            job.LeaseExpireUtc = null;
            job.UpdateTimeUtc = NowUtc;
            return (true, true);
        });
    }

    public Task<int> ReclaimExpiredLeasesAsync(CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var now = NowUtc;
            int count = 0;
            foreach (var job in jobs.Where(j => j.IsLeaseExpired(now)))
            {
                FinishExecution(job, ExecutionOutcome.LeaseExpired, null, now);
                JobRetryPolicy.ApplyFailure(job, "Lease expired", now);
                count++;
            }
            return (count, count > 0);
        });
    }

    public Task<bool> RequeueFailedJobAsync(string jobId, CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var job = jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job is not { Status: JobStatus.Failed }) return (false, false);
            job.Status = JobStatus.Pending;
            job.RetryCount = 0;
            job.ScheduledAtUtc = null;
            job.WorkerId = null;
            job.ExecutionId = null;
            job.LeaseExpireUtc = null;
            job.UpdateTimeUtc = NowUtc;
            return (true, true);
        });
    }

    public Task<bool> CancelPendingJobAsync(string jobId, string reason, CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            if (jobs.FirstOrDefault(j => j.JobId == jobId) is not { Status: JobStatus.Pending } job) return (false, false);
            job.Status = JobStatus.Failed;
            job.LastError = JobRetryPolicy.TruncateError(reason);
            job.UpdateTimeUtc = NowUtc;
            return (true, true);
        });
    }

    public Task<Job?> GetJobByIdAsync(string jobId, CancellationToken ct = default)
    {
        return RunLocked<Job?>(jobs =>
        {
            var job = jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job is not null) job.Executions ??= [];
            return (job, false);
        });
    }

    public Task EnqueueJobAsync(Job job, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(job.JobId);
        return RunLocked(jobs =>
        {
            if (jobs.Any(j => j.JobId == job.JobId)) throw new InvalidOperationException($"Job {job.JobId} already exists");
            foreach (var id in job.WaitingFor)
            {
                if (jobs.All(j => j.JobId != id)) throw new UnknownDependencyException(id);
            }
            job.WaitingFor = job.WaitingFor.Distinct().Where(id => jobs.First(j => j.JobId == id).Status != JobStatus.Succeeded).ToList();
            job.Executions = null;
            job.Status = JobStatus.Pending;
            job.WorkerId = null;
            job.ExecutionId = null;
            job.LeaseExpireUtc = null;
            job.UpdateTimeUtc = NowUtc;
            jobs.Add(job);
            return (true, true);
        });
    }

    public Task<int> DeleteFinishedJobsAsync(DateTime finishedBeforeUtc, int limit, CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var needed = jobs.SelectMany(j => j.WaitingFor).ToHashSet();
            var old = jobs.Where(j => j.Status.IsTerminal() && j.UpdateTimeUtc < finishedBeforeUtc && !needed.Contains(j.JobId)).Take(limit).ToHashSet();
            return (jobs.RemoveAll(old.Contains), old.Count > 0);
        });
    }

    public Task<IReadOnlyList<Job>> ListJobsAsync(JobStatus? status = null, int take = 100, bool includePayload = true, CancellationToken ct = default)
    {
        return RunLocked<IReadOnlyList<Job>>(jobs =>
        {
            var page = jobs
                .Where(j => status is null || j.Status == status)
                .OrderByDescending(j => j.UpdateTimeUtc)
                .Take(Math.Clamp(take, 1, 1000))
                .ToList();
            foreach (var job in page) // read from the file just now and not saved again
            {
                job.Executions = null;
                if (!includePayload) job.Payload = "";
            }
            return (page, false);
        });
    }

    public Task<QueueStats> GetQueueStatsAsync(CancellationToken ct = default)
    {
        return RunLocked(jobs => (new QueueStats(
            jobs.Count(j => j.Status == JobStatus.Pending),
            jobs.Count(j => j.Status == JobStatus.Processing),
            jobs.Count(j => j.Status == JobStatus.Succeeded),
            jobs.Count(j => j.Status == JobStatus.Failed)), false));
    }

    public Task<QueueDepth> GetQueueDepthAsync(CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var now = DateTime.UtcNow;
            var due = jobs.Where(j => j.Status == JobStatus.Pending && j.IsDue(now) && j.WaitingFor.Count == 0).ToList();
            // Due since it was enqueued (or last changed) or since its scheduled time, whichever came later.
            var oldestWait = due.Count == 0 ? TimeSpan.Zero
                : due.Max(j => now - (j.ScheduledAtUtc > j.UpdateTimeUtc ? j.ScheduledAtUtc.Value : j.UpdateTimeUtc));
            return (new QueueDepth(
                due.Count,
                jobs.Count(j => j.Status == JobStatus.Pending) - due.Count,
                jobs.Count(j => j.Status == JobStatus.Processing),
                oldestWait < TimeSpan.Zero ? TimeSpan.Zero : oldestWait), false);
        });
    }
}
