using Dapper;
using Oracle.ManagedDataAccess.Client;
using SkiJobControl.Console.Controllers;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Tests;

/// <summary>
/// Rules every <see cref="IJobRepository"/> must follow: an execution that lost its lease cannot change a job that now
/// belongs to somebody else, and everything the API accepts can be stored. Run against the file store always, and against Oracle when configured.
/// </summary>
public abstract class JobOwnershipContract
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AlreadyExpired = TimeSpan.FromMinutes(-1);

    protected abstract IJobRepository Repo { get; }

    /// <summary>The same node runs the job twice; the first execution lost its lease. NodeId alone cannot tell them apart.</summary>
    private async Task<(string Stale, string Owner)> ReassignAsync()
    {
        await Repo.EnqueueJobAsync(new Job { JobId = "J", JobType = "noop", Payload = "{}", MaxRetries = 0 });
        var stale = (await Repo.DequeueJobAsync("node-1", AlreadyExpired))!.ExecutionId!;
        Assert.Equal(1, await Repo.ReclaimExpiredLeasesAsync());
        Assert.True(await Repo.RequeueFailedJobAsync("J"));
        var owner = (await Repo.DequeueJobAsync("node-1", Lease))!.ExecutionId!;
        Assert.NotEqual(stale, owner);
        return (stale, owner);
    }

    protected async Task StaleExecution_CannotChangeTheJobCore()
    {
        var (stale, owner) = await ReassignAsync();

        foreach (var id in new[] { stale, "" })
        {
            Assert.False(await Repo.RenewLeaseAsync("J", id, Lease));
            Assert.False(await Repo.CompleteJobAsync("J", id));
            Assert.Null(await Repo.FailJobAsync("J", id, "Cancelled"));
            Assert.False(await Repo.AbortJobAsync("J", id, "Terminated"));
            Assert.False(await Repo.ReleaseJobAsync("J", id));
        }

        var job = await Repo.GetJobByIdAsync("J");
        Assert.True(job!.IsOwnedBy(owner));
        Assert.Equal(0, job.RetryCount);
        Assert.True(await Repo.RenewLeaseAsync("J", owner, Lease));
        Assert.True(await Repo.CompleteJobAsync("J", owner));
        Assert.Equal(JobStatus.Succeeded, (await Repo.GetJobByIdAsync("J"))!.Status);
    }

    protected async Task FinishedJob_CannotBeChangedByItsOwnExecutionCore()
    {
        await Repo.EnqueueJobAsync(new Job { JobId = "J", JobType = "noop", Payload = "{}" });
        var id = (await Repo.DequeueJobAsync("node-1", Lease))!.ExecutionId!;
        Assert.True(await Repo.CompleteJobAsync("J", id));

        // e.g. the worker saved its result and then died before the Host read JobFinished
        Assert.Null(await Repo.FailJobAsync("J", id, "Worker process exited unexpectedly"));
        Assert.False(await Repo.AbortJobAsync("J", id, "Terminated by operator"));
        Assert.Equal(JobStatus.Succeeded, (await Repo.GetJobByIdAsync("J"))!.Status);
    }

    protected async Task Owner_CanFailWithRetry_AndAbortWithoutRetryCore()
    {
        await Repo.EnqueueJobAsync(new Job { JobId = "RETRY", JobType = "noop", Payload = "{}", MaxRetries = 1 });
        var first = await Repo.DequeueJobAsync("node-1", Lease);
        Assert.Equal(JobStatus.Pending, await Repo.FailJobAsync("RETRY", first!.ExecutionId!, "boom"));
        Assert.Null((await Repo.GetJobByIdAsync("RETRY"))!.ExecutionId);

        await Repo.EnqueueJobAsync(new Job { JobId = "ABORT", JobType = "noop", Payload = "{}", MaxRetries = 5 });
        var second = await Repo.DequeueJobAsync("node-1", Lease); // RETRY is still backing off
        Assert.Equal("ABORT", second!.JobId);
        Assert.True(await Repo.AbortJobAsync("ABORT", second.ExecutionId!, "Terminated by operator"));
        var aborted = await Repo.GetJobByIdAsync("ABORT");
        Assert.Equal((JobStatus.Failed, "Terminated by operator"), (aborted!.Status, aborted.LastError));
    }

    protected async Task Owner_CanReleaseWithoutUsingARetryCore()
    {
        await Repo.EnqueueJobAsync(new Job { JobId = "J", JobType = "noop", Payload = "{}", MaxRetries = 0 });
        var id = (await Repo.DequeueJobAsync("node-1", Lease))!.ExecutionId!;

        Assert.True(await Repo.ReleaseJobAsync("J", id));

        var job = (await Repo.GetJobByIdAsync("J"))!;
        Assert.Equal((JobStatus.Pending, 0, null, null, null), (job.Status, job.RetryCount, job.WorkerId, job.ExecutionId, job.LeaseExpireUtc));
        Assert.Equal("J", (await Repo.DequeueJobAsync("node-2", Lease))?.JobId); // due at once
    }

    /// <summary>The largest values <c>POST /api/jobs</c> accepts must fit in every store.</summary>
    protected async Task LargestJobTheApiAccepts_IsStoredUnchangedCore(char payloadChar)
    {
        var job = new Job
        {
            JobId = new string('J', 128),
            JobType = new string('t', 64),
            Payload = $"\"{new string(payloadChar, EnqueueJobRequest.MaxPayloadLength - 2)}\"",
            Priority = -1000,
            MaxRetries = 20
        };
        await Repo.EnqueueJobAsync(job);

        var claimed = (await Repo.DequeueJobAsync(new string('n', 128), Lease))!;
        Assert.Equal((job.JobId, job.JobType, job.Priority, job.MaxRetries), (claimed.JobId, claimed.JobType, claimed.Priority, claimed.MaxRetries));
        Assert.True(job.Payload == claimed.Payload, "payload changed");
        Assert.Equal(job.JobId, Assert.Single(await Repo.ListJobsAsync(JobStatus.Processing)).JobId);
    }

    /// <summary>Error messages come from exceptions, so their length is unbounded. Losing the update would leave the job Processing.</summary>
    protected async Task LongError_IsTruncated_AndTheFailureIsStillRecordedCore()
    {
        var error = "x" + string.Concat(Enumerable.Repeat("錯誤😀", 1000));

        await Repo.EnqueueJobAsync(new Job { JobId = "FAIL", JobType = "noop", Payload = "{}", MaxRetries = 0 });
        var id = (await Repo.DequeueJobAsync("node-1", Lease))!.ExecutionId!;
        Assert.Equal(JobStatus.Failed, await Repo.FailJobAsync("FAIL", id, error));

        await Repo.EnqueueJobAsync(new Job { JobId = "ABORT", JobType = "noop", Payload = "{}" });
        id = (await Repo.DequeueJobAsync("node-1", Lease))!.ExecutionId!;
        Assert.True(await Repo.AbortJobAsync("ABORT", id, error));

        foreach (var jobId in new[] { "FAIL", "ABORT" })
        {
            var stored = (await Repo.GetJobByIdAsync(jobId))!.LastError!;
            Assert.StartsWith(stored, error, StringComparison.Ordinal); // cut between characters, not inside one
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(stored), 1997, 2000);
        }
    }
}

public sealed class FileJobOwnershipTests : JobOwnershipContract, IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"ownership_{Guid.NewGuid():N}.json");

    public FileJobOwnershipTests() => Repo = new FileJobRepository(_file, seedSampleJobs: false);

    protected override IJobRepository Repo { get; }

    [Fact] public Task StaleExecution_CannotChangeTheJob() => StaleExecution_CannotChangeTheJobCore();
    [Fact] public Task FinishedJob_CannotBeChangedByItsOwnExecution() => FinishedJob_CannotBeChangedByItsOwnExecutionCore();
    [Fact] public Task Owner_CanReleaseWithoutUsingARetry() => Owner_CanReleaseWithoutUsingARetryCore();
    [Fact] public Task Owner_CanFailWithRetry_AndAbortWithoutRetry() => Owner_CanFailWithRetry_AndAbortWithoutRetryCore();
    [Theory, InlineData('a'), InlineData('中')] public Task LargestJobTheApiAccepts_IsStoredUnchanged(char payloadChar) => LargestJobTheApiAccepts_IsStoredUnchangedCore(payloadChar);
    [Fact] public Task LongError_IsTruncated_AndTheFailureIsStillRecorded() => LongError_IsTruncated_AndTheFailureIsStillRecordedCore();

    public void Dispose()
    {
        File.Delete(_file);
        File.Delete(_file + ".lock");
    }
}

/// <summary>
/// Needs an Oracle database: set <see cref="OracleFactAttribute.EnvVar"/> to the connection string of an EMPTY TEST schema
/// with <c>docs/sql/jobs_oracle.sql</c> applied. Every test deletes all rows of its <c>jobs</c> table.
/// </summary>
public sealed class OracleJobOwnershipTests : JobOwnershipContract
{
    private IJobRepository? _repo;

    protected override IJobRepository Repo => _repo ??= Create();

    private static OracleJobRepository Create()
    {
        var connectionString = Environment.GetEnvironmentVariable(OracleFactAttribute.EnvVar)!;
        using var connection = new OracleConnection(connectionString);
        connection.Execute("DELETE FROM jobs");
        return new OracleJobRepository(connectionString);
    }

    [OracleFact] public Task StaleExecution_CannotChangeTheJob() => StaleExecution_CannotChangeTheJobCore();
    [OracleFact] public Task FinishedJob_CannotBeChangedByItsOwnExecution() => FinishedJob_CannotBeChangedByItsOwnExecutionCore();
    [OracleFact] public Task Owner_CanReleaseWithoutUsingARetry() => Owner_CanReleaseWithoutUsingARetryCore();
    [OracleFact] public Task Owner_CanFailWithRetry_AndAbortWithoutRetry() => Owner_CanFailWithRetry_AndAbortWithoutRetryCore();
    [OracleTheory, InlineData('a'), InlineData('中')] public Task LargestJobTheApiAccepts_IsStoredUnchanged(char payloadChar) => LargestJobTheApiAccepts_IsStoredUnchangedCore(payloadChar);
    [OracleFact] public Task LongError_IsTruncated_AndTheFailureIsStillRecorded() => LongError_IsTruncated_AndTheFailureIsStillRecordedCore();
}

public sealed class OracleFactAttribute : FactAttribute
{
    public const string EnvVar = "SKIJOB_TEST_ORACLE";

    public OracleFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvVar))) Skip = $"{EnvVar} is not set";
    }
}

public sealed class OracleTheoryAttribute : TheoryAttribute
{
    public OracleTheoryAttribute() => Skip = new OracleFactAttribute().Skip;
}
