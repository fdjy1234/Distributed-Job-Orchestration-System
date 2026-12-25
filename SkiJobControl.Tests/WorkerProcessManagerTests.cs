using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Host;

namespace SkiJobControl.Tests;

/// <summary>Runs real child processes; only the clock is fake.</summary>
public sealed class WorkerProcessManagerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("worker_pool_").FullName;
    private readonly FakeTimeProvider _time = new();
    private readonly ListLogger _log = new();
    private WorkerProcessManager? _manager;

    private WorkerProcessManager Start(WorkerLaunchOptions launch, int poolSize = 1)
    {
        _manager = new WorkerProcessManager(launch, poolSize, _log, _time);
        _manager.Initialize();
        return _manager;
    }

    private WorkerLaunchOptions Worker(string provider) => new("dotnet", $"\"{Path.Combine(AppContext.BaseDirectory, "SkiJobControl.Worker.dll")}\"",
        new Dictionary<string, string>
        {
            [JobRepositoryOptions.ProviderEnvVar] = provider,
            [JobRepositoryOptions.ConnectionStringEnvVar] = "",
            [FileJobRepository.JobsFileEnvVar] = Path.Combine(_dir, "jobs.json")
        });

    private WorkerLaunchOptions HealthyWorker() => Worker("File");

    /// <summary>Exits before it reports Ready, because the connection string is empty.</summary>
    private WorkerLaunchOptions CrashingWorker() => Worker("Oracle");

    /// <summary>Keeps running but never reports Ready.</summary>
    private static WorkerLaunchOptions SilentWorker() =>
        OperatingSystem.IsWindows() ? new("ping", "-n 60 127.0.0.1") : new("sleep", "60");

    [Fact]
    public async Task WorkerThatExitsBeforeReady_IsRestartedWithGrowingDelay()
    {
        Start(CrashingWorker());

        await AssertRetriesAfter("Started worker", 1, 2, 4);
    }

    [Fact]
    public async Task ProcessThatCannotBeStarted_IsRetriedWithGrowingDelay()
    {
        var notExecutable = Path.Combine(_dir, "worker.exe");
        File.WriteAllText(notExecutable, "not a program");
        Start(new WorkerLaunchOptions(notExecutable));

        await AssertRetriesAfter("Failed to start worker", 1, 2, 4);
    }

    /// <summary>The Nth attempt happens only once the Nth delay has passed in full.</summary>
    private async Task AssertRetriesAfter(string attempt, params int[] delays)
    {
        for (int i = 0; i < delays.Length; i++)
        {
            await WaitUntil(() => _log.Count("Worker start failed") == i + 1);
            _time.Advance(TimeSpan.FromSeconds(delays[i]) - TimeSpan.FromMilliseconds(1));
            await Task.Delay(200);
            Assert.Equal(i + 1, _log.Count(attempt));
            _time.Advance(TimeSpan.FromMilliseconds(1));
            await WaitUntil(() => _log.Count(attempt) == i + 2);
        }
    }

    [Fact]
    public async Task FailuresOfSeveralWorkersAtOnce_CountAsOne()
    {
        Start(CrashingWorker(), poolSize: 4);

        await WaitUntil(() => _log.Count("exited (") == 4);
        _time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntil(() => _log.Count("Started worker") == 8);
    }

    [Fact]
    public async Task CrashOutput_IsLogged()
    {
        Start(CrashingWorker());
        await WaitUntil(() => _log.Count("(Parameter 'connectionString')") > 0);
    }

    [Fact]
    public async Task ReadyWorkerThatIsKilled_IsReplacedImmediately()
    {
        var pool = Start(HealthyWorker());
        int? first = null, second = null;
        await WaitUntil(() => (first = pool.TryReserveIdleWorker()) is not null);

        Assert.True(pool.KillWorker(first!.Value, null, WorkerLossReason.OperatorTerminated));

        await WaitUntil(() => (second = pool.TryReserveIdleWorker()) is not null); // the clock has not moved
        Assert.NotEqual(first, second);
    }

    /// <summary>Also after a job that did not exist: what counts is that the worker can take another one.</summary>
    [Fact]
    public async Task WorkerIdle_IsRaised_WhenAWorkerIsReady_AndAfterEachJob()
    {
        var idle = new SemaphoreSlim(0);
        _manager = new WorkerProcessManager(HealthyWorker(), 1, _log, _time);
        _manager.WorkerIdle += () => idle.Release();
        _manager.Initialize();
        Assert.True(await idle.WaitAsync(TimeSpan.FromSeconds(20)));

        var pid = _manager.TryReserveIdleWorker()!.Value;
        _manager.ReleaseReservation(pid); // the dispatcher itself: must not wake it, or an empty queue would be polled without pause
        Assert.False(await idle.WaitAsync(200));

        _manager.TryReserveIdleWorker();
        Assert.True(_manager.AssignJob(pid, "NO_SUCH_JOB", "E", null));
        Assert.True(await idle.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(pid, _manager.TryReserveIdleWorker());
    }

    [Fact]
    public async Task WorkerThatNeverReportsReady_GetsNoJob_AndIsKilledAfterTheStartTimeout()
    {
        var pool = Start(SilentWorker());
        await Task.Delay(200);
        Assert.Null(pool.TryReserveIdleWorker());

        _time.Advance(TimeSpan.FromSeconds(59));
        pool.KillTimedOutWorkers(TimeSpan.FromMinutes(5));
        await Task.Delay(200);
        Assert.Single(pool.GetPoolSnapshot());

        _time.Advance(TimeSpan.FromSeconds(2));
        pool.KillTimedOutWorkers(TimeSpan.FromMinutes(5));
        await WaitUntil(() => _log.Count("Worker start failed") == 1);
        Assert.Empty(pool.GetPoolSnapshot());
    }

    [Fact]
    public async Task ScaleDown_WhileWorkersAreStarting_RemovesTheSurplus()
    {
        var pool = Start(HealthyWorker(), poolSize: 3);
        pool.Scale(1);

        await WaitUntil(() => _log.Count("exited (") == 2);
        await WaitUntil(() => pool.TryReserveIdleWorker() is not null);
        Assert.Single(pool.GetPoolSnapshot());
        Assert.Equal(3, _log.Count("Started worker"));
    }

    [Fact]
    public async Task Shutdown_KillsAWorkerThatIgnoresTerminate_AndReportsItsJob()
    {
        var pool = new WorkerProcessManager(SilentWorker(), 1, _log); // real clock: this waits for the terminate grace
        _manager = pool;
        var lost = new ConcurrentQueue<WorkerLostJob>();
        pool.WorkerLostJob += lost.Enqueue;
        pool.Initialize();
        var pid = pool.GetPoolSnapshot().Single().ProcessId;
        Assert.True(pool.AssignJob(pid, "J", "E", null));

        await pool.ShutdownAsync(TimeSpan.Zero);

        Assert.Equal(new WorkerLostJob(pid, "J", "E", WorkerLossReason.HostStopping), Assert.Single(lost) with { Duration = null });
        Assert.Empty(pool.GetPoolSnapshot());
        Assert.Equal(1, _log.Count("Started worker"));
    }

    [Fact]
    public async Task JobTimeout_OverridesTheDefault_InBothDirections()
    {
        var pool = Start(SilentWorker(), poolSize: 3); // never answers; all of this happens within StartTimeout
        var pids = pool.GetPoolSnapshot().Select(w => w.ProcessId).ToArray();
        Assert.True(pool.AssignJob(pids[0], "SHORT", "E1", TimeSpan.FromSeconds(5)));
        Assert.True(pool.AssignJob(pids[1], "DEFAULT", "E2", null));
        Assert.True(pool.AssignJob(pids[2], "LONG", "E3", TimeSpan.FromSeconds(25)));
        async Task AssertKills(string jobId)
        {
            var killed = pool.KillTimedOutWorkers(TimeSpan.FromSeconds(15)).Where(w => w.CurrentJobId is not null);
            Assert.Equal(jobId, Assert.Single(killed).CurrentJobId);
            await WaitUntil(() => pool.GetPoolSnapshot().All(w => w.CurrentJobId != jobId));
        }

        _time.Advance(TimeSpan.FromSeconds(6));
        await AssertKills("SHORT");
        _time.Advance(TimeSpan.FromSeconds(10));
        await AssertKills("DEFAULT");
        _time.Advance(TimeSpan.FromSeconds(10));
        await AssertKills("LONG");
    }

    [Fact]
    public async Task Dispose_CancelsThePendingRestart()
    {
        var pool = Start(CrashingWorker());
        await WaitUntil(() => _log.Count("Worker start failed") == 1);

        pool.Dispose();
        _time.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(200);

        Assert.Equal(1, _log.Count("Started worker"));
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
        _manager?.Dispose();
        foreach (var w in _manager?.GetPoolSnapshot() ?? []) _manager!.KillWorker(w.ProcessId, null, WorkerLossReason.OperatorTerminated);
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a worker may still be closing the file on Windows */ }
    }

    private sealed class ListLogger : ILogger<WorkerProcessManager>
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public int Count(string text) => _messages.Count(m => m.Contains(text, StringComparison.Ordinal));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _messages.Enqueue(formatter(state, exception));
    }
}
