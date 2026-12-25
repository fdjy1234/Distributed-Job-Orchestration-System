using Dapper;
using Oracle.ManagedDataAccess.Client;
using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

/// <summary>
/// Oracle implementation using <c>FOR UPDATE SKIP LOCKED</c> for contention-free dequeue.
/// Expected schema: see <c>docs/sql/jobs_oracle.sql</c>.
/// </summary>
public class OracleJobRepository : IJobRepository
{
    // The CAST keeps the type of priority the same whatever plan Oracle picks. Read through ix_jobs_dequeue (priority DESC) it has
    // no precision; when the plan then changes, the driver returns another type than it announced and every dequeue fails.
    private const string SelectColumns = @"
        job_id AS JobId, job_type AS JobType, payload AS Payload, status AS Status, CAST(priority AS NUMBER(5)) AS Priority,
        scheduled_at AS ScheduledAtUtc, worker_id AS WorkerId, execution_id AS ExecutionId, lease_expire AS LeaseExpireUtc,
        retry_count AS RetryCount, max_retries AS MaxRetries, last_error AS LastError, timeout_seconds AS TimeoutSeconds, update_time AS UpdateTimeUtc";

    // At most EnqueueJobRequest.MaxDependencies ids of 128 characters; ids contain no comma.
    private const string WaitingForColumn = @"
        (SELECT LISTAGG(d.depends_on, ',') WITHIN GROUP (ORDER BY d.depends_on) FROM job_dependencies d WHERE d.job_id = jobs.job_id) AS WaitingForList";

    private sealed class JobRow : Job
    {
        public string? WaitingForList { set => WaitingFor = value?.Split(',') ?? []; }
    }

    // Fences off executions that lost their lease. A NULL execution_id (or a NULL parameter) never matches.
    private const string OwnedByExecution = "job_id = :jobId AND execution_id = :executionId AND status = 1";

    private readonly string _connectionString;

    public OracleJobRepository(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    private Task<OracleConnection> OpenAsync(CancellationToken ct) => OracleSupport.OpenAsync(_connectionString, ct);

    private Task<T> InTransactionAsync<T>(CancellationToken ct, Func<OracleConnection, OracleTransaction, Task<T>> body) =>
        OracleSupport.InTransactionAsync(_connectionString, ct, body);

    public Task<Job?> DequeueJobAsync(string workerId, TimeSpan leaseDuration, IReadOnlyCollection<string>? jobTypes = null, CancellationToken ct = default) =>
        InTransactionAsync(ct, async (connection, transaction) =>
        {
            // NOTE: Do not use ROWNUM / FETCH FIRST here - Oracle applies them before SKIP LOCKED,
            // so if the first candidate row is locked the query returns nothing.
            // With SKIP LOCKED, rows are locked as they are fetched. The driver fetches many at once by default, which would
            // hide those jobs from every other Host: with a short queue they would find nothing although there is work.
            var types = jobTypes?.Select(t => t.ToLowerInvariant()).ToArray() ?? [];
            var sql = $@"
                SELECT {SelectColumns}
                FROM jobs
                WHERE status = :pending
                  AND (scheduled_at IS NULL OR scheduled_at <= SYS_EXTRACT_UTC(SYSTIMESTAMP))
                  AND NOT EXISTS (SELECT 1 FROM job_dependencies d WHERE d.job_id = jobs.job_id)
                  {(types.Length > 0 ? $"AND LOWER(job_type) IN ({string.Join(", ", types.Select((_, i) => $":type{i}"))})" : "")}
                ORDER BY priority DESC, update_time
                FOR UPDATE SKIP LOCKED";

            Job? job = null;
            using (var command = new OracleCommand(sql, connection) { Transaction = transaction, BindByName = true, FetchSize = 1 }) // in bytes: one row
            {
                command.Parameters.Add(new OracleParameter("pending", OracleDbType.Int32) { Value = (int)JobStatus.Pending });
                for (var i = 0; i < types.Length; i++) command.Parameters.Add(new OracleParameter($"type{i}", types[i]));
                using var reader = await command.ExecuteReaderAsync(ct);
                var parser = reader.GetRowParser<Job>();
                if (await reader.ReadAsync(ct)) job = parser(reader);
            }
            if (job is null) return null;

            var leaseExpire = DateTime.UtcNow + leaseDuration;
            var executionId = Job.NewExecutionId();
            await connection.ExecuteAsync(new CommandDefinition(@"
                UPDATE jobs
                SET status = :processing, worker_id = :workerId, execution_id = :executionId, lease_expire = :leaseExpire,
                    update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
                WHERE job_id = :jobId",
                new { processing = (int)JobStatus.Processing, workerId, executionId, leaseExpire, jobId = job.JobId },
                transaction, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO job_executions (execution_id, job_id, worker_id, started_at)
                VALUES (:executionId, :jobId, :workerId, SYS_EXTRACT_UTC(SYSTIMESTAMP))",
                new { executionId, jobId = job.JobId, workerId }, transaction, cancellationToken: ct));

            job.Status = JobStatus.Processing;
            job.WorkerId = workerId;
            job.ExecutionId = executionId;
            job.LeaseExpireUtc = leaseExpire;
            return job;
        });

    public async Task<bool> RenewLeaseAsync(string jobId, string executionId, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        const string sql = $"UPDATE jobs SET lease_expire = :leaseExpire WHERE {OwnedByExecution}";
        return await connection.ExecuteAsync(new CommandDefinition(sql,
            new { leaseExpire = DateTime.UtcNow + leaseDuration, jobId, executionId }, cancellationToken: ct)) == 1;
    }

    public Task<bool> CompleteJobAsync(string jobId, string executionId, CancellationToken ct = default) =>
        InTransactionAsync(ct, async (connection, transaction) =>
        {
            const string sql = $@"
                UPDATE jobs SET status = :succeeded, execution_id = NULL, lease_expire = NULL, last_error = NULL,
                                update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
                WHERE {OwnedByExecution}";
            if (await connection.ExecuteAsync(new CommandDefinition(sql,
                    new { succeeded = (int)JobStatus.Succeeded, jobId, executionId }, transaction, cancellationToken: ct)) != 1) return false;

            await FinishExecutionAsync(connection, transaction, executionId, ExecutionOutcome.Succeeded, null, ct);

            // The jobs waiting for it have been waiting for a worker only from now on. SKIP LOCKED: this only affects their
            // order in the queue, and waiting here while holding this job could deadlock with an enqueue that depends on both.
            var next = (await connection.QueryAsync<string>(new CommandDefinition(@"
                SELECT job_id FROM jobs WHERE status = :pending AND job_id IN (SELECT job_id FROM job_dependencies WHERE depends_on = :jobId)
                FOR UPDATE SKIP LOCKED", new { pending = (int)JobStatus.Pending, jobId }, transaction, cancellationToken: ct))).ToList();
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE jobs SET update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP) WHERE job_id = :id", next.Select(id => new { id }), transaction, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM job_dependencies WHERE depends_on = :jobId", new { jobId }, transaction, cancellationToken: ct));
            return true;
        });

    public Task<bool> AbortJobAsync(string jobId, string executionId, string? error, CancellationToken ct = default) =>
        InTransactionAsync(ct, async (connection, transaction) =>
        {
            const string sql = $@"
                UPDATE jobs SET status = :failed, execution_id = NULL, lease_expire = NULL, last_error = :error,
                                update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
                WHERE {OwnedByExecution}";
            if (await connection.ExecuteAsync(new CommandDefinition(sql,
                    new { failed = (int)JobStatus.Failed, error = JobRetryPolicy.TruncateError(error), jobId, executionId },
                    transaction, cancellationToken: ct)) != 1) return false;
            await FinishExecutionAsync(connection, transaction, executionId, ExecutionOutcome.Terminated, error, ct);
            return true;
        });

    public Task<bool> ReleaseJobAsync(string jobId, string executionId, CancellationToken ct = default) =>
        InTransactionAsync(ct, async (connection, transaction) =>
        {
            const string sql = $@"
                UPDATE jobs SET status = :pending, worker_id = NULL, execution_id = NULL, lease_expire = NULL,
                                update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
                WHERE {OwnedByExecution}";
            if (await connection.ExecuteAsync(new CommandDefinition(sql,
                    new { pending = (int)JobStatus.Pending, jobId, executionId }, transaction, cancellationToken: ct)) != 1) return false;
            await FinishExecutionAsync(connection, transaction, executionId, ExecutionOutcome.Released, null, ct);
            return true;
        });

    public Task<JobStatus?> FailJobAsync(string jobId, string executionId, string? error, CancellationToken ct = default) =>
        InTransactionAsync<JobStatus?>(ct, async (connection, transaction) =>
        {
            var job = await connection.QueryFirstOrDefaultAsync<Job>(new CommandDefinition(
                $"SELECT {SelectColumns} FROM jobs WHERE {OwnedByExecution} FOR UPDATE", new { jobId, executionId }, transaction, cancellationToken: ct));
            if (job is null) return null;

            await FinishExecutionAsync(connection, transaction, executionId, ExecutionOutcome.Failed, error, ct);
            var status = JobRetryPolicy.ApplyFailure(job, error, DateTime.UtcNow);
            await connection.ExecuteAsync(new CommandDefinition(UpdateFromJobSql, ToUpdateParams(job), transaction, cancellationToken: ct));
            return status;
        });

    public Task<int> ReclaimExpiredLeasesAsync(CancellationToken ct = default) =>
        InTransactionAsync(ct, async (connection, transaction) =>
        {
            var expired = (await connection.QueryAsync<Job>(new CommandDefinition($@"
                SELECT {SelectColumns} FROM jobs
                WHERE status = :processing AND lease_expire IS NOT NULL AND lease_expire <= SYS_EXTRACT_UTC(SYSTIMESTAMP)
                FOR UPDATE SKIP LOCKED", new { processing = (int)JobStatus.Processing }, transaction, cancellationToken: ct))).ToList();

            var now = DateTime.UtcNow;
            foreach (var job in expired)
            {
                await FinishExecutionAsync(connection, transaction, job.ExecutionId, ExecutionOutcome.LeaseExpired, null, ct);
                JobRetryPolicy.ApplyFailure(job, "Lease expired", now);
                await connection.ExecuteAsync(new CommandDefinition(UpdateFromJobSql, ToUpdateParams(job), transaction, cancellationToken: ct));
            }
            return expired.Count;
        });

    private static Task FinishExecutionAsync(OracleConnection connection, OracleTransaction transaction, string? executionId,
        ExecutionOutcome outcome, string? error, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition(@"
            UPDATE job_executions SET finished_at = SYS_EXTRACT_UTC(SYSTIMESTAMP), outcome = :outcome, error = :error
            WHERE execution_id = :executionId",
            new { outcome = outcome.ToString(), error = JobRetryPolicy.TruncateError(error), executionId }, transaction, cancellationToken: ct));

    public async Task<bool> RequeueFailedJobAsync(string jobId, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        const string sql = @"
            UPDATE jobs
            SET status = 0, retry_count = 0, scheduled_at = NULL, worker_id = NULL, execution_id = NULL, lease_expire = NULL,
                update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
            WHERE job_id = :jobId AND status = 9";
        return await connection.ExecuteAsync(new CommandDefinition(sql, new { jobId }, cancellationToken: ct)) == 1;
    }

    public async Task<bool> CancelPendingJobAsync(string jobId, string reason, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        const string sql = @"
            UPDATE jobs SET status = :failed, last_error = :error, update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
            WHERE job_id = :jobId AND status = :pending";
        return await connection.ExecuteAsync(new CommandDefinition(sql, new
        {
            failed = (int)JobStatus.Failed, error = JobRetryPolicy.TruncateError(reason), jobId, pending = (int)JobStatus.Pending
        }, cancellationToken: ct)) == 1;
    }

    public async Task<Job?> GetJobByIdAsync(string jobId, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        Job? job = await connection.QueryFirstOrDefaultAsync<JobRow>(new CommandDefinition(
            $"SELECT {SelectColumns}, {WaitingForColumn} FROM jobs WHERE job_id = :jobId", new { jobId }, cancellationToken: ct));
        if (job is null) return null;
        job.Executions = (await connection.QueryAsync<JobExecution>(new CommandDefinition(@"
            SELECT execution_id AS ExecutionId, worker_id AS WorkerId, started_at AS StartedUtc, finished_at AS FinishedUtc, outcome AS Outcome, error AS Error
            FROM job_executions WHERE job_id = :jobId ORDER BY started_at", new { jobId }, cancellationToken: ct))).ToList();
        return job;
    }

    public Task EnqueueJobAsync(Job job, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(job.JobId);
        return InTransactionAsync(ct, async (connection, transaction) =>
        {
            const string sql = @"
                INSERT INTO jobs (job_id, job_type, payload, status, priority, scheduled_at, retry_count, max_retries, timeout_seconds, update_time)
                VALUES (:JobId, :JobType, :Payload, :Status, :Priority, :ScheduledAtUtc, 0, :MaxRetries, :TimeoutSeconds, SYS_EXTRACT_UTC(SYSTIMESTAMP))";
            var waitingFor = new List<string>();
            // The lock keeps the other job from finishing, or being deleted, before this one is registered as waiting for it.
            foreach (var id in job.WaitingFor.Distinct().Order(StringComparer.Ordinal))
            {
                var status = await connection.QueryFirstOrDefaultAsync<int?>(new CommandDefinition(
                    "SELECT status FROM jobs WHERE job_id = :id FOR UPDATE", new { id }, transaction, cancellationToken: ct));
                if (status is null) throw new UnknownDependencyException(id);
                if (status != (int)JobStatus.Succeeded) waitingFor.Add(id);
            }
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(sql, new
                {
                    job.JobId, job.JobType, Payload = new ClobParameter(job.Payload), Status = (int)JobStatus.Pending, job.Priority, job.ScheduledAtUtc,
                    job.MaxRetries, job.TimeoutSeconds
                }, transaction, cancellationToken: ct));
            }
            catch (OracleException ex) when (ex.Number == 1) // ORA-00001 unique constraint
            {
                throw new InvalidOperationException($"Job {job.JobId} already exists", ex);
            }
            foreach (var id in waitingFor)
            {
                await connection.ExecuteAsync(new CommandDefinition("INSERT INTO job_dependencies (job_id, depends_on) VALUES (:JobId, :id)",
                    new { job.JobId, id }, transaction, cancellationToken: ct));
            }
            job.WaitingFor = waitingFor;
            return true;
        });
    }

    public async Task<int> DeleteFinishedJobsAsync(DateTime finishedBeforeUtc, int limit, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM jobs WHERE status IN (:succeeded, :failed) AND update_time < :finishedBefore AND ROWNUM <= :maxRows " +
            "AND NOT EXISTS (SELECT 1 FROM job_dependencies d WHERE d.depends_on = jobs.job_id)",
            new { succeeded = (int)JobStatus.Succeeded, failed = (int)JobStatus.Failed, finishedBefore = finishedBeforeUtc, maxRows = limit },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Job>> ListJobsAsync(JobStatus? status = null, int take = 100, bool includePayload = true, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        var sql = $@"
            SELECT {(includePayload ? SelectColumns : SelectColumns.Replace("payload AS Payload, ", ""))}, {WaitingForColumn} FROM jobs
            WHERE (:status IS NULL OR status = :status)
            ORDER BY update_time DESC
            FETCH FIRST :take ROWS ONLY";
        var rows = await connection.QueryAsync<JobRow>(new CommandDefinition(sql,
            new { status = status.HasValue ? (int?)status.Value : null, take = Math.Clamp(take, 1, 1000) }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<QueueStats> GetQueueStatsAsync(CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<(int Status, int Count)>(new CommandDefinition(
            "SELECT status, COUNT(*) FROM jobs GROUP BY status", cancellationToken: ct));
        var map = rows.ToDictionary(r => (JobStatus)r.Status, r => r.Count);
        return new QueueStats(
            map.GetValueOrDefault(JobStatus.Pending),
            map.GetValueOrDefault(JobStatus.Processing),
            map.GetValueOrDefault(JobStatus.Succeeded),
            map.GetValueOrDefault(JobStatus.Failed));
    }

    public async Task<QueueDepth> GetQueueDepthAsync(CancellationToken ct = default)
    {
        // The due time is computed in the database, whose clock also decides what DequeueJobAsync takes.
        const string sql = @"
            SELECT COUNT(CASE WHEN status = :pending AND blocked = 0 AND due_at <= now_utc THEN 1 END),
                   COUNT(CASE WHEN status = :pending AND (blocked > 0 OR due_at > now_utc) THEN 1 END),
                   COUNT(CASE WHEN status = :processing THEN 1 END),
                   ROUND(NVL(MAX(CASE WHEN status = :pending AND blocked = 0 AND due_at <= now_utc THEN (CAST(now_utc AS DATE) - CAST(due_at AS DATE)) * 86400 END), 0))
            FROM (SELECT status, GREATEST(update_time, NVL(scheduled_at, update_time)) AS due_at, SYS_EXTRACT_UTC(SYSTIMESTAMP) AS now_utc,
                         (SELECT COUNT(*) FROM job_dependencies d WHERE d.job_id = jobs.job_id) AS blocked
                  FROM jobs WHERE status IN (:pending, :processing))";
        using var connection = await OpenAsync(ct);
        var (due, scheduled, processing, oldestWaitSeconds) = await connection.QuerySingleAsync<(int, int, int, double)>(new CommandDefinition(
            sql, new { pending = (int)JobStatus.Pending, processing = (int)JobStatus.Processing }, cancellationToken: ct));
        return new QueueDepth(due, scheduled, processing, TimeSpan.FromSeconds(oldestWaitSeconds));
    }

    private const string UpdateFromJobSql = @"
        UPDATE jobs
        SET status = :Status, worker_id = :WorkerId, execution_id = :ExecutionId, lease_expire = :LeaseExpireUtc, retry_count = :RetryCount,
            scheduled_at = :ScheduledAtUtc, last_error = :LastError, update_time = :UpdateTimeUtc
        WHERE job_id = :JobId";

    private static object ToUpdateParams(Job job) => new
    {
        Status = (int)job.Status,
        job.WorkerId,
        job.ExecutionId,
        job.LeaseExpireUtc,
        job.RetryCount,
        job.ScheduledAtUtc,
        job.LastError,
        job.UpdateTimeUtc,
        job.JobId
    };
}
