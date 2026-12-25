using System.Data;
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
    private const string SelectColumns = @"
        job_id AS JobId, job_type AS JobType, payload AS Payload, status AS Status, priority AS Priority,
        scheduled_at AS ScheduledAtUtc, worker_id AS WorkerId, execution_id AS ExecutionId, lease_expire AS LeaseExpireUtc,
        retry_count AS RetryCount, max_retries AS MaxRetries, last_error AS LastError, update_time AS UpdateTimeUtc";

    // Fences off executions that lost their lease. A NULL execution_id (or a NULL parameter) never matches.
    private const string OwnedByExecution = "job_id = :jobId AND execution_id = :executionId AND status = 1";

    private readonly string _connectionString;

    public OracleJobRepository(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    private async Task<OracleConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new OracleConnection(_connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    public async Task<Job?> DequeueJobAsync(string workerId, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            // NOTE: Do not use ROWNUM / FETCH FIRST here - Oracle applies them before SKIP LOCKED,
            // so if the first candidate row is locked the query returns nothing.
            // With SKIP LOCKED, rows are locked as they are fetched, so we read only one row.
            var sql = $@"
                SELECT {SelectColumns}
                FROM jobs
                WHERE status = :pending
                  AND (scheduled_at IS NULL OR scheduled_at <= SYS_EXTRACT_UTC(SYSTIMESTAMP))
                ORDER BY priority DESC, update_time
                FOR UPDATE SKIP LOCKED";

            Job? job = null;
            using (var reader = await connection.ExecuteReaderAsync(
                       new CommandDefinition(sql, new { pending = (int)JobStatus.Pending }, transaction, cancellationToken: ct)))
            {
                var parser = reader.GetRowParser<Job>();
                if (await reader.ReadAsync(ct)) job = parser(reader);
            }

            if (job is not null)
            {
                var leaseExpire = DateTime.UtcNow + leaseDuration;
                var executionId = Job.NewExecutionId();
                const string updateSql = @"
                    UPDATE jobs
                    SET status = :processing, worker_id = :workerId, execution_id = :executionId, lease_expire = :leaseExpire,
                        update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
                    WHERE job_id = :jobId";
                await connection.ExecuteAsync(new CommandDefinition(updateSql,
                    new { processing = (int)JobStatus.Processing, workerId, executionId, leaseExpire, jobId = job.JobId },
                    transaction, cancellationToken: ct));

                job.Status = JobStatus.Processing;
                job.WorkerId = workerId;
                job.ExecutionId = executionId;
                job.LeaseExpireUtc = leaseExpire;
            }

            await transaction.CommitAsync(ct);
            return job;
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<bool> RenewLeaseAsync(string jobId, string executionId, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        const string sql = $"UPDATE jobs SET lease_expire = :leaseExpire WHERE {OwnedByExecution}";
        return await connection.ExecuteAsync(new CommandDefinition(sql,
            new { leaseExpire = DateTime.UtcNow + leaseDuration, jobId, executionId }, cancellationToken: ct)) == 1;
    }

    public async Task<bool> CompleteJobAsync(string jobId, string executionId, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        const string sql = $@"
            UPDATE jobs SET status = :succeeded, execution_id = NULL, lease_expire = NULL, last_error = NULL,
                            update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
            WHERE {OwnedByExecution}";
        return await connection.ExecuteAsync(new CommandDefinition(sql,
            new { succeeded = (int)JobStatus.Succeeded, jobId, executionId }, cancellationToken: ct)) == 1;
    }

    public async Task<bool> AbortJobAsync(string jobId, string executionId, string? error, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        const string sql = $@"
            UPDATE jobs SET status = :failed, execution_id = NULL, lease_expire = NULL, last_error = :error,
                            update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
            WHERE {OwnedByExecution}";
        return await connection.ExecuteAsync(new CommandDefinition(sql,
            new { failed = (int)JobStatus.Failed, error = JobRetryPolicy.TruncateError(error), jobId, executionId }, cancellationToken: ct)) == 1;
    }

    public async Task<bool> ReleaseJobAsync(string jobId, string executionId, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        const string sql = $@"
            UPDATE jobs SET status = :pending, worker_id = NULL, execution_id = NULL, lease_expire = NULL,
                            update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
            WHERE {OwnedByExecution}";
        return await connection.ExecuteAsync(new CommandDefinition(sql,
            new { pending = (int)JobStatus.Pending, jobId, executionId }, cancellationToken: ct)) == 1;
    }

    public async Task<JobStatus?> FailJobAsync(string jobId, string executionId, string? error, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            var job = await connection.QueryFirstOrDefaultAsync<Job>(new CommandDefinition(
                $"SELECT {SelectColumns} FROM jobs WHERE {OwnedByExecution} FOR UPDATE", new { jobId, executionId }, transaction, cancellationToken: ct));
            if (job is null)
            {
                await transaction.RollbackAsync(ct);
                return null;
            }

            var status = JobRetryPolicy.ApplyFailure(job, error, DateTime.UtcNow);
            await connection.ExecuteAsync(new CommandDefinition(UpdateFromJobSql, ToUpdateParams(job), transaction, cancellationToken: ct));
            await transaction.CommitAsync(ct);
            return status;
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<int> ReclaimExpiredLeasesAsync(CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            var expired = (await connection.QueryAsync<Job>(new CommandDefinition($@"
                SELECT {SelectColumns} FROM jobs
                WHERE status = :processing AND lease_expire IS NOT NULL AND lease_expire <= SYS_EXTRACT_UTC(SYSTIMESTAMP)
                FOR UPDATE SKIP LOCKED", new { processing = (int)JobStatus.Processing }, transaction, cancellationToken: ct))).ToList();

            var now = DateTime.UtcNow;
            foreach (var job in expired)
            {
                JobRetryPolicy.ApplyFailure(job, "Lease expired", now);
                await connection.ExecuteAsync(new CommandDefinition(UpdateFromJobSql, ToUpdateParams(job), transaction, cancellationToken: ct));
            }
            await transaction.CommitAsync(ct);
            return expired.Count;
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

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

    public async Task<Job?> GetJobByIdAsync(string jobId, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        return await connection.QueryFirstOrDefaultAsync<Job>(new CommandDefinition(
            $"SELECT {SelectColumns} FROM jobs WHERE job_id = :jobId", new { jobId }, cancellationToken: ct));
    }

    public async Task EnqueueJobAsync(Job job, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(job.JobId);
        using var connection = await OpenAsync(ct);
        const string sql = @"
            INSERT INTO jobs (job_id, job_type, payload, status, priority, scheduled_at, retry_count, max_retries, update_time)
            VALUES (:JobId, :JobType, :Payload, :Status, :Priority, :ScheduledAtUtc, 0, :MaxRetries, SYS_EXTRACT_UTC(SYSTIMESTAMP))";
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(sql, new
            {
                job.JobId, job.JobType, Payload = new ClobParameter(job.Payload), Status = (int)JobStatus.Pending, job.Priority, job.ScheduledAtUtc, job.MaxRetries
            }, cancellationToken: ct));
        }
        catch (OracleException ex) when (ex.Number == 1) // ORA-00001 unique constraint
        {
            throw new InvalidOperationException($"Job {job.JobId} already exists", ex);
        }
    }

    public async Task<int> DeleteFinishedJobsAsync(DateTime finishedBeforeUtc, int limit, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM jobs WHERE status IN (:succeeded, :failed) AND update_time < :finishedBefore AND ROWNUM <= :maxRows",
            new { succeeded = (int)JobStatus.Succeeded, failed = (int)JobStatus.Failed, finishedBefore = finishedBeforeUtc, maxRows = limit },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Job>> ListJobsAsync(JobStatus? status = null, int take = 100, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        var sql = $@"
            SELECT {SelectColumns} FROM jobs
            WHERE (:status IS NULL OR status = :status)
            ORDER BY update_time DESC
            FETCH FIRST :take ROWS ONLY";
        var rows = await connection.QueryAsync<Job>(new CommandDefinition(sql,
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
            SELECT COUNT(CASE WHEN status = :pending AND due_at <= now_utc THEN 1 END),
                   COUNT(CASE WHEN status = :pending AND due_at > now_utc THEN 1 END),
                   COUNT(CASE WHEN status = :processing THEN 1 END),
                   ROUND(NVL(MAX(CASE WHEN status = :pending AND due_at <= now_utc THEN (CAST(now_utc AS DATE) - CAST(due_at AS DATE)) * 86400 END), 0))
            FROM (SELECT status, GREATEST(update_time, NVL(scheduled_at, update_time)) AS due_at, SYS_EXTRACT_UTC(SYSTIMESTAMP) AS now_utc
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

    /// <summary>Dapper binds strings as VARCHAR2, which the driver limits to 32767 characters; the API accepts larger payloads.</summary>
    private sealed class ClobParameter(string value) : SqlMapper.ICustomQueryParameter
    {
        public void AddParameter(IDbCommand command, string name) =>
            command.Parameters.Add(new OracleParameter(name, OracleDbType.Clob) { Value = value });
    }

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
