using Dapper;
using Oracle.ManagedDataAccess.Client;
using SkiJobControl.Console.Controllers;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Tests;

/// <summary>
/// Rules every <see cref="IJobRepository"/> must follow, e.g. an execution that lost its lease cannot change a job that now
/// belongs to somebody else, and everything the API accepts can be stored. Run against the file store always, and against Oracle when configured.
/// </summary>
public abstract class JobRepositoryContract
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

    protected async Task Dequeue_TakesTheHighestPriorityThenTheOldest_AndSkipsJobsNotDueCore()
    {
        await Repo.EnqueueJobAsync(new Job { JobId = "LOW", JobType = "noop", Payload = "{}" });
        await Repo.EnqueueJobAsync(new Job { JobId = "FUTURE", JobType = "noop", Payload = "{}", Priority = 9, ScheduledAtUtc = DateTime.UtcNow.AddHours(1) });
        await Repo.EnqueueJobAsync(new Job { JobId = "HIGH_1", JobType = "noop", Payload = "{}", Priority = 5, ScheduledAtUtc = DateTime.UtcNow.AddHours(-1) });
        await Task.Delay(20);
        await Repo.EnqueueJobAsync(new Job { JobId = "HIGH_2", JobType = "noop", Payload = "{}", Priority = 5 });

        var order = new List<string?>();
        for (int i = 0; i < 4; i++) order.Add((await Repo.DequeueJobAsync("node-1", Lease))?.JobId);

        Assert.Equal(["HIGH_1", "HIGH_2", "LOW", null], order);
    }

    protected async Task ConcurrentDequeues_NeverReturnTheSameJobTwiceCore()
    {
        for (int i = 0; i < 20; i++) await Repo.EnqueueJobAsync(new Job { JobId = $"J{i}", JobType = "noop", Payload = "{}" });
        var repo = Repo;

        // Each "node" keeps asking until the queue looks empty to it.
        var claimed = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(async () =>
        {
            var mine = new List<string>();
            while (await repo.DequeueJobAsync($"node-{n}", Lease) is { } job) mine.Add(job.JobId);
            return mine;
        })));

        var ids = claimed.SelectMany(c => c).ToList();
        Assert.Equal(20, ids.Count);
        Assert.Equal(20, ids.Distinct().Count());
    }

    /// <summary>A Host that finds nothing waits seconds before it asks again.</summary>
    protected async Task ConcurrentDequeues_AllGetAJob_WhenThereAreEnoughCore()
    {
        var repo = Repo;
        for (var round = 0; round < 5; round++)
        {
            for (int i = 0; i < 8; i++) await repo.EnqueueJobAsync(new Job { JobId = $"R{round}_{i}", JobType = "noop", Payload = "{}" });
            var jobs = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(() => repo.DequeueJobAsync($"node-{n}", Lease))));
            Assert.All(jobs, Assert.NotNull);
        }
    }

    protected async Task ExpiredLease_IsReclaimed_UnlessItWasRenewedCore()
    {
        foreach (var id in new[] { "LOST", "KEPT" }) await Repo.EnqueueJobAsync(new Job { JobId = id, JobType = "noop", Payload = "{}" });
        var claims = new[] { (await Repo.DequeueJobAsync("node-1", AlreadyExpired))!, (await Repo.DequeueJobAsync("node-1", AlreadyExpired))! };
        Assert.True(await Repo.RenewLeaseAsync("KEPT", claims.Single(j => j.JobId == "KEPT").ExecutionId!, Lease));

        Assert.Equal(1, await Repo.ReclaimExpiredLeasesAsync());

        var lost = (await Repo.GetJobByIdAsync("LOST"))!;
        Assert.Equal((JobStatus.Pending, 1, "Lease expired", null), (lost.Status, lost.RetryCount, lost.LastError, lost.WorkerId));
        Assert.False(lost.IsDue(DateTime.UtcNow)); // backs off
        Assert.Equal(JobStatus.Processing, (await Repo.GetJobByIdAsync("KEPT"))!.Status);
    }

    protected async Task FailedJob_CanBeRequeuedWithAFreshRetryBudgetCore()
    {
        await Repo.EnqueueJobAsync(new Job { JobId = "J", JobType = "noop", Payload = "{}", MaxRetries = 0 });
        Assert.False(await Repo.RequeueFailedJobAsync("J")); // still Pending
        var id = (await Repo.DequeueJobAsync("node-1", Lease))!.ExecutionId!;
        Assert.Equal(JobStatus.Failed, await Repo.FailJobAsync("J", id, "boom"));

        Assert.True(await Repo.RequeueFailedJobAsync("J"));
        Assert.False(await Repo.RequeueFailedJobAsync("missing"));

        Assert.Equal("J", (await Repo.DequeueJobAsync("node-2", Lease))?.JobId);
    }

    protected async Task DuplicateId_IsRejected_AndQueriesFilterByStatusCore()
    {
        foreach (var id in new[] { "A", "B", "C" }) await Repo.EnqueueJobAsync(new Job { JobId = id, JobType = "noop", Payload = "{}" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Repo.EnqueueJobAsync(new Job { JobId = "A", JobType = "noop", Payload = "{}" }));
        var done = (await Repo.DequeueJobAsync("node-1", Lease))!;
        Assert.True(await Repo.CompleteJobAsync(done.JobId, done.ExecutionId!));

        Assert.Equal(new QueueStats(2, 0, 1, 0), await Repo.GetQueueStatsAsync());
        Assert.Equal(3, (await Repo.ListJobsAsync()).Count);
        Assert.Equal(done.JobId, Assert.Single(await Repo.ListJobsAsync(JobStatus.Succeeded)).JobId);
        Assert.Single(await Repo.ListJobsAsync(JobStatus.Pending, take: 1));
        Assert.Null(await Repo.GetJobByIdAsync("missing"));
    }

    protected async Task QueueDepth_SeparatesDueFromScheduled_AndReportsTheLongestWaitCore()
    {
        Assert.Equal(new QueueDepth(0, 0, 0, TimeSpan.Zero), await Repo.GetQueueDepthAsync());

        foreach (var id in new[] { "DONE", "RUNNING" })
        {
            await Repo.EnqueueJobAsync(new Job { JobId = id, JobType = "noop", Payload = "{}" });
        }
        var done = (await Repo.DequeueJobAsync("node-1", Lease))!;
        await Repo.CompleteJobAsync(done.JobId, done.ExecutionId!);
        await Repo.DequeueJobAsync("node-1", Lease);
        await Repo.EnqueueJobAsync(new Job { JobId = "FUTURE", JobType = "noop", Payload = "{}", ScheduledAtUtc = DateTime.UtcNow.AddHours(1) });
        // Scheduled long before it was enqueued: it has only waited since then.
        await Repo.EnqueueJobAsync(new Job { JobId = "BACKDATED", JobType = "noop", Payload = "{}", ScheduledAtUtc = DateTime.UtcNow.AddDays(-1) });
        await Task.Delay(1500);
        await Repo.EnqueueJobAsync(new Job { JobId = "NEW", JobType = "noop", Payload = "{}" });

        var depth = await Repo.GetQueueDepthAsync();

        Assert.Equal((2, 1, 1), (depth.Due, depth.Scheduled, depth.Processing));
        Assert.InRange(depth.OldestWait, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
    }

    protected async Task Cleanup_DeletesOldFinishedJobsOnly_UpToTheLimitCore()
    {
        foreach (var (id, retries) in new[] { ("OK_1", 3), ("OK_2", 3), ("FAILED", 0), ("RUNNING", 3) })
        {
            await Repo.EnqueueJobAsync(new Job { JobId = id, JobType = "noop", Payload = "{}", MaxRetries = retries });
            var claim = (await Repo.DequeueJobAsync("node-1", Lease))!;
            if (id.StartsWith("OK")) await Repo.CompleteJobAsync(id, claim.ExecutionId!);
            if (id == "FAILED") await Repo.FailJobAsync(id, claim.ExecutionId!, "boom");
        }
        await Repo.EnqueueJobAsync(new Job { JobId = "WAITING", JobType = "noop", Payload = "{}" });

        Assert.Equal(0, await Repo.DeleteFinishedJobsAsync(DateTime.UtcNow.AddMinutes(-5), 100)); // all too recent
        var later = DateTime.UtcNow.AddMinutes(5);
        Assert.Equal(2, await Repo.DeleteFinishedJobsAsync(later, 2));
        Assert.Equal(1, await Repo.DeleteFinishedJobsAsync(later, 2));
        Assert.Equal(0, await Repo.DeleteFinishedJobsAsync(later, 2));

        Assert.Equal(["RUNNING", "WAITING"], (await Repo.ListJobsAsync()).Select(j => j.JobId).Order());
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

public sealed class FileJobRepositoryContractTests : JobRepositoryContract, IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"ownership_{Guid.NewGuid():N}.json");

    public FileJobRepositoryContractTests() => Repo = new FileJobRepository(_file, seedSampleJobs: false);

    protected override IJobRepository Repo { get; }

    [Fact] public Task StaleExecution_CannotChangeTheJob() => StaleExecution_CannotChangeTheJobCore();
    [Fact] public Task FinishedJob_CannotBeChangedByItsOwnExecution() => FinishedJob_CannotBeChangedByItsOwnExecutionCore();
    [Fact] public Task Dequeue_TakesTheHighestPriorityThenTheOldest_AndSkipsJobsNotDue() => Dequeue_TakesTheHighestPriorityThenTheOldest_AndSkipsJobsNotDueCore();
    [Fact] public Task ConcurrentDequeues_NeverReturnTheSameJobTwice() => ConcurrentDequeues_NeverReturnTheSameJobTwiceCore();
    [Fact] public Task ConcurrentDequeues_AllGetAJob_WhenThereAreEnough() => ConcurrentDequeues_AllGetAJob_WhenThereAreEnoughCore();
    [Fact] public Task ExpiredLease_IsReclaimed_UnlessItWasRenewed() => ExpiredLease_IsReclaimed_UnlessItWasRenewedCore();
    [Fact] public Task FailedJob_CanBeRequeuedWithAFreshRetryBudget() => FailedJob_CanBeRequeuedWithAFreshRetryBudgetCore();
    [Fact] public Task DuplicateId_IsRejected_AndQueriesFilterByStatus() => DuplicateId_IsRejected_AndQueriesFilterByStatusCore();
    [Fact] public Task QueueDepth_SeparatesDueFromScheduled_AndReportsTheLongestWait() => QueueDepth_SeparatesDueFromScheduled_AndReportsTheLongestWaitCore();
    [Fact] public Task Cleanup_DeletesOldFinishedJobsOnly_UpToTheLimit() => Cleanup_DeletesOldFinishedJobsOnly_UpToTheLimitCore();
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
[Collection(OracleFactAttribute.Collection)]
public sealed class OracleJobRepositoryContractTests : JobRepositoryContract
{
    private IJobRepository? _repo;

    protected override IJobRepository Repo => _repo ??= CreateEmpty();

    public static OracleJobRepository CreateEmpty()
    {
        var connectionString = Environment.GetEnvironmentVariable(OracleFactAttribute.EnvVar)!;
        using var connection = new OracleConnection(connectionString);
        connection.Execute("DELETE FROM jobs");
        return new OracleJobRepository(connectionString);
    }

    [OracleFact] public Task StaleExecution_CannotChangeTheJob() => StaleExecution_CannotChangeTheJobCore();
    [OracleFact] public Task FinishedJob_CannotBeChangedByItsOwnExecution() => FinishedJob_CannotBeChangedByItsOwnExecutionCore();
    [OracleFact] public Task Dequeue_TakesTheHighestPriorityThenTheOldest_AndSkipsJobsNotDue() => Dequeue_TakesTheHighestPriorityThenTheOldest_AndSkipsJobsNotDueCore();
    [OracleFact] public Task ConcurrentDequeues_NeverReturnTheSameJobTwice() => ConcurrentDequeues_NeverReturnTheSameJobTwiceCore();
    [OracleFact] public Task ConcurrentDequeues_AllGetAJob_WhenThereAreEnough() => ConcurrentDequeues_AllGetAJob_WhenThereAreEnoughCore();
    [OracleFact] public Task ExpiredLease_IsReclaimed_UnlessItWasRenewed() => ExpiredLease_IsReclaimed_UnlessItWasRenewedCore();
    [OracleFact] public Task FailedJob_CanBeRequeuedWithAFreshRetryBudget() => FailedJob_CanBeRequeuedWithAFreshRetryBudgetCore();
    [OracleFact] public Task DuplicateId_IsRejected_AndQueriesFilterByStatus() => DuplicateId_IsRejected_AndQueriesFilterByStatusCore();
    [OracleFact] public Task QueueDepth_SeparatesDueFromScheduled_AndReportsTheLongestWait() => QueueDepth_SeparatesDueFromScheduled_AndReportsTheLongestWaitCore();
    [OracleFact] public Task Cleanup_DeletesOldFinishedJobsOnly_UpToTheLimit() => Cleanup_DeletesOldFinishedJobsOnly_UpToTheLimitCore();
    [OracleFact] public Task Owner_CanReleaseWithoutUsingARetry() => Owner_CanReleaseWithoutUsingARetryCore();
    [OracleFact] public Task Owner_CanFailWithRetry_AndAbortWithoutRetry() => Owner_CanFailWithRetry_AndAbortWithoutRetryCore();
    [OracleTheory, InlineData('a'), InlineData('中')] public Task LargestJobTheApiAccepts_IsStoredUnchanged(char payloadChar) => LargestJobTheApiAccepts_IsStoredUnchangedCore(payloadChar);
    [OracleFact] public Task LongError_IsTruncated_AndTheFailureIsStillRecorded() => LongError_IsTruncated_AndTheFailureIsStillRecordedCore();

    /// <summary>Oracle may change the plan at any time, for example after gathering statistics. Read through ix_jobs_dequeue, priority has another type.</summary>
    [OracleFact]
    public async Task Dequeue_StillWorks_WhenOracleChangesItsPlan()
    {
        for (var i = 0; i < 6; i++) await Repo.EnqueueJobAsync(new Job { JobId = $"J{i}", JobType = "noop" });
        using var connection = new OracleConnection(Environment.GetEnvironmentVariable(OracleFactAttribute.EnvVar));
        try
        {
            foreach (var state in new[] { "VISIBLE", "INVISIBLE", "VISIBLE" })
            {
                connection.Execute($"ALTER INDEX ix_jobs_dequeue {state}");
                for (var i = 0; i < 2; i++) Assert.NotNull(await Repo.DequeueJobAsync("node", TimeSpan.FromMinutes(1)));
            }
        }
        finally
        {
            connection.Execute("ALTER INDEX ix_jobs_dequeue VISIBLE");
        }
    }
}

public sealed class OracleFactAttribute : FactAttribute
{
    public const string EnvVar = "SKIJOB_TEST_ORACLE";

    /// <summary>Test classes that share the database must not run at the same time.</summary>
    public const string Collection = "Oracle";

    public OracleFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvVar))) Skip = $"{EnvVar} is not set";
    }
}

public sealed class OracleTheoryAttribute : TheoryAttribute
{
    public OracleTheoryAttribute() => Skip = new OracleFactAttribute().Skip;
}
