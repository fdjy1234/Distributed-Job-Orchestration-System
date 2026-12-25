using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using SkiJobControl.Console.Options;
using SkiJobControl.Console.Services;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Tests;

public class JobCleanupTests
{
    private readonly Mock<IJobRepository> _repo = new();
    private readonly Mock<ISystemEventStore> _eventStore = new();
    private readonly RecordingSystemEventLog _events = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));

    private JobCleanup Create(int days) => new(_repo.Object, _eventStore.Object, _events,
        Microsoft.Extensions.Options.Options.Create(new ConsoleOptions { JobRetentionDays = days }), NullLogger<JobCleanup>.Instance, _time);

    [Fact]
    public async Task DeletesInBatches_UntilNothingOldIsLeft()
    {
        var cutoffs = new List<DateTime>();
        var results = new Queue<int>([JobCleanup.BatchSize, JobCleanup.BatchSize, 5]);
        _repo.Setup(r => r.DeleteFinishedJobsAsync(It.IsAny<DateTime>(), JobCleanup.BatchSize, It.IsAny<CancellationToken>()))
            .Callback((DateTime cutoff, int _, CancellationToken _) => cutoffs.Add(cutoff))
            .ReturnsAsync(results.Dequeue);

        await Create(days: 30).CleanOnceAsync(CancellationToken.None);

        Assert.Empty(results);
        Assert.Equal(new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc), Assert.Single(cutoffs.Distinct()));
        Assert.True(_events.Has(SystemEventLevel.Info, $"{2 * JobCleanup.BatchSize + 5} finished job(s) older than 30 days deleted"));
    }

    [Fact]
    public async Task NothingToDelete_WritesNoEvent()
    {
        await Create(days: 30).CleanOnceAsync(CancellationToken.None);
        Assert.Empty(_events.Events);
    }

    [Fact]
    public async Task ZeroDays_KeepsEverything()
    {
        var cleanup = Create(days: 0);
        await cleanup.StartAsync(CancellationToken.None);
        await cleanup.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(_repo.Invocations);
    }

    [Fact]
    public async Task FailedRun_IsTriedAgainAnHourLater()
    {
        _repo.Setup(r => r.DeleteFinishedJobsAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("db down"));
        using var cleanup = Create(days: 30);
        await cleanup.StartAsync(CancellationToken.None);
        await WaitUntil(() => _repo.Invocations.Count == 1);

        await WaitUntil(() => { _time.Advance(TimeSpan.FromMinutes(61)); return _repo.Invocations.Count >= 2; });

        await cleanup.StopAsync(CancellationToken.None);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 200, "Condition not met");
            await Task.Delay(25);
        }
    }
}

public class QueueStatsCacheTests
{
    private readonly Mock<IJobRepository> _repo = new();
    private readonly FakeTimeProvider _time = new();
    private int Queries => _repo.Invocations.Count;

    [Fact]
    public async Task CallersShareOneQuery_UntilItExpiresOrIsInvalidated()
    {
        var first = new TaskCompletionSource<QueueStats>();
        _repo.Setup(r => r.GetQueueStatsAsync(It.IsAny<CancellationToken>())).Returns(first.Task);
        var cache = new QueueStatsCache(_repo.Object, _time);

        var callers = Enumerable.Range(0, 20).Select(_ => cache.GetAsync(CancellationToken.None)).ToList();
        first.SetResult(new QueueStats(1, 2, 3, 4));
        Assert.All(await Task.WhenAll(callers), s => Assert.Equal(new QueueStats(1, 2, 3, 4), s));
        await cache.GetAsync(CancellationToken.None);
        Assert.Equal(1, Queries);

        _time.Advance(QueueStatsCache.MaxAge);
        await cache.GetAsync(CancellationToken.None);
        Assert.Equal(2, Queries);

        cache.Invalidate();
        await cache.GetAsync(CancellationToken.None);
        Assert.Equal(3, Queries);
    }

    [Fact]
    public async Task OneCallerGivingUp_DoesNotAffectTheOthers()
    {
        var query = new TaskCompletionSource<QueueStats>();
        _repo.Setup(r => r.GetQueueStatsAsync(It.IsAny<CancellationToken>())).Returns(query.Task);
        var cache = new QueueStatsCache(_repo.Object, _time);
        using var closedBrowser = new CancellationTokenSource();

        var gone = cache.GetAsync(closedBrowser.Token);
        var waiting = cache.GetAsync(CancellationToken.None);
        closedBrowser.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gone);
        query.SetResult(new QueueStats(1, 0, 0, 0));

        Assert.Equal(1, (await waiting).Pending);
    }

    [Fact]
    public async Task Failure_IsSharedToo_ThenRetried()
    {
        _repo.Setup(r => r.GetQueueStatsAsync(It.IsAny<CancellationToken>())).Throws(new IOException("db down")); // synchronously, like the file store
        var cache = new QueueStatsCache(_repo.Object, _time);

        await Assert.ThrowsAsync<IOException>(() => cache.GetAsync(CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => cache.GetAsync(CancellationToken.None));
        Assert.Equal(1, Queries);

        _time.Advance(QueueStatsCache.MaxAge);
        await Assert.ThrowsAsync<IOException>(() => cache.GetAsync(CancellationToken.None));
        Assert.Equal(2, Queries);
    }
}
