using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Time.Testing;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Tests;

public class FileJobRepositoryTests : IDisposable
{
    private readonly string _testFile = Path.Combine(Path.GetTempPath(), $"test_jobs_{Guid.NewGuid():N}.json");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private void Seed(params Job[] jobs) => File.WriteAllText(_testFile, JsonSerializer.Serialize(jobs.ToList(), Json));

    private void Seed(int count) => Seed(Enumerable.Range(1, count)
        .Select(i => new Job { JobId = $"TEST_{i:000}", UpdateTimeUtc = _time.GetUtcNow().UtcDateTime.AddSeconds(i) }).ToArray());

    private FileJobRepository Repo() => new(_testFile, _time);

    [Fact]
    public async Task DequeueJobAsync_ShouldReturnOldestPendingJob_WithLease()
    {
        Seed(2);
        var repo = Repo();

        var job = await repo.DequeueJobAsync("worker_1", Lease);

        Assert.NotNull(job);
        Assert.Equal("TEST_001", job.JobId);
        Assert.Equal(JobStatus.Processing, job.Status);
        Assert.Equal("worker_1", job.WorkerId);
        Assert.Equal(_time.GetUtcNow().UtcDateTime + Lease, job.LeaseExpireUtc);
    }

    [Fact]
    public async Task DequeueJobAsync_PrefersHigherPriority_AndSkipsNotYetDue()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        Seed(
            new Job { JobId = "LOW", Priority = 0, UpdateTimeUtc = now },
            new Job { JobId = "HIGH_FUTURE", Priority = 10, ScheduledAtUtc = now.AddHours(1), UpdateTimeUtc = now },
            new Job { JobId = "HIGH", Priority = 5, UpdateTimeUtc = now.AddSeconds(5) });

        var first = await Repo().DequeueJobAsync("w", Lease);
        var second = await Repo().DequeueJobAsync("w", Lease);
        var third = await Repo().DequeueJobAsync("w", Lease);

        Assert.Equal("HIGH", first!.JobId);
        Assert.Equal("LOW", second!.JobId);
        Assert.Null(third);
    }

    [Fact]
    public async Task DequeueJobAsync_ConcurrentInstances_NeverReturnSameJobTwice()
    {
        Seed(20);
        // Separate instances simulate separate processes sharing the file
        var repos = Enumerable.Range(0, 4).Select(_ => Repo()).ToArray();

        var tasks = Enumerable.Range(0, 40).Select(i => Task.Run(() => repos[i % repos.Length].DequeueJobAsync($"w{i}", Lease)));
        var results = await Task.WhenAll(tasks);

        var ids = results.Where(j => j != null).Select(j => j!.JobId).ToList();
        Assert.Equal(20, ids.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    /// <summary>
    /// The lock must live next to the jobs file: containers share that folder, but not the OS objects behind a named mutex.
    /// </summary>
    [Fact]
    public async Task Operations_WaitForTheLockFileNextToTheJobsFile()
    {
        Seed(1);
        var repo = Repo();

        Task<Job?> dequeue;
        using (new FileStream(_testFile + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            dequeue = Task.Run(() => repo.DequeueJobAsync("w1", Lease));
            await Task.Delay(300);
            Assert.False(dequeue.IsCompleted, "the job was claimed while another process held the lock");
        }

        // The file stays behind after release (as after a crash) and must not block anyone.
        Assert.Equal("TEST_001", (await dequeue.WaitAsync(TimeSpan.FromSeconds(10)))!.JobId);
        Assert.True(File.Exists(_testFile + ".lock"));
    }

    [Fact]
    public async Task RequeueFailedJob_ResetsRetryState_OnlyForFailedJobs()
    {
        Seed(
            new Job { JobId = "F", Status = JobStatus.Failed, RetryCount = 3, MaxRetries = 3, WorkerId = "w", ScheduledAtUtc = _time.GetUtcNow().UtcDateTime.AddHours(1) },
            new Job { JobId = "P", Status = JobStatus.Processing, WorkerId = "w" });
        var repo = Repo();

        Assert.True(await repo.RequeueFailedJobAsync("F"));
        Assert.False(await repo.RequeueFailedJobAsync("F"));
        Assert.False(await repo.RequeueFailedJobAsync("P"));
        Assert.False(await repo.RequeueFailedJobAsync("missing"));

        var job = await repo.GetJobByIdAsync("F");
        Assert.Equal(JobStatus.Pending, job!.Status);
        Assert.Equal(0, job.RetryCount);
        Assert.Null(job.ScheduledAtUtc);
        Assert.Null(job.WorkerId);
        Assert.Equal("F", (await repo.DequeueJobAsync("w2", Lease))!.JobId);
        Assert.Equal(JobStatus.Processing, (await repo.GetJobByIdAsync("P"))!.Status);
    }

    [Fact]
    public async Task ReclaimExpiredLeases_RequeuesJob_WithBackoffAndRetryCount()
    {
        Seed(1);
        var repo = Repo();
        await repo.DequeueJobAsync("w1", Lease);

        _time.Advance(Lease + TimeSpan.FromSeconds(1));
        var reclaimed = await repo.ReclaimExpiredLeasesAsync();
        var job = await repo.GetJobByIdAsync("TEST_001");

        Assert.Equal(1, reclaimed);
        Assert.Equal(JobStatus.Pending, job!.Status);
        Assert.Equal(1, job.RetryCount);
        Assert.Null(job.WorkerId);
        Assert.Null(job.LeaseExpireUtc);
        Assert.Equal("Lease expired", job.LastError);
        Assert.True(job.ScheduledAtUtc > _time.GetUtcNow().UtcDateTime, "re-queued job should be delayed by backoff");

        // Not due yet → cannot be dequeued; after backoff → can
        Assert.Null(await repo.DequeueJobAsync("w2", Lease));
        _time.Advance(TimeSpan.FromMinutes(6));
        Assert.NotNull(await repo.DequeueJobAsync("w2", Lease));
    }

    [Fact]
    public async Task ReclaimExpiredLeases_DoesNotTouchActiveLeases()
    {
        Seed(1);
        var repo = Repo();
        await repo.DequeueJobAsync("w1", Lease);
        _time.Advance(Lease - TimeSpan.FromSeconds(1));

        Assert.Equal(0, await repo.ReclaimExpiredLeasesAsync());
        Assert.Equal(JobStatus.Processing, (await repo.GetJobByIdAsync("TEST_001"))!.Status);
    }

    [Fact]
    public async Task RenewLease_ExtendsLease_OnlyForOwner()
    {
        Seed(1);
        var repo = Repo();
        var claimed = await repo.DequeueJobAsync("w1", Lease);
        _time.Advance(TimeSpan.FromSeconds(20));

        Assert.False(await repo.RenewLeaseAsync("TEST_001", "someone_else", Lease));
        Assert.True(await repo.RenewLeaseAsync("TEST_001", claimed!.ExecutionId!, Lease));

        var job = await repo.GetJobByIdAsync("TEST_001");
        Assert.Equal(_time.GetUtcNow().UtcDateTime + Lease, job!.LeaseExpireUtc);
    }

    [Fact]
    public async Task FailJobAsync_RetriesUntilMaxRetries_ThenFails()
    {
        Seed(new Job { JobId = "J", MaxRetries = 2 });
        var repo = Repo();

        async Task<JobStatus?> RunAndFail()
        {
            _time.Advance(TimeSpan.FromMinutes(6)); // past the retry backoff
            var claimed = await repo.DequeueJobAsync("w1", Lease);
            return await repo.FailJobAsync("J", claimed!.ExecutionId!, "boom");
        }

        Assert.Equal(JobStatus.Pending, await RunAndFail());
        Assert.Equal(JobStatus.Pending, await RunAndFail());
        Assert.Equal(JobStatus.Failed, await RunAndFail());

        var job = await repo.GetJobByIdAsync("J");
        Assert.Equal(2, job!.RetryCount);
        Assert.Equal("boom", job.LastError);
    }

    [Fact]
    public async Task CompleteJobAsync_ClearsLeaseAndError()
    {
        Seed(1);
        var repo = Repo();
        var claimed = await repo.DequeueJobAsync("w1", Lease);

        Assert.True(await repo.CompleteJobAsync("TEST_001", claimed!.ExecutionId!));
        var job = await repo.GetJobByIdAsync("TEST_001");

        Assert.Equal(JobStatus.Succeeded, job!.Status);
        Assert.Null(job.LeaseExpireUtc);
        Assert.Equal(0, await repo.ReclaimExpiredLeasesAsync());
    }

    [Fact]
    public async Task EnqueueJobAsync_RejectsDuplicateId_AndListsByStatus()
    {
        Seed(1);
        var repo = Repo();

        await repo.EnqueueJobAsync(new Job { JobId = "NEW", JobType = "noop" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.EnqueueJobAsync(new Job { JobId = "NEW" }));

        var pending = await repo.ListJobsAsync(JobStatus.Pending);
        var stats = await repo.GetQueueStatsAsync();
        Assert.Equal(2, pending.Count);
        Assert.Equal(new QueueStats(2, 0, 0, 0), stats);
    }

    public void Dispose()
    {
        File.Delete(_testFile);
        File.Delete(_testFile + ".lock");
    }
}
