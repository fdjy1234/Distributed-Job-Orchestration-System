using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using SkiJobControl.Console.Services;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Tests;

public sealed class JobSchedulerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("scheduler_").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly RecordingSystemEventLog _events = new();
    private readonly FileJobRepository _jobs;
    private readonly FileScheduleRepository _schedules;

    public JobSchedulerTests()
    {
        _jobs = new FileJobRepository(Path.Combine(_dir, "jobs.json"), seedSampleJobs: false);
        _schedules = new FileScheduleRepository(Path.Combine(_dir, "schedules.json"));
    }

    private JobScheduler Create(IScheduleRepository? schedules = null) =>
        new(schedules ?? _schedules, _jobs, _events, new QueueStatsCache(_jobs, _time), _time, NullLogger<JobScheduler>.Instance);

    private Task AddAsync(string id = "S", string cron = "*/10 * * * *", bool enabled = true) => _schedules.SaveAsync(new JobSchedule
    {
        ScheduleId = id, Cron = cron, JobType = "noop", Payload = "{\"p\":1}", Priority = 3, MaxRetries = 2, TimeoutSeconds = 9, Enabled = enabled,
        NextRunUtc = CronSchedule.Next(cron, "UTC", _time.GetUtcNow().UtcDateTime)
    });

    private async Task<string[]> JobIdsAsync() => [.. (await _jobs.ListJobsAsync()).Select(j => j.JobId).Order()];

    private async Task FinishAsync()
    {
        while (await _jobs.DequeueJobAsync("n", TimeSpan.FromMinutes(1)) is { } job) await _jobs.CompleteJobAsync(job.JobId, job.ExecutionId!);
    }

    [Fact]
    public async Task DueSchedule_QueuesItsJobOncePerRun()
    {
        await AddAsync();
        await AddAsync("OFF", enabled: false);
        var scheduler = Create();
        await scheduler.RunOnceAsync(default);
        Assert.Empty(await JobIdsAsync());

        _time.Advance(TimeSpan.FromMinutes(10));
        await scheduler.RunOnceAsync(default);
        await scheduler.RunOnceAsync(default);
        var job = (await _jobs.GetJobByIdAsync(Assert.Single(await JobIdsAsync())))!;
        Assert.Equal(("S_202601010010", "noop", "{\"p\":1}", 3, 2, (int?)9), (job.JobId, job.JobType, job.Payload, job.Priority, job.MaxRetries, job.TimeoutSeconds));

        await FinishAsync();
        _time.Advance(TimeSpan.FromMinutes(10));
        await scheduler.RunOnceAsync(default);
        Assert.Equal(["S_202601010010", "S_202601010020"], await JobIdsAsync());
    }

    [Fact]
    public async Task RunIsSkipped_WhileThePreviousJobIsUnfinished()
    {
        await AddAsync();
        _time.Advance(TimeSpan.FromMinutes(10));
        await Create().RunOnceAsync(default);
        _time.Advance(TimeSpan.FromMinutes(10));
        await Create().RunOnceAsync(default);

        Assert.Single(await JobIdsAsync());
        Assert.True(_events.Has(SystemEventLevel.Warn, "Schedule S skipped a run: S_202601010010 is still Pending"));

        await FinishAsync();
        _time.Advance(TimeSpan.FromMinutes(10));
        await Create().RunOnceAsync(default);
        Assert.Equal(["S_202601010010", "S_202601010030"], await JobIdsAsync());
    }

    [Fact]
    public async Task AfterAnOutage_ItRunsOnce()
    {
        await AddAsync();
        _time.Advance(TimeSpan.FromHours(5));
        var scheduler = Create();
        await scheduler.RunOnceAsync(default);
        await FinishAsync();
        await scheduler.RunOnceAsync(default);

        Assert.Single(await JobIdsAsync());
        Assert.Equal(new DateTime(2026, 1, 1, 5, 10, 0), (await _schedules.GetAsync("S"))!.NextRunUtc);
    }

    [Fact]
    public async Task TwoConsoles_QueueARunOnce()
    {
        await AddAsync();
        _time.Advance(TimeSpan.FromMinutes(10));
        var seenByBoth = await _schedules.ListAsync();
        var stale = new Mock<IScheduleRepository>();
        stale.Setup(s => s.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(seenByBoth);
        stale.Setup(s => s.AdvanceAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((string id, DateTime run, DateTime next, string? job, CancellationToken ct) => _schedules.AdvanceAsync(id, run, next, job, ct));

        await Create().RunOnceAsync(default);
        await Create(stale.Object).RunOnceAsync(default);

        Assert.Single(await JobIdsAsync());
        Assert.Single(_events.Events);
    }

    [Fact]
    public async Task ABrokenSchedule_DoesNotStopTheOthers()
    {
        await AddAsync("GOOD");
        await _schedules.SaveAsync(new JobSchedule { ScheduleId = "BAD", Cron = "nonsense", JobType = "noop", NextRunUtc = _time.GetUtcNow().UtcDateTime });
        _time.Advance(TimeSpan.FromMinutes(10));
        await Create().RunOnceAsync(default);
        Assert.Equal(["GOOD_202601010010"], await JobIdsAsync());
    }

    [Theory]
    [InlineData("30 2 * * *", "Asia/Taipei", "2026-01-01T18:30:00Z")]
    [InlineData("0 9 * * MON", "UTC", "2026-01-05T09:00:00Z")]
    public void Cron_IsReadInItsTimeZone(string cron, string zone, string expected) =>
        Assert.Equal(DateTime.Parse(expected).ToUniversalTime(), CronSchedule.Next(cron, zone, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}

public class SystemEventWriterTests
{
    private readonly Mock<ISystemEventStore> _store = new();
    private readonly FakeTimeProvider _time = new();
    private readonly List<string> _stored = [];

    private SystemEventWriter Create() => new(_store.Object, _time, NullLogger<SystemEventWriter>.Instance);
    private static SystemEventRecord Event(string message) => new() { Level = "info", Message = message };

    [Fact]
    public async Task StoreFailure_IsRetried_WithoutLosingOrRepeatingEvents()
    {
        var calls = 0;
        _store.Setup(s => s.AppendAsync(It.IsAny<IReadOnlyList<SystemEventRecord>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<SystemEventRecord> e, CancellationToken _) =>
            {
                if (Interlocked.Increment(ref calls) == 1) throw new IOException("db down");
                lock (_stored) _stored.AddRange(e.Select(x => x.Message));
                return Task.CompletedTask;
            });
        using var writer = Create();
        await writer.StartAsync(default);
        writer.Enqueue(Event("1"));
        for (var i = 0; Volatile.Read(ref calls) == 0 && i < 200; i++) await Task.Delay(10);
        writer.Enqueue(Event("2"));
        for (var i = 0; i < 200; i++)
        {
            lock (_stored) if (_stored.Count == 2) break;
            _time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10);
        }
        await writer.StopAsync(default);
        Assert.Equal(["1", "2"], _stored);
    }

    [Fact]
    public async Task Stop_StoresWhatIsQueued()
    {
        var gate = new TaskCompletionSource();
        _store.Setup(s => s.AppendAsync(It.IsAny<IReadOnlyList<SystemEventRecord>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<SystemEventRecord> e, CancellationToken _) => { _stored.AddRange(e.Select(x => x.Message)); return Task.CompletedTask; });
        using var writer = Create();
        for (var i = 0; i < 250; i++) writer.Enqueue(Event($"{i}"));
        await writer.StartAsync(default);
        await writer.StopAsync(default);
        Assert.Equal(250, _stored.Count);
    }
}

public class JobFeaturesApiTests : IClassFixture<ConsoleApiFactory>
{
    private readonly ConsoleApiFactory _factory;
    private readonly HttpClient _client;

    public JobFeaturesApiTests(ConsoleApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _client.DefaultRequestHeaders.Add("X-Api-Key", ConsoleApiFactory.ApiKey);
    }

    private async Task<HttpStatusCode> PostAsync(string path, object? body = null) => (await _client.PostAsJsonAsync(path, body)).StatusCode;

    [Fact]
    public async Task Job_WithTimeoutAndDependency_CanBeCancelled()
    {
        string a = $"A_{Guid.NewGuid():N}", b = $"B_{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, await PostAsync("/api/jobs", new { jobId = a, jobType = "noop" }));
        Assert.Equal(HttpStatusCode.Created, await PostAsync("/api/jobs", new { jobId = b, jobType = "noop", timeoutSeconds = 12, dependsOn = new[] { a } }));
        var job = await _client.GetFromJsonAsync<JsonElement>($"/api/jobs/{b}");
        Assert.Equal((12, a), (job.GetProperty("timeoutSeconds").GetInt32(), job.GetProperty("waitingFor")[0].GetString()));
        Assert.Equal(JsonValueKind.Array, job.GetProperty("executions").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent, await PostAsync($"/api/jobs/{b}/cancel"));
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync($"/api/jobs/{b}/cancel"));
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync("/api/jobs/NOPE/cancel"));
    }

    [Fact]
    public async Task Job_WithBadTimeoutOrDependency_IsRejected()
    {
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("/api/jobs", new { jobType = "noop", timeoutSeconds = 0 }));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("/api/jobs", new { jobType = "noop", dependsOn = new[] { "NO_SUCH_JOB" } }));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("/api/jobs", new { jobType = "noop", dependsOn = Enumerable.Repeat("X", 21) }));
    }

    [Fact]
    public async Task Schedule_CanBeSavedRunAndDeleted()
    {
        var id = $"s-{Guid.NewGuid():N}";
        var body = new { cron = "0 2 * * *", timeZone = "Asia/Taipei", jobType = "report", timeoutSeconds = 30 };
        var saved = await (await _client.PutAsJsonAsync($"/api/schedules/{id}", body)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((18, DateTimeKind.Utc), (saved.GetProperty("nextRunUtc").GetDateTime().Hour, saved.GetProperty("nextRunUtc").GetDateTime().Kind));

        var run = await _client.PostAsync($"/api/schedules/{id}/run", null);
        Assert.Equal(HttpStatusCode.Created, run.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync(run.Headers.Location)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/schedules/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync($"/api/schedules/{id}/run"));
    }

    [Theory]
    [InlineData("ok", "61 * * * *", "UTC", "noop")]
    [InlineData("ok", "0 0 30 2 *", "UTC", "noop")]  // February 30
    [InlineData("ok", "0 0 * * *", "Mars/Base", "noop")]
    [InlineData("ok", "0 0 * * *", "UTC", "")]
    [InlineData("bad id", "0 0 * * *", "UTC", "noop")]
    public async Task Schedule_WithInvalidInput_IsRejected(string id, string cron, string zone, string type) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PutAsJsonAsync($"/api/schedules/{Uri.EscapeDataString(id)}", new { cron, timeZone = zone, jobType = type })).StatusCode);

    [Fact]
    public async Task Events_CanBeReadLater()
    {
        var id = $"EV_{Guid.NewGuid():N}";
        await PostAsync("/api/jobs", new { jobId = id, jobType = "noop" });
        for (var i = 0; i < 200; i++)
        {
            var events = await _client.GetFromJsonAsync<JsonElement>("/api/events");
            if (events.EnumerateArray().Any(e => e.GetProperty("message").GetString()!.Contains(id))) return;
            await Task.Delay(50); // the rate limit is 300 a minute
        }
        Assert.Fail("The event was not stored");
    }
}

public sealed class BehindProxyFactory : ConsoleApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        [new("Security:RateLimitPerMinute", "1"), new("Console:TrustedProxies:0", "10.0.0.0/24")];
}

public class TrustedProxyTests(BehindProxyFactory factory) : IClassFixture<BehindProxyFactory>
{
    private async Task<int> GetAsync(string connection, string forwardedFor) => (await factory.Server.SendAsync(ctx =>
    {
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(connection);
        ctx.Request.Path = "/api/auth/check";
        ctx.Request.Headers["X-Forwarded-For"] = forwardedFor;
        ctx.Request.Headers["X-Api-Key"] = ConsoleApiFactory.ApiKey;
    })).Response.StatusCode;

    [Fact]
    public async Task ForwardedAddress_CountsOnlyWhenItComesFromTheProxy()
    {
        Assert.Equal(204, await GetAsync("10.0.0.7", "192.0.2.1"));
        Assert.Equal(204, await GetAsync("10.0.0.8", "192.0.2.2")); // another client, so another limit
        Assert.Equal(429, await GetAsync("10.0.0.7", "192.0.2.1"));

        Assert.Equal(204, await GetAsync("203.0.113.9", "192.0.2.3"));
        Assert.Equal(429, await GetAsync("203.0.113.9", "192.0.2.4")); // cannot escape its limit by making up addresses
    }
}
