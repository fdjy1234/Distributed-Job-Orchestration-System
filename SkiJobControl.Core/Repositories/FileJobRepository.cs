using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

/// <summary>
/// JSON-file based repository intended for development and tests. Host and Worker run in separate processes,
/// so access is serialized with an exclusively opened lock file next to the jobs file. A named mutex is not enough:
/// containers sharing the jobs file through a volume each have their own mutex namespace.
/// </summary>
public class FileJobRepository : IJobRepository
{
    /// <summary>Environment variable used to share the jobs file path between Host and Worker processes.</summary>
    public const string JobsFileEnvVar = "SKIJOB_JOBS_FILE";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private readonly string _filePath;
    private readonly string _lockPath;
    private readonly TimeProvider _time;

    public FileJobRepository(string? filePath = null, TimeProvider? timeProvider = null, bool seedSampleJobs = true)
    {
        _time = timeProvider ?? TimeProvider.System;
        filePath ??= Environment.GetEnvironmentVariable(JobsFileEnvVar) ?? "jobs_mock.json";
        _filePath = Path.IsPathRooted(filePath)
            ? filePath
            : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filePath));

        _lockPath = _filePath + ".lock";

        // Lets several processes share a file in a folder that does not exist yet (e.g. start_system.bat's shared\).
        if (Path.GetDirectoryName(_filePath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);

        EnsureFileExists(seedSampleJobs);
    }

    public string FilePath => _filePath;

    private DateTime NowUtc => _time.GetUtcNow().UtcDateTime;

    private T WithLock<T>(Func<T> action)
    {
        using (AcquireLock()) return action();
    }

    /// <summary>
    /// Opens the lock file exclusively; closing it, or the death of the process, releases the lock.
    /// The file is never deleted: on Linux another process could then lock the deleted file while a third locks a new one.
    /// </summary>
    private FileStream AcquireLock()
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                // Normally a sharing violation; the inner exception tells when it was something else.
                if (waited.Elapsed > LockTimeout) throw new TimeoutException($"Timed out waiting for lock on {_filePath}", ex);
            }
            Thread.Sleep(Random.Shared.Next(1, 15));
        }
    }

    private void EnsureFileExists(bool seed)
    {
        WithLock(() =>
        {
            if (File.Exists(_filePath)) return true;
            var now = NowUtc;
            var initialJobs = seed
                ? new List<Job>
                {
                    new() { JobId = "JOB_001", JobType = "sync", Payload = "{\"data\":\"user_records\"}", UpdateTimeUtc = now },
                    new() { JobId = "JOB_002", JobType = "report", Payload = "{\"data\":\"monthly_sales\"}", UpdateTimeUtc = now },
                    new() { JobId = "JOB_003", JobType = "cleanup", Payload = "{\"data\":\"temp_files\"}", UpdateTimeUtc = now },
                    new() { JobId = "JOB_004", JobType = "email", Payload = "{\"data\":\"welcome_sequence\"}", UpdateTimeUtc = now },
                    new() { JobId = "JOB_005", JobType = "backup", Payload = "{\"data\":\"db_logs\"}", UpdateTimeUtc = now }
                }
                : new List<Job>();
            SaveJobs(initialJobs);
            return true;
        });
    }

    // Must be called while holding the lock
    private List<Job> ReadJobs()
    {
        var json = File.ReadAllText(_filePath);
        return JsonSerializer.Deserialize<List<Job>>(json, JsonOptions) ?? new List<Job>();
    }

    // Must be called while holding the lock. Write to temp file then replace to avoid torn files.
    private void SaveJobs(List<Job> jobs)
    {
        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(jobs, JsonOptions));
        File.Move(tmp, _filePath, overwrite: true);
    }

    private Task<T> RunLocked<T>(Func<List<Job>, (T result, bool dirty)> body)
    {
        return Task.FromResult(WithLock(() =>
        {
            var jobs = ReadJobs();
            var (result, dirty) = body(jobs);
            if (dirty) SaveJobs(jobs);
            return result;
        }));
    }

    public Task<Job?> DequeueJobAsync(string workerId, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        return RunLocked<Job?>(jobs =>
        {
            var now = NowUtc;
            var job = jobs
                .Where(j => j.Status == JobStatus.Pending && j.IsDue(now))
                .OrderByDescending(j => j.Priority)
                .ThenBy(j => j.UpdateTimeUtc)
                .FirstOrDefault();
            if (job is null) return (null, false);

            job.Status = JobStatus.Processing;
            job.WorkerId = workerId;
            job.ExecutionId = Job.NewExecutionId();
            job.LeaseExpireUtc = now + leaseDuration;
            job.UpdateTimeUtc = now;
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

    public Task<bool> CompleteJobAsync(string jobId, string executionId, CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var job = FindOwned(jobs, jobId, executionId);
            if (job is null) return (false, false);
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
            return (JobRetryPolicy.ApplyFailure(job, error, NowUtc), true);
        });
    }

    public Task<bool> AbortJobAsync(string jobId, string executionId, string? error, CancellationToken ct = default)
    {
        return RunLocked(jobs =>
        {
            var job = FindOwned(jobs, jobId, executionId);
            if (job is null) return (false, false);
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

    public Task<Job?> GetJobByIdAsync(string jobId, CancellationToken ct = default)
    {
        return RunLocked<Job?>(jobs => (jobs.FirstOrDefault(j => j.JobId == jobId), false));
    }

    public Task EnqueueJobAsync(Job job, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(job.JobId);
        return RunLocked(jobs =>
        {
            if (jobs.Any(j => j.JobId == job.JobId)) throw new InvalidOperationException($"Job {job.JobId} already exists");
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
            var old = jobs.Where(j => j.Status is JobStatus.Succeeded or JobStatus.Failed && j.UpdateTimeUtc < finishedBeforeUtc).Take(limit).ToHashSet();
            return (jobs.RemoveAll(old.Contains), old.Count > 0);
        });
    }

    public Task<IReadOnlyList<Job>> ListJobsAsync(JobStatus? status = null, int take = 100, CancellationToken ct = default)
    {
        return RunLocked<IReadOnlyList<Job>>(jobs => (jobs
            .Where(j => status is null || j.Status == status)
            .OrderByDescending(j => j.UpdateTimeUtc)
            .Take(Math.Clamp(take, 1, 1000))
            .ToList(), false));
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
            var due = jobs.Where(j => j.Status == JobStatus.Pending && j.IsDue(now)).ToList();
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
