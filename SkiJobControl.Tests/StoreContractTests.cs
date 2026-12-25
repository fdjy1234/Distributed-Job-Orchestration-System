using Dapper;
using Oracle.ManagedDataAccess.Client;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Tests;

/// <summary>Rules for dependencies, execution history, job types, schedules and stored events, for the file store and Oracle alike.</summary>
public abstract class StoreContract
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    protected abstract IJobRepository Jobs { get; }
    protected abstract IScheduleRepository Schedules { get; }
    protected abstract ISystemEventStore Events { get; }

    private Task EnqueueAsync(string id, string[]? after = null, int maxRetries = 0, string type = "noop") =>
        Jobs.EnqueueJobAsync(new Job { JobId = id, JobType = type, Payload = "{\"a\":1}", MaxRetries = maxRetries, WaitingFor = after ?? [] });

    private async Task<Job> TakeAsync(string expected)
    {
        var job = await Jobs.DequeueJobAsync("node-1", Lease);
        Assert.Equal(expected, job?.JobId);
        return job!;
    }

    protected async Task Job_WaitsUntilAllItsDependenciesSucceededCore()
    {
        await EnqueueAsync("A");
        await EnqueueAsync("B");
        await EnqueueAsync("C", ["B", "A", "A"]);
        Assert.Equal(["A", "B"], (await Jobs.GetJobByIdAsync("C"))!.WaitingFor.Order());
        Assert.Equal(["A", "B"], (await Jobs.ListJobsAsync()).Single(j => j.JobId == "C").WaitingFor.Order());

        var a = await TakeAsync("A");
        var b = await TakeAsync("B");
        Assert.Null(await Jobs.DequeueJobAsync("node-1", Lease));
        Assert.Equal((0, 1, 2), await DepthAsync());

        await Jobs.CompleteJobAsync("A", a.ExecutionId!);
        Assert.Equal(["B"], (await Jobs.GetJobByIdAsync("C"))!.WaitingFor);
        Assert.Null(await Jobs.DequeueJobAsync("node-1", Lease));

        await Jobs.CompleteJobAsync("B", b.ExecutionId!);
        Assert.Equal((1, 0, 0), await DepthAsync());
        await TakeAsync("C");

        await EnqueueAsync("D", ["A"]); // has already succeeded
        Assert.Empty((await Jobs.GetJobByIdAsync("D"))!.WaitingFor);
        await TakeAsync("D");
    }

    private async Task<(int, int, int)> DepthAsync()
    {
        var d = await Jobs.GetQueueDepthAsync();
        return (d.Due, d.Scheduled, d.Processing);
    }

    protected async Task FailedDependency_BlocksUntilItsRetrySucceeds_AndIsNotDeletedMeanwhileCore()
    {
        await EnqueueAsync("A");
        await EnqueueAsync("B", ["A"]);
        await Jobs.FailJobAsync("A", (await TakeAsync("A")).ExecutionId!, "boom");

        Assert.Null(await Jobs.DequeueJobAsync("node-1", Lease));
        Assert.Equal(0, await Jobs.DeleteFinishedJobsAsync(DateTime.UtcNow.AddHours(1), 10));

        await Jobs.RequeueFailedJobAsync("A");
        await Jobs.CompleteJobAsync("A", (await TakeAsync("A")).ExecutionId!);
        Assert.Equal(1, await Jobs.DeleteFinishedJobsAsync(DateTime.UtcNow.AddHours(1), 10)); // B no longer needs it
        await TakeAsync("B");
    }

    protected async Task UnknownDependency_IsRejected_AndNothingIsStoredCore()
    {
        await EnqueueAsync("A");
        await Assert.ThrowsAsync<UnknownDependencyException>(() => EnqueueAsync("B", ["A", "TYPO"]));
        await Assert.ThrowsAsync<UnknownDependencyException>(() => EnqueueAsync("B", ["B"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnqueueAsync("A", ["A"]));
        Assert.Equal("A", Assert.Single(await Jobs.ListJobsAsync()).JobId);
    }

    /// <summary>Jobs that wait for the same two jobs, which finish at the same moment while more waiting jobs are added.</summary>
    protected async Task ConcurrentCompletionAndEnqueue_NeverLeaveAJobBlockedCore()
    {
        for (var round = 0; round < 10; round++)
        {
            string a = $"A{round}", b = $"B{round}";
            await EnqueueAsync(a);
            await EnqueueAsync(b);
            for (var i = 0; i < 3; i++) await EnqueueAsync($"C{round}_{i}", [a, b]);
            var first = await TakeAsync(a);
            var second = await TakeAsync(b);

            await Task.WhenAll(
                Task.Run(() => Jobs.CompleteJobAsync(a, first.ExecutionId!)),
                Task.Run(() => Jobs.CompleteJobAsync(b, second.ExecutionId!)),
                Task.Run(() => EnqueueAsync($"D{round}", [a, b])),
                Task.Run(() => EnqueueAsync($"E{round}", [b, a])));

            for (var i = 0; i < 5; i++)
            {
                var job = await Jobs.DequeueJobAsync("node-1", Lease);
                Assert.NotNull(job);
                await Jobs.CompleteJobAsync(job.JobId, job.ExecutionId!);
            }
        }
    }

    protected async Task Cancel_OnlyWorksOnPendingJobsCore()
    {
        await EnqueueAsync("A");
        await EnqueueAsync("B", ["A"]);
        Assert.True(await Jobs.CancelPendingJobAsync("B", "Cancelled by operator"));
        Assert.False(await Jobs.CancelPendingJobAsync("B", "again"));
        Assert.False(await Jobs.CancelPendingJobAsync("NOPE", "x"));
        var b = (await Jobs.GetJobByIdAsync("B"))!;
        Assert.Equal((JobStatus.Failed, "Cancelled by operator"), (b.Status, b.LastError));

        var a = await TakeAsync("A");
        Assert.False(await Jobs.CancelPendingJobAsync("A", "x"));
        await Jobs.CompleteJobAsync("A", a.ExecutionId!);
        Assert.Null(await Jobs.DequeueJobAsync("node-1", Lease)); // B stays cancelled
        Assert.True(await Jobs.RequeueFailedJobAsync("B"));
        await TakeAsync("B");
    }

    protected async Task EveryExecution_IsRecordedCore()
    {
        await EnqueueAsync("J", maxRetries: 0);
        Assert.Empty((await Jobs.GetJobByIdAsync("J"))!.Executions!);

        await Jobs.ReleaseJobAsync("J", (await TakeAsync("J")).ExecutionId!);
        await Jobs.FailJobAsync("J", (await TakeAsync("J")).ExecutionId!, new string('x', 3000));
        await Jobs.RequeueFailedJobAsync("J");
        await Jobs.AbortJobAsync("J", (await TakeAsync("J")).ExecutionId!, "Terminated by operator");
        await Jobs.RequeueFailedJobAsync("J");
        Assert.NotNull(await Jobs.DequeueJobAsync("node-2", TimeSpan.FromMinutes(-1)));
        await Jobs.ReclaimExpiredLeasesAsync();
        await Jobs.RequeueFailedJobAsync("J");
        var last = await TakeAsync("J");

        var running = (await Jobs.GetJobByIdAsync("J"))!.Executions![^1];
        Assert.Equal((last.ExecutionId, (ExecutionOutcome?)null, (DateTime?)null), (running.ExecutionId, running.Outcome, running.FinishedUtc));
        await Jobs.CompleteJobAsync("J", last.ExecutionId!);

        var all = (await Jobs.GetJobByIdAsync("J"))!.Executions!;
        Assert.Equal([ExecutionOutcome.Released, ExecutionOutcome.Failed, ExecutionOutcome.Terminated, ExecutionOutcome.LeaseExpired, ExecutionOutcome.Succeeded],
            all.Select(e => e.Outcome!.Value));
        Assert.Equal(2000, all[1].Error!.Length);
        Assert.Equal("Terminated by operator", all[2].Error);
        Assert.Equal("node-2", all[3].WorkerId);
        Assert.All(all, e =>
        {
            Assert.InRange(e.StartedUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
            Assert.Equal(DateTimeKind.Utc, e.StartedUtc.Kind);
            Assert.True(e.FinishedUtc >= e.StartedUtc);
        });
    }

    protected async Task Dequeue_TakesOnlyTheGivenTypes_AndKeepsTheTimeoutCore()
    {
        await EnqueueAsync("R", type: "Report");
        await Jobs.EnqueueJobAsync(new Job { JobId = "S", JobType = "sync", Payload = "{}", TimeoutSeconds = 7 });

        Assert.Null(await Jobs.DequeueJobAsync("n", Lease, ["email"]));
        var sync = (await Jobs.DequeueJobAsync("n", Lease, ["email", "SYNC"]))!;
        Assert.Equal(("S", (int?)7), (sync.JobId, sync.TimeoutSeconds));
        Assert.Equal("R", (await Jobs.DequeueJobAsync("n", Lease, []))!.JobId);
    }

    protected async Task List_CanLeaveOutPayloadsCore()
    {
        await EnqueueAsync("J");
        var full = Assert.Single(await Jobs.ListJobsAsync());
        var brief = Assert.Single(await Jobs.ListJobsAsync(includePayload: false));
        Assert.Equal(("{\"a\":1}", ""), (full.Payload, brief.Payload));
        Assert.Equal(("J", "noop", DateTimeKind.Utc), (brief.JobId, brief.JobType, brief.UpdateTimeUtc.Kind));
        Assert.Null(brief.Executions);
    }

    protected async Task Schedule_IsAdvancedOnce_AndReplacingItKeepsTheLastJobCore()
    {
        var schedule = new JobSchedule
        {
            ScheduleId = "nightly", Cron = "0 2 * * *", TimeZone = "Asia/Taipei", JobType = "report", Payload = "{\"x\":\"中\"}",
            Priority = -5, MaxRetries = 1, TimeoutSeconds = 60, NextRunUtc = T0
        };
        await Schedules.SaveAsync(schedule);
        Assert.False(await Schedules.AdvanceAsync("nightly", T0.AddMinutes(1), T0.AddDays(1), "X"));
        var winners = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Task.Run(() => Schedules.AdvanceAsync("nightly", T0, T0.AddDays(1), "J1"))));
        Assert.Single(winners, w => w);
        Assert.True(await Schedules.AdvanceAsync("nightly", T0.AddDays(1), T0.AddDays(2), null)); // skipped run

        schedule.Enabled = false;
        schedule.NextRunUtc = T0.AddDays(9);
        await Schedules.SaveAsync(schedule);
        var stored = Assert.Single(await Schedules.ListAsync());
        Assert.Equal(("J1", false, T0.AddDays(9), DateTimeKind.Utc), (stored.LastJobId, stored.Enabled, stored.NextRunUtc, stored.NextRunUtc.Kind));
        Assert.Equal(("0 2 * * *", "Asia/Taipei", "report", "{\"x\":\"中\"}", -5, 1, (int?)60),
            (stored.Cron, stored.TimeZone, stored.JobType, stored.Payload, stored.Priority, stored.MaxRetries, stored.TimeoutSeconds));
        Assert.False(await Schedules.AdvanceAsync("nightly", T0.AddDays(9), T0.AddDays(10), "J2")); // disabled

        Assert.True(await Schedules.DeleteAsync("nightly"));
        Assert.False(await Schedules.DeleteAsync("nightly"));
        Assert.Null(await Schedules.GetAsync("nightly"));
    }

    protected async Task Events_AreListedNewestFirst_AndDeletedByAgeCore()
    {
        await Events.AppendAsync([.. Enumerable.Range(0, 5).Select(i => new SystemEventRecord
            { Level = "warn", Message = i == 4 ? new string('中', 2000) : $"m{i}", TimestampUtc = T0.AddMilliseconds(i) })]);

        var newest = await Events.ListAsync(2);
        Assert.StartsWith("中", newest[0].Message);
        Assert.Equal(("warn", "m3", T0.AddMilliseconds(3), DateTimeKind.Utc), (newest[1].Level, newest[1].Message, newest[1].TimestampUtc, newest[1].TimestampUtc.Kind));

        Assert.Equal(0, await Events.DeleteAsync(T0.AddDays(-1), 10));
        Assert.Equal(3, await Events.DeleteAsync(T0.AddDays(1), 3));
        Assert.Equal(2, (await Events.ListAsync(10)).Count);
    }
}

public sealed class FileStoreContractTests : StoreContract, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("stores_").FullName;

    public FileStoreContractTests()
    {
        var options = new JobRepositoryOptions();
        Jobs = new FileJobRepository(Path.Combine(_dir, "jobs.json"), seedSampleJobs: false);
        Schedules = JobRepositoryFactory.CreateSchedules(options, Jobs);
        Events = JobRepositoryFactory.CreateEvents(options, Jobs);
    }

    protected override IJobRepository Jobs { get; }
    protected override IScheduleRepository Schedules { get; }
    protected override ISystemEventStore Events { get; }

    [Fact] public Task Job_WaitsUntilAllItsDependenciesSucceeded() => Job_WaitsUntilAllItsDependenciesSucceededCore();
    [Fact] public Task FailedDependency_BlocksUntilItsRetrySucceeds_AndIsNotDeletedMeanwhile() => FailedDependency_BlocksUntilItsRetrySucceeds_AndIsNotDeletedMeanwhileCore();
    [Fact] public Task UnknownDependency_IsRejected_AndNothingIsStored() => UnknownDependency_IsRejected_AndNothingIsStoredCore();
    [Fact] public Task ConcurrentCompletionAndEnqueue_NeverLeaveAJobBlocked() => ConcurrentCompletionAndEnqueue_NeverLeaveAJobBlockedCore();
    [Fact] public Task Cancel_OnlyWorksOnPendingJobs() => Cancel_OnlyWorksOnPendingJobsCore();
    [Fact] public Task EveryExecution_IsRecorded() => EveryExecution_IsRecordedCore();
    [Fact] public Task Dequeue_TakesOnlyTheGivenTypes_AndKeepsTheTimeout() => Dequeue_TakesOnlyTheGivenTypes_AndKeepsTheTimeoutCore();
    [Fact] public Task List_CanLeaveOutPayloads() => List_CanLeaveOutPayloadsCore();
    [Fact] public Task Schedule_IsAdvancedOnce_AndReplacingItKeepsTheLastJob() => Schedule_IsAdvancedOnce_AndReplacingItKeepsTheLastJobCore();
    [Fact] public Task Events_AreListedNewestFirst_AndDeletedByAge() => Events_AreListedNewestFirst_AndDeletedByAgeCore();

    [Fact]
    public async Task Events_KeepOnlyTheNewest()
    {
        await Events.AppendAsync([.. Enumerable.Range(0, FileSystemEventStore.MaxEvents + 5).Select(i => new SystemEventRecord { Message = $"{i}" })]);
        var all = await Events.ListAsync(int.MaxValue);
        Assert.Equal((FileSystemEventStore.MaxEvents, "5"), (all.Count, all[^1].Message));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}

/// <summary>Needs Oracle, like <see cref="OracleJobRepositoryContractTests"/>.</summary>
[Collection(OracleFactAttribute.Collection)]
public sealed class OracleStoreContractTests : StoreContract
{
    private static readonly JobRepositoryOptions Options = new()
    {
        Provider = JobRepositoryProvider.Oracle,
        ConnectionString = Environment.GetEnvironmentVariable(OracleFactAttribute.EnvVar)
    };

    private IJobRepository? _jobs;

    protected override IJobRepository Jobs => _jobs ??= OracleJobRepositoryContractTests.CreateEmpty();

    protected override IScheduleRepository Schedules
    {
        get
        {
            if (_schedules is null) Execute("DELETE FROM job_schedules");
            return _schedules ??= JobRepositoryFactory.CreateSchedules(Options, Jobs);
        }
    }
    private IScheduleRepository? _schedules;

    protected override ISystemEventStore Events
    {
        get
        {
            if (_events is null) Execute("DELETE FROM system_events");
            return _events ??= JobRepositoryFactory.CreateEvents(Options, Jobs);
        }
    }
    private ISystemEventStore? _events;

    private static void Execute(string sql)
    {
        using var connection = new OracleConnection(Options.ConnectionString);
        connection.Execute(sql);
    }

    [OracleFact] public Task Job_WaitsUntilAllItsDependenciesSucceeded() => Job_WaitsUntilAllItsDependenciesSucceededCore();
    [OracleFact] public Task FailedDependency_BlocksUntilItsRetrySucceeds_AndIsNotDeletedMeanwhile() => FailedDependency_BlocksUntilItsRetrySucceeds_AndIsNotDeletedMeanwhileCore();
    [OracleFact] public Task UnknownDependency_IsRejected_AndNothingIsStored() => UnknownDependency_IsRejected_AndNothingIsStoredCore();
    [OracleFact] public Task ConcurrentCompletionAndEnqueue_NeverLeaveAJobBlocked() => ConcurrentCompletionAndEnqueue_NeverLeaveAJobBlockedCore();
    [OracleFact] public Task Cancel_OnlyWorksOnPendingJobs() => Cancel_OnlyWorksOnPendingJobsCore();
    [OracleFact] public Task EveryExecution_IsRecorded() => EveryExecution_IsRecordedCore();
    [OracleFact] public Task Dequeue_TakesOnlyTheGivenTypes_AndKeepsTheTimeout() => Dequeue_TakesOnlyTheGivenTypes_AndKeepsTheTimeoutCore();
    [OracleFact] public Task List_CanLeaveOutPayloads() => List_CanLeaveOutPayloadsCore();
    [OracleFact] public Task Schedule_IsAdvancedOnce_AndReplacingItKeepsTheLastJob() => Schedule_IsAdvancedOnce_AndReplacingItKeepsTheLastJobCore();
    [OracleFact] public Task Events_AreListedNewestFirst_AndDeletedByAge() => Events_AreListedNewestFirst_AndDeletedByAgeCore();
}
