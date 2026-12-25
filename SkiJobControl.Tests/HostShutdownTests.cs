using System.ComponentModel.DataAnnotations;
using System.Diagnostics.Metrics;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging.Abstractions;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Host;
using SkiJobControl.Host.Options;
using SkiJobControl.Protos;

namespace SkiJobControl.Tests;

/// <summary>Stops a real HostService that is running a job in a real Worker process. The Console is unreachable.</summary>
public sealed class HostShutdownTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("host_shutdown_").FullName;
    private readonly FileJobRepository _repo;

    public HostShutdownTests() => _repo = new FileJobRepository(Path.Combine(_dir, "jobs.json"), seedSampleJobs: false);

    [Fact]
    public async Task Stop_LetsTheRunningJobFinish_AndTakesNoNewOne()
    {
        var durations = await StopWhileRunningAsync(drainSeconds: 30, durationMs: 1500);

        Assert.Equal(JobStatus.Succeeded, (await _repo.GetJobByIdAsync("RUNNING"))!.Status);
        Assert.Equal(JobStatus.Pending, (await _repo.GetJobByIdAsync("WAITING"))!.Status);
        var (seconds, result) = Assert.Single(durations);
        Assert.Equal("success", result);
        Assert.InRange(seconds, 1.4, 20);
    }

    [Fact]
    public async Task Stop_ReturnsAJobThatOutlastsTheDrain_WithoutUsingARetry()
    {
        var durations = await StopWhileRunningAsync(drainSeconds: 0, durationMs: 60_000);

        var job = (await _repo.GetJobByIdAsync("RUNNING"))!;
        Assert.Equal((JobStatus.Pending, 0), (job.Status, job.RetryCount));
        Assert.Null(job.ExecutionId);
        Assert.True(job.IsDue(DateTime.UtcNow));
        Assert.Equal("released", Assert.Single(durations).Result);
    }

    /// <returns>What was recorded as <c>skijob.job.duration</c>.</returns>
    private async Task<List<(double Seconds, string? Result)>> StopWhileRunningAsync(int drainSeconds, int durationMs)
    {
        await _repo.EnqueueJobAsync(new Job { JobId = "RUNNING", JobType = "sync", MaxRetries = 0, Priority = 1, Payload = $"{{\"durationMs\":{durationMs},\"steps\":5}}" });

        var options = Microsoft.Extensions.Options.Options.Create(new SkiHostOptions
        {
            NodeId = "node-1", MinPoolSize = 1, PollIntervalMs = 100, ShutdownDrainSeconds = drainSeconds
        });
        var env = JobRepositoryFactory.ToEnvironment(new JobRepositoryOptions(), _repo);
        using var pool = new WorkerProcessManager(
            new WorkerLaunchOptions("dotnet", $"\"{Path.Combine(AppContext.BaseDirectory, "SkiJobControl.Worker.dll")}\"", env),
            1, NullLogger<WorkerProcessManager>.Instance);
        using var metrics = new HostMetrics(pool);
        var durations = new List<(double, string?)>();
        using var listener = new MeterListener();
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) => { lock (durations) durations.Add((value, tags[0].Value?.ToString())); });
        listener.EnableMeasurementEvents(metrics.JobDurationSeconds);
        using var channel = GrpcChannel.ForAddress("http://127.0.0.1:9");
        var state = new NodeControlState();
        var identity = new NodeIdentity(options);
        using var host = new HostService(NullLogger<HostService>.Instance, pool, _repo,
            new JobDispatcher(pool, _repo, state, options, identity, metrics, NullLogger<JobDispatcher>.Instance),
            new JobMaintenance(pool, _repo, options, metrics, NullLogger<JobMaintenance>.Instance),
            new ConsoleSessionClient(new JobControlService.JobControlServiceClient(channel), pool, state, identity, options, metrics, NullLogger<ConsoleSessionClient>.Instance),
            metrics, state, options);

        await host.StartAsync(CancellationToken.None);
        await WaitUntil(() => pool.GetPoolSnapshot().Any(w => w.Status == WorkerProcessManager.StatusRunning));
        await _repo.EnqueueJobAsync(new Job { JobId = "WAITING", JobType = "noop" });

        await host.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        pool.Dispose();
        return durations;
    }

    [Theory]
    [InlineData(60, 20, true)]
    [InlineData(60, 30, true)]
    [InlineData(60, 31, false)] // one missed renewal would lose the lease
    [InlineData(5, 20, false)]
    public void Options_RenewIntervalMustFitTwiceInTheLease(int lease, int renew, bool valid)
    {
        var options = new SkiHostOptions { LeaseSeconds = lease, LeaseRenewIntervalSeconds = renew };
        Assert.Equal(valid, Validator.TryValidateObject(options, new ValidationContext(options), null, validateAllProperties: true));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met");
            await Task.Delay(20);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a worker may still be closing the file on Windows */ }
    }
}
