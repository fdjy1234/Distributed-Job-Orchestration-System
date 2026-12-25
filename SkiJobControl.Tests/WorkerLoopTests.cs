using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using SkiJobControl.Console.Controllers;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Protocol;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Worker;
using SkiJobControl.Worker.Handlers;

namespace SkiJobControl.Tests;

public class WorkerLoopTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"worker_loop_{Guid.NewGuid():N}.json");
    private readonly FileJobRepository _repo;
    private readonly ChannelTextReader _stdin = new();
    private readonly LockedStringWriter _stdout = new();

    public WorkerLoopTests()
    {
        _repo = new FileJobRepository(_file, new FakeTimeProvider(), seedSampleJobs: false);
    }

    private (WorkerLoop loop, Task run, CancellationTokenSource cts) Start(JobHandlerRegistry handlers)
    {
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var loop = new WorkerLoop(_repo, handlers, _stdin, _stdout);
        return (loop, loop.RunAsync(cts.Token), cts);
    }

    private List<WorkerMessage> Messages() => _stdout.ToString()
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => WorkerProtocol.TryDecodeMessage(l.TrimEnd('\r'), out var m) ? m : null)
        .Where(m => m is not null).Cast<WorkerMessage>().ToList();

    [Fact]
    public async Task StartJob_RunsHandler_ReportsProgress_AndCompletesJob()
    {
        await _repo.EnqueueJobAsync(new Job { JobId = "J1", JobType = "noop" });
        var executionId = await ClaimAsync();
        var (_, run, _) = Start(new JobHandlerRegistry().Register("noop", new NoopHandler()));

        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J1", executionId)));
        await WaitUntil(() => Messages().Any(m => m.Type is WorkerProtocol.MsgJobFinished or WorkerProtocol.MsgJobFailed));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        var types = Messages().Select(m => m.Type).ToList();
        Assert.Equal([WorkerProtocol.MsgReady, WorkerProtocol.MsgJobStarted, WorkerProtocol.MsgProgress, WorkerProtocol.MsgJobFinished, WorkerProtocol.MsgExiting], types);
        Assert.Equal(JobStatus.Succeeded, (await _repo.GetJobByIdAsync("J1"))!.Status);
    }

    [Fact]
    public async Task HandlerException_FailsJob_WithErrorMessage()
    {
        await _repo.EnqueueJobAsync(new Job { JobId = "J1", JobType = "sim", Payload = "{\"durationMs\":0,\"steps\":1,\"fail\":true}", MaxRetries = 0 });
        var executionId = await ClaimAsync();
        var (_, run, _) = Start(new JobHandlerRegistry().Register("sim", new SimulatedWorkHandler(0)));

        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J1", executionId)));
        await WaitUntil(() => Messages().Any(m => m.Type is WorkerProtocol.MsgJobFinished or WorkerProtocol.MsgJobFailed));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        var failed = Messages().Single(m => m.Type == WorkerProtocol.MsgJobFailed);
        Assert.Contains("Simulated failure", failed.Error);
        Assert.Equal(JobStatus.Failed, (await _repo.GetJobByIdAsync("J1"))!.Status);
    }

    [Theory]
    [InlineData("synk")] // typo of "sync"
    [InlineData("")]
    public async Task UnknownJobType_FailsJob_WithTheHandlersTheWorkerShips(string jobType)
    {
        await _repo.EnqueueJobAsync(new Job { JobId = "J1", JobType = jobType, Payload = "{\"durationMs\":0}", MaxRetries = 0 });
        var executionId = await ClaimAsync();
        var (_, run, _) = Start(DefaultJobHandlers.Create());

        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J1", executionId)));
        await WaitUntil(() => Messages().Any(m => m.Type is WorkerProtocol.MsgJobFinished or WorkerProtocol.MsgJobFailed));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        var job = (await _repo.GetJobByIdAsync("J1"))!;
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal($"No handler registered for job type '{jobType}'", job.LastError);
    }

    [Fact]
    public void DefaultHandlers_CoverMockAndSampleJobs()
    {
        var handlers = DefaultJobHandlers.Create();

        // The mock endpoint's default type, then the types seeded by FileJobRepository.
        foreach (var jobType in new[] { new MockJobsRequest().JobType, "sync", "report", "cleanup", "email", "backup" })
        {
            Assert.IsType<SimulatedWorkHandler>(handlers.Resolve(jobType));
        }
    }

    [Fact]
    public async Task CancelJob_StopsRunningJob_AndReportsCancelled()
    {
        await _repo.EnqueueJobAsync(new Job { JobId = "J1", JobType = "slow", Payload = "{\"durationMs\":60000,\"steps\":60}" });
        var executionId = await ClaimAsync();
        var (_, run, _) = Start(new JobHandlerRegistry().Register("slow", new SimulatedWorkHandler()));

        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J1", executionId)));
        await WaitUntil(() => Messages().Any(m => m.Type == WorkerProtocol.MsgJobStarted));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.CancelJob("J1", executionId)));
        await WaitUntil(() => Messages().Any(m => m.Type == WorkerProtocol.MsgJobFailed));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        Assert.Equal("Cancelled", Messages().Single(m => m.Type == WorkerProtocol.MsgJobFailed).Error);
    }

    [Fact]
    public async Task SecondStartJob_WhileBusy_IsRejected()
    {
        await _repo.EnqueueJobAsync(new Job { JobId = "J1", JobType = "slow", Payload = "{\"durationMs\":60000,\"steps\":60}" });
        var executionId = await ClaimAsync();
        await _repo.EnqueueJobAsync(new Job { JobId = "J2", JobType = "slow" });
        var (_, run, _) = Start(new JobHandlerRegistry().Register("slow", new SimulatedWorkHandler()));

        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J1", executionId)));
        await WaitUntil(() => Messages().Any(m => m.Type == WorkerProtocol.MsgJobStarted));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J2", "E2")));
        await WaitUntil(() => Messages().Any(m => m.Type == WorkerProtocol.MsgJobFailed && m.JobId == "J2"));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        Assert.Contains("busy", Messages().Single(m => m.JobId == "J2" && m.Type == WorkerProtocol.MsgJobFailed).Error);
    }

    /// <summary>The Host sends the next job as soon as it reads the result, which can be before the worker has returned from writing it.</summary>
    [Fact]
    public async Task NextStartJob_IsAccepted_FromTheMomentTheResultIsWritten()
    {
        foreach (var id in new[] { "J1", "J2" }) await _repo.EnqueueJobAsync(new Job { JobId = id, JobType = "noop" });
        var (first, second) = (await ClaimAsync(), await ClaimAsync());
        _stdout.AfterWrite = line =>
        {
            if (!line.Contains(WorkerProtocol.MsgJobFinished) || !line.Contains("J1")) return;
            _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J2", second)));
            Thread.Sleep(300); // the loop reads the command while this write is still going on
        };
        var (_, run, _) = Start(new JobHandlerRegistry().Register("noop", new SimulatedWorkHandler(10)));

        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J1", first)));
        await WaitUntil(() => Messages().Any(m => m.JobId == "J2" && m.Type is WorkerProtocol.MsgJobFinished or WorkerProtocol.MsgJobFailed));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        Assert.DoesNotContain(Messages(), m => m.Type == WorkerProtocol.MsgJobFailed);
        Assert.Equal(JobStatus.Succeeded, (await _repo.GetJobByIdAsync("J2"))!.Status);
    }

    [Fact]
    public async Task PlainTextLines_AreIgnored()
    {
        var (_, run, _) = Start(new JobHandlerRegistry());
        _stdin.Write("START_JOB:legacy");
        _stdin.Write("random log line");
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        Assert.Equal([WorkerProtocol.MsgReady, WorkerProtocol.MsgExiting], Messages().Select(m => m.Type));
    }

    [Fact]
    public async Task StartJob_ForAnExecutionThatNoLongerOwnsTheJob_DoesNoWork()
    {
        await _repo.EnqueueJobAsync(new Job { JobId = "J1", JobType = "noop" });
        var owner = await ClaimAsync();
        var (_, run, _) = Start(new JobHandlerRegistry().Register("noop", new NoopHandler()));

        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J1", "stale")));
        await WaitUntil(() => Messages().Any(m => m.Type == WorkerProtocol.MsgJobFailed));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        Assert.DoesNotContain(Messages(), m => m.Type == WorkerProtocol.MsgProgress);
        Assert.True((await _repo.GetJobByIdAsync("J1"))!.IsOwnedBy(owner));
    }

    [Theory]
    [InlineData(false)] // the stale execution is cancelled by its Host
    [InlineData(true)]  // the stale execution runs to the end
    public async Task ExecutionThatLosesItsLease_LeavesTheNewOwnersJobAlone(bool runToEnd)
    {
        await _repo.EnqueueJobAsync(new Job { JobId = "J1", JobType = "gate", MaxRetries = 0 });
        var stale = await ClaimAsync(TimeSpan.FromSeconds(-1)); // already expired
        var gate = new GateHandler();
        var (_, run, _) = Start(new JobHandlerRegistry().Register("gate", gate));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J1", stale)));
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, await _repo.ReclaimExpiredLeasesAsync());
        Assert.True(await _repo.RequeueFailedJobAsync("J1"));
        var owner = await ClaimAsync();

        if (runToEnd) gate.Release.SetResult();
        else _stdin.Write(WorkerProtocol.Encode(WorkerCommand.CancelJob("J1", stale)));
        await WaitUntil(() => Messages().Any(m => m.Type is WorkerProtocol.MsgJobFinished or WorkerProtocol.MsgJobFailed));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        Assert.StartsWith(WorkerLoop.LeaseLostError, Messages().Single(m => m.Type == WorkerProtocol.MsgJobFailed).Error);
        Assert.True((await _repo.GetJobByIdAsync("J1"))!.IsOwnedBy(owner));
    }

    [Fact]
    public async Task CancelJob_ForAnotherExecution_IsIgnored()
    {
        await _repo.EnqueueJobAsync(new Job { JobId = "J1", JobType = "gate" });
        var executionId = await ClaimAsync();
        var gate = new GateHandler();
        var (_, run, _) = Start(new JobHandlerRegistry().Register("gate", gate));

        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J1", executionId)));
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.CancelJob("J1", "older")));
        // Commands are handled in order: once this one is rejected, the cancel has been processed.
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.StartJob("J2", "E2")));
        await WaitUntil(() => Messages().Any(m => m.JobId == "J2"));
        gate.Release.SetResult();
        await WaitUntil(() => Messages().Any(m => m.JobId == "J1" && m.Type is WorkerProtocol.MsgJobFinished or WorkerProtocol.MsgJobFailed));
        _stdin.Write(WorkerProtocol.Encode(WorkerCommand.Terminate));
        await run;

        Assert.Equal(JobStatus.Succeeded, (await _repo.GetJobByIdAsync("J1"))!.Status);
    }

    private async Task<string> ClaimAsync(TimeSpan? lease = null) =>
        (await _repo.DequeueJobAsync("host", lease ?? TimeSpan.FromMinutes(1)))!.ExecutionId!;

    /// <summary>Signals when it starts, then runs until released or cancelled.</summary>
    private sealed class GateHandler : IJobHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteAsync(JobContext context, CancellationToken ct)
        {
            Started.SetResult();
            await Release.Task.WaitAsync(ct);
        }
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met");
            await Task.Delay(20);
        }
    }

    public void Dispose()
    {
        File.Delete(_file);
        File.Delete(_file + ".lock");
    }

    /// <summary>The loop writes lines while the test polls <see cref="ToString"/>; StringWriter alone is not thread-safe.</summary>
    private sealed class LockedStringWriter : StringWriter
    {
        private readonly object _lock = new();

        public Action<string>? AfterWrite { get; set; }

        public override void WriteLine(string? value)
        {
            lock (_lock) base.WriteLine(value);
            AfterWrite?.Invoke(value ?? "");
        }

        public override string ToString()
        {
            lock (_lock) return base.ToString();
        }
    }

    /// <summary>TextReader fed from a channel, so tests can push stdin lines while the loop is running.</summary>
    private sealed class ChannelTextReader : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public void Write(string line) => _lines.Writer.TryWrite(line);

        public override async ValueTask<string?> ReadLineAsync(CancellationToken ct)
        {
            try { return await _lines.Reader.ReadAsync(ct); }
            catch (ChannelClosedException) { return null; }
        }

        public override Task<string?> ReadLineAsync() => ReadLineAsync(CancellationToken.None).AsTask();

        public override string? ReadLine() => ReadLineAsync().GetAwaiter().GetResult();
    }
}

