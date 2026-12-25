using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Host;
using SkiJobControl.Host.Options;

namespace SkiJobControl.Tests;

public class JobDispatcherTests
{
    private readonly Mock<IWorkerPool> _pool = new();
    private readonly Mock<IJobRepository> _repo = new();
    private readonly NodeControlState _state = new();
    private readonly IOptions<SkiHostOptions> _options = Microsoft.Extensions.Options.Options.Create(new SkiHostOptions { NodeId = "node-1", LeaseSeconds = 45 });

    private JobDispatcher Create() => new(
        _pool.Object, _repo.Object, _state, _options, new NodeIdentity(_options),
        new HostMetrics(_pool.Object), NullLogger<JobDispatcher>.Instance);

    [Fact]
    public async Task DispatchOnce_AssignsJob_WithConfiguredLease()
    {
        _pool.Setup(p => p.TryReserveIdleWorker()).Returns(42);
        _pool.Setup(p => p.AssignJob(42, "J1", "E1", null)).Returns(true);
        _repo.Setup(r => r.DequeueJobAsync("node-1", TimeSpan.FromSeconds(45), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new Job { JobId = "J1", ExecutionId = "E1" });

        var assigned = await Create().DispatchOnceAsync(CancellationToken.None);

        Assert.True(assigned);
        _pool.Verify(p => p.AssignJob(42, "J1", "E1", null), Times.Once);
        _pool.Verify(p => p.ReleaseReservation(It.IsAny<int>()), Times.Never);
    }

    /// <summary>With an interval that never passes here, so only the worker's event can make it look again.</summary>
    [Fact]
    public async Task Run_GivesTheNextJobToAWorker_AsSoonAsItIsIdle()
    {
        _options.Value.PollIntervalMs = 60000;
        var idle = 2;
        var assigned = new SemaphoreSlim(0);
        _pool.Setup(p => p.TryReserveIdleWorker()).Returns(() => Interlocked.Decrement(ref idle) >= 0 ? 1 : null);
        _pool.Setup(p => p.AssignJob(1, It.IsAny<string>(), It.IsAny<string>(), null)).Returns(true).Callback(() => assigned.Release());
        _repo.Setup(r => r.DequeueJobAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(() => new Job { JobId = "J", ExecutionId = "E" });
        using var stop = new CancellationTokenSource();
        var run = Create().RunAsync(stop.Token);

        for (var i = 0; i < 2; i++) Assert.True(await assigned.WaitAsync(TimeSpan.FromSeconds(5)), "both idle workers get a job at once");
        Assert.False(await assigned.WaitAsync(200));

        Interlocked.Exchange(ref idle, 1);
        _pool.Raise(p => p.WorkerIdle += null);
        Assert.True(await assigned.WaitAsync(TimeSpan.FromSeconds(5)), "the worker that finished gets the next job at once");

        stop.Cancel();
        await run;
    }

    [Fact]
    public async Task DispatchOnce_ReleasesReservation_WhenQueueEmpty()
    {
        _pool.Setup(p => p.TryReserveIdleWorker()).Returns(7);
        _repo.Setup(r => r.DequeueJobAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync((Job?)null);

        Assert.False(await Create().DispatchOnceAsync(CancellationToken.None));
        _pool.Verify(p => p.ReleaseReservation(7), Times.Once);
    }

    [Fact]
    public async Task DispatchOnce_ReleasesReservation_WhenRepositoryThrows()
    {
        _pool.Setup(p => p.TryReserveIdleWorker()).Returns(7);
        _repo.Setup(r => r.DequeueJobAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("db down"));

        await Assert.ThrowsAsync<IOException>(() => Create().DispatchOnceAsync(CancellationToken.None));
        _pool.Verify(p => p.ReleaseReservation(7), Times.Once);
    }

    [Fact]
    public async Task DispatchOnce_WhenAssignFails_FailsJobSoItIsRetried()
    {
        _pool.Setup(p => p.TryReserveIdleWorker()).Returns(7);
        _pool.Setup(p => p.AssignJob(7, "J1", "E1", null)).Returns(false);
        _repo.Setup(r => r.DequeueJobAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Job { JobId = "J1", ExecutionId = "E1" });

        Assert.False(await Create().DispatchOnceAsync(CancellationToken.None));
        _pool.Verify(p => p.ReleaseReservation(7), Times.Once);
        _repo.Verify(r => r.FailJobAsync("J1", "E1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DispatchOnce_DoesNothing_WhenNoIdleWorker()
    {
        _pool.Setup(p => p.TryReserveIdleWorker()).Returns((int?)null);

        Assert.False(await Create().DispatchOnceAsync(CancellationToken.None));
        _repo.Verify(r => r.DequeueJobAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DispatchOnce_DoesNotDequeue_WhenPausedOrDraining(bool pause, bool drain)
    {
        if (pause) _state.Pause();
        if (drain) _state.Drain();
        _pool.Setup(p => p.TryReserveIdleWorker()).Returns(1);

        Assert.False(await Create().DispatchOnceAsync(CancellationToken.None));
        _pool.Verify(p => p.TryReserveIdleWorker(), Times.Never);

        _state.Resume();
        Assert.True(_state.AcceptsJobs);
    }
}

public class JobMaintenanceTests
{
    private readonly Mock<IWorkerPool> _pool = new();
    private readonly Mock<IJobRepository> _repo = new();
    private readonly FakeTimeProvider _time = new();
    private readonly IOptions<SkiHostOptions> _options = Microsoft.Extensions.Options.Options.Create(new SkiHostOptions
    {
        NodeId = "node-1", JobTimeoutSeconds = 120, LeaseSeconds = 60, ReclaimIntervalSeconds = 30
    });

    private JobMaintenance Create() => new(
        _pool.Object, _repo.Object, _options,
        new HostMetrics(_pool.Object), NullLogger<JobMaintenance>.Instance, _time);

    private static WorkerSnapshot Busy(int pid, string job) => new(pid, job, "E-" + job, WorkerProcessManager.StatusRunning, DateTime.UtcNow, 10);

    [Fact]
    public async Task RunOnce_KillsTimedOutWorkers_RenewsLeases_AndReclaims()
    {
        _pool.Setup(p => p.GetPoolSnapshot()).Returns([Busy(1, "A"), Busy(2, "B"), new WorkerSnapshot(3, null, null, WorkerProcessManager.StatusIdle, null, 0)]);
        _pool.Setup(p => p.KillTimedOutWorkers(TimeSpan.FromSeconds(120))).Returns([]);
        _repo.Setup(r => r.RenewLeaseAsync(It.IsAny<string>(), It.IsAny<string>(), TimeSpan.FromSeconds(60), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _repo.Setup(r => r.ReclaimExpiredLeasesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(2);

        await Create().RunOnceAsync(CancellationToken.None);

        _pool.Verify(p => p.KillTimedOutWorkers(TimeSpan.FromSeconds(120)), Times.Once);
        _repo.Verify(r => r.RenewLeaseAsync("A", "E-A", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Once);
        _repo.Verify(r => r.RenewLeaseAsync("B", "E-B", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Once);
        _repo.Verify(r => r.ReclaimExpiredLeasesAsync(It.IsAny<CancellationToken>()), Times.Once);
        _pool.Verify(p => p.CancelJob(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task RunOnce_CancelsJob_WhenLeaseIsNoLongerOurs()
    {
        _pool.Setup(p => p.GetPoolSnapshot()).Returns([Busy(1, "A")]);
        _pool.Setup(p => p.KillTimedOutWorkers(It.IsAny<TimeSpan>())).Returns([]);
        _repo.Setup(r => r.RenewLeaseAsync("A", "E-A", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Create().RunOnceAsync(CancellationToken.None);

        _pool.Verify(p => p.CancelJob(1, "A", "E-A"), Times.Once);
    }

    [Fact]
    public async Task RunOnce_ReclaimsOnlyOncePerInterval()
    {
        _pool.Setup(p => p.GetPoolSnapshot()).Returns([]);
        _pool.Setup(p => p.KillTimedOutWorkers(It.IsAny<TimeSpan>())).Returns([]);
        _repo.Setup(r => r.ReclaimExpiredLeasesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);
        var m = Create();

        await m.RunOnceAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(10));
        await m.RunOnceAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(25));
        await m.RunOnceAsync(CancellationToken.None);

        _repo.Verify(r => r.ReclaimExpiredLeasesAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }
}
