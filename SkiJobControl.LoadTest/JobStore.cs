using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Oracle.ManagedDataAccess.Client;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.LoadTest;

public sealed record FinishedJob(string JobId, JobStatus Status, int Executions, DateTime StartedUtc, DateTime FinishedUtc);

/// <summary>The store under test. Empty when opened and emptied again when disposed.</summary>
public sealed class JobStore : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly string? _oracle;
    private readonly string _folder = Directory.CreateTempSubdirectory("skijob_load_").FullName;

    private JobStore(string? oracle)
    {
        _oracle = oracle;
        if (oracle is null) File.WriteAllText(JobsFile, "[]");
        Jobs = JobRepositoryFactory.Create(new JobRepositoryOptions
        {
            Provider = oracle is null ? JobRepositoryProvider.File : JobRepositoryProvider.Oracle, JobsFilePath = JobsFile, ConnectionString = oracle
        });
    }

    public static async Task<JobStore> OpenAsync(string? oracle)
    {
        var store = new JobStore(string.IsNullOrWhiteSpace(oracle) ? null : oracle);
        var stats = await store.Jobs.GetQueueStatsAsync();
        if (stats.Pending + stats.Processing + stats.Succeeded + stats.Failed > 0)
        {
            Directory.Delete(store._folder, recursive: true);
            throw new InvalidOperationException("The database already contains jobs. Use an empty test database.");
        }
        return store;
    }

    private bool _keepLogs;
    public void KeepLogs() => _keepLogs = true;

    public string Name => _oracle is null ? "File" : "Oracle";
    public IJobRepository Jobs { get; }
    public string Folder => _folder;
    private string JobsFile => Path.Combine(_folder, "jobs.json");

    public Dictionary<string, string> Settings => _oracle is null
        ? new() { ["Repository__Provider"] = "File", ["Repository__JobsFilePath"] = JobsFile }
        : new() { ["Repository__Provider"] = "Oracle", ["Repository__ConnectionString"] = _oracle };

    /// <summary>Adds many jobs at once; through the API this would take longer than the measurement.</summary>
    public async Task SeedAsync(int count, int workMs, bool finished = false)
    {
        if (count == 0) return;
        var payload = Payload(workMs);
        var status = finished ? JobStatus.Succeeded : JobStatus.Pending;
        if (_oracle is null)
        {
            var now = DateTime.UtcNow;
            await File.WriteAllTextAsync(JobsFile, JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i =>
                new Job { JobId = $"SEED_{i}", JobType = "simulation", Payload = payload, Status = status, UpdateTimeUtc = now.AddTicks(i) }), Json));
            return;
        }
        await using var connection = new OracleConnection(_oracle);
        await connection.ExecuteAsync("""
            INSERT INTO jobs (job_id, job_type, payload, status, update_time)
            SELECT 'SEED_' || LEVEL, 'simulation', :payload, :status, SYS_EXTRACT_UTC(SYSTIMESTAMP) FROM dual CONNECT BY LEVEL <= :total
            """, new { payload, status = (int)status, total = count });
        // A production database gathers these every night; without them the optimizer does not know that the table is large.
        await connection.ExecuteAsync("BEGIN DBMS_STATS.GATHER_TABLE_STATS(USER, 'JOBS'); END;");
    }

    public static string Payload(int workMs, bool fail = false) => $$"""{"durationMs":{{workMs}},"steps":2,"fail":{{(fail ? "true" : "false")}}}""";

    public async Task WaitUntilDoneAsync(TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (await Jobs.GetQueueStatsAsync() is var s && s.Pending + s.Processing > 0 && DateTime.UtcNow < end) await Task.Delay(500);
    }

    public async Task<IReadOnlyList<FinishedJob>> LoadFinishedAsync()
    {
        if (_oracle is null)
        {
            return JsonSerializer.Deserialize<List<Job>>(await File.ReadAllTextAsync(JobsFile), Json)!
                .Where(j => j.Executions is [_, ..])
                .Select(j => new FinishedJob(j.JobId, j.Status, j.Executions!.Count, j.Executions[0].StartedUtc, j.Executions[^1].FinishedUtc ?? default)).ToList();
        }
        await using var connection = new OracleConnection(_oracle);
        return (await connection.QueryAsync<(string Id, int Status, int Count, DateTime Started, DateTime? Finished)>("""
            SELECT j.job_id, j.status, COUNT(*), MIN(e.started_at), MAX(e.finished_at)
            FROM jobs j JOIN job_executions e ON e.job_id = j.job_id GROUP BY j.job_id, j.status
            """)).Select(r => new FinishedJob(r.Id, (JobStatus)r.Status, r.Count, r.Started, r.Finished ?? default)).ToList();
    }

    public async Task ClearAsync()
    {
        if (_oracle is null)
        {
            await File.WriteAllTextAsync(JobsFile, "[]");
            return;
        }
        await using var connection = new OracleConnection(_oracle);
        foreach (var table in new[] { "job_dependencies", "job_executions", "jobs" }) await connection.ExecuteAsync($"DELETE FROM {table}");
    }

    public async ValueTask DisposeAsync()
    {
        await ClearAsync();
        if (_keepLogs) Console.WriteLine($"Logs: {_folder}");
        else Directory.Delete(_folder, recursive: true);
    }
}
