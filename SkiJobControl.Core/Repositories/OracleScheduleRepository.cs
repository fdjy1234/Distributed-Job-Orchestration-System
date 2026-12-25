using Dapper;
using Oracle.ManagedDataAccess.Client;
using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

/// <summary>Schedules in the <c>job_schedules</c> table.</summary>
public sealed class OracleScheduleRepository(string connectionString) : IScheduleRepository
{
    private const string Select = @"
        SELECT schedule_id AS ScheduleId, cron AS Cron, time_zone AS TimeZone, job_type AS JobType, payload AS Payload, priority AS Priority,
               max_retries AS MaxRetries, timeout_seconds AS TimeoutSeconds, enabled AS Enabled, next_run AS NextRunUtc, last_job_id AS LastJobId
        FROM job_schedules";

    private Task<OracleConnection> OpenAsync(CancellationToken ct) => OracleSupport.OpenAsync(connectionString, ct);

    public async Task<IReadOnlyList<JobSchedule>> ListAsync(CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        return (await connection.QueryAsync<JobSchedule>(new CommandDefinition($"{Select} ORDER BY schedule_id", cancellationToken: ct))).ToList();
    }

    public async Task<JobSchedule?> GetAsync(string scheduleId, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        return await connection.QueryFirstOrDefaultAsync<JobSchedule>(new CommandDefinition(
            $"{Select} WHERE schedule_id = :scheduleId", new { scheduleId }, cancellationToken: ct));
    }

    public async Task SaveAsync(JobSchedule schedule, CancellationToken ct = default)
    {
        const string update = @"
            UPDATE job_schedules
            SET cron = :Cron, time_zone = :TimeZone, job_type = :JobType, payload = :Payload, priority = :Priority, max_retries = :MaxRetries,
                timeout_seconds = :TimeoutSeconds, enabled = :Enabled, next_run = :NextRunUtc
            WHERE schedule_id = :ScheduleId";
        const string insert = @"
            INSERT INTO job_schedules (schedule_id, cron, time_zone, job_type, payload, priority, max_retries, timeout_seconds, enabled, next_run)
            VALUES (:ScheduleId, :Cron, :TimeZone, :JobType, :Payload, :Priority, :MaxRetries, :TimeoutSeconds, :Enabled, :NextRunUtc)";

        using var connection = await OpenAsync(ct);
        Task<int> Run(string sql) => connection.ExecuteAsync(new CommandDefinition(sql, new
        {
            schedule.ScheduleId, schedule.Cron, schedule.TimeZone, schedule.JobType, Payload = new ClobParameter(schedule.Payload), schedule.Priority,
            schedule.MaxRetries, schedule.TimeoutSeconds, Enabled = schedule.Enabled ? 1 : 0, schedule.NextRunUtc
        }, cancellationToken: ct));

        if (await Run(update) == 1) return;
        try { await Run(insert); }
        catch (OracleException ex) when (ex.Number == 1) { await Run(update); } // created by somebody else in between
    }

    public async Task<bool> DeleteAsync(string scheduleId, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM job_schedules WHERE schedule_id = :scheduleId", new { scheduleId }, cancellationToken: ct)) == 1;
    }

    public async Task<bool> AdvanceAsync(string scheduleId, DateTime run, DateTime next, string? jobId, CancellationToken ct = default)
    {
        using var connection = await OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(@"
            UPDATE job_schedules SET next_run = :nextRun, last_job_id = NVL(:jobId, last_job_id)
            WHERE schedule_id = :scheduleId AND enabled = 1 AND next_run = :thisRun",
            new { nextRun = next, jobId, scheduleId, thisRun = run }, cancellationToken: ct)) == 1;
    }
}
