using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using SkiJobControl.Console.Options;
using SkiJobControl.Console.Services;
using SkiJobControl.Console.Telemetry;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Tests;

public class QueueStatsAndRetentionTests
{
    private readonly Mock<IJobRepository> _repo = new();
    private readonly Mock<ISystemEventLog> _events = new();
    private readonly FakeTimeProvider _time = new();
    private readonly QueueStatsCache _cache;

    public QueueStatsAndRetentionTests() => _cache = new QueueStatsCache(_repo.Object, _time);

    private void VerifyCounted(int times) => _repo.Verify(r => r.GetQueueStatsAsync(It.IsAny<CancellationToken>()), Times.Exactly(times));

    [Fact]
    public async Task Cache_CountsOnce_UntilItExpiresOrIsInvalidated()
    {
        await _cache.GetAsync();
        _time.Advance(QueueStatsCache.MaxAge - TimeSpan.FromMilliseconds(1));
        await _cache.GetAsync();
        VerifyCounted(1);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        await _cache.GetAsync();
        VerifyCounted(2);

        _cache.Invalidate();
        await _cache.GetAsync();
        VerifyCounted(3);
    }

    [Fact]
    public async Task Cache_ConcurrentCallers_ShareOneCount()
    {
        var counting = new TaskCompletionSource<QueueStats>();
        _repo.Setup(r => r.GetQueueStatsAsync(It.IsAny<CancellationToken>())).Returns(counting.Task);

        var callers = Enumerable.Range(0, 10).Select(_ => _cache.GetAsync()).ToList();
        counting.SetResult(new QueueStats(1, 2, 3, 4));

        Assert.All(await Task.WhenAll(callers), s => Assert.Equal(new QueueStats(1, 2, 3, 4), s));
        VerifyCounted(1);
    }

    [Fact]
    public async Task Cache_DoesNotKeepACountThatWasOutdatedWhileItRan()
    {
        var counting = new TaskCompletionSource<QueueStats>();
        _repo.SetupSequence(r => r.GetQueueStatsAsync(It.IsAny<CancellationToken>()))
            .Returns(counting.Task).ReturnsAsync(new QueueStats(1, 0, 0, 0));

        var before = _cache.GetAsync();
        _cache.Invalidate(); // a job is queued while the first count is still running
        counting.SetResult(default);
        await before;

        Assert.Equal(1, (await _cache.GetAsync()).Pending);
    }

    [Fact]
    public async Task QueueMetrics_ReportEachStatus_AndDisappearWhenTheStoreIsUnreachable()
    {
        _repo.SetupSequence(r => r.GetQueueStatsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueStats(5, 2, 9, 1)).ThrowsAsync(new IOException("db down"));
        using var metrics = new ConsoleMetrics(new NodeSessionManager(_time));
        var sampler = new QueueMetricsSampler(_cache, metrics, _time, NullLogger<QueueMetricsSampler>.Instance);
        var measured = new Dictionary<string, int>();
        using var listener = new MeterListener();
        // Other tests create a meter of the same name in parallel.
        listener.InstrumentPublished = (i, l) => { if (i == metrics.QueueJobs) l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<int>((_, value, tags, _) => measured[(string)tags[0].Value!] = value);
        listener.Start();

        await sampler.SampleOnceAsync(CancellationToken.None);
        listener.RecordObservableInstruments();
        Assert.Equal(new() { ["pending"] = 5, ["processing"] = 2, ["succeeded"] = 9, ["failed"] = 1 }, measured);

        measured.Clear();
        _time.Advance(QueueStatsCache.MaxAge);
        await sampler.SampleOnceAsync(CancellationToken.None);
        listener.RecordObservableInstruments();
        Assert.Empty(measured);
    }

    private JobRetentionService Retention(int succeededDays, int failedDays) => new(_repo.Object, _cache, _events.Object,
        Microsoft.Extensions.Options.Options.Create(new RetentionOptions { SucceededDays = succeededDays, FailedDays = failedDays }),
        _time, NullLogger<JobRetentionService>.Instance);

    [Fact]
    public async Task Retention_DeletesNothingByDefault()
    {
        using var service = Retention(0, 0);
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;
        await service.PurgeOnceAsync(CancellationToken.None);

        _repo.Verify(r => r.PurgeFinishedJobsAsync(It.IsAny<JobStatus>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Retention_DeletesInBatches_OnlyTheConfiguredStatus()
    {
        _repo.SetupSequence(r => r.PurgeFinishedJobsAsync(JobStatus.Succeeded, TimeSpan.FromDays(30), JobRetentionService.BatchSize, It.IsAny<CancellationToken>()))
            .ReturnsAsync(JobRetentionService.BatchSize).ReturnsAsync(7);

        await Retention(30, 0).PurgeOnceAsync(CancellationToken.None);

        _repo.Verify(r => r.PurgeFinishedJobsAsync(JobStatus.Succeeded, It.IsAny<TimeSpan>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _repo.Verify(r => r.PurgeFinishedJobsAsync(JobStatus.Failed, It.IsAny<TimeSpan>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _events.Verify(e => e.WriteAsync(SystemEventLevel.Info, "Deleted 1007 Succeeded job(s) older than 30 day(s)", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Retention_KeepsRunningEveryHour_AfterAFailure()
    {
        var calls = new SemaphoreSlim(0);
        _repo.Setup(r => r.PurgeFinishedJobsAsync(JobStatus.Failed, TimeSpan.FromDays(90), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Release()).ThrowsAsync(new IOException("db down"));
        using var service = Retention(0, 90);

        await service.StartAsync(CancellationToken.None);
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(10)));
        var again = false;
        for (var i = 0; i < 100 && !again; i++) // the timer may not be waiting yet when the first call returns
        {
            _time.Advance(TimeSpan.FromHours(1));
            again = await calls.WaitAsync(TimeSpan.FromMilliseconds(100));
        }
        Assert.True(again);
        await service.StopAsync(CancellationToken.None);
    }
}
