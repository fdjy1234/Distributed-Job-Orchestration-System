using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SkiJobControl.Console.Telemetry;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Host;
using SkiJobControl.Host.Options;
using SkiJobControl.Worker.Handlers;

namespace SkiJobControl.Tests;

public sealed class MonitoringConsoleFactory : ConsoleApiFactory
{
    public Mock<IJobRepository> Repo { get; } = new();

    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings => [new("Console:JobRetentionDays", "0")];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddSingleton(Repo.Object));
    }
}

/// <summary>Runs alone: the exporter collects by meter name, so it would also see the Consoles of tests running at the same time.</summary>
[CollectionDefinition(nameof(ConsoleQueueMetricsTests), DisableParallelization = true)]
public class ConsoleQueueMetricsCollection;

[Collection(nameof(ConsoleQueueMetricsTests))]
public class ConsoleQueueMetricsTests(MonitoringConsoleFactory factory) : IClassFixture<MonitoringConsoleFactory>
{
    [Fact]
    public async Task Metrics_ExposeTheSampledQueue_WithoutQueryingTheStore_AndDropItWhenTheStoreFails()
    {
        factory.Repo.Setup(r => r.GetQueueDepthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueDepth(Due: 7, Scheduled: 2, Processing: 3, OldestWait: TimeSpan.FromSeconds(90)));
        var client = factory.CreateClient();
        var sampler = factory.Services.GetServices<IHostedService>().OfType<QueueDepthSampler>().Single();
        await sampler.SampleOnceAsync(CancellationToken.None);
        // The sampler also takes a sample of its own at startup, on another thread.
        for (var i = 0; factory.Repo.Invocations.Count < 2 && i < 200; i++) await Task.Delay(25);
        factory.Repo.Invocations.Clear();

        var metrics = await client.GetStringAsync("/metrics");

        Assert.Equal("7", PrometheusText.Value(metrics, "skijob_queue_jobs", "state=\"due\""));
        Assert.Equal("2", PrometheusText.Value(metrics, "skijob_queue_jobs", "state=\"scheduled\""));
        Assert.Equal("3", PrometheusText.Value(metrics, "skijob_queue_jobs", "state=\"processing\""));
        Assert.Equal("90", PrometheusText.Value(metrics, "skijob_queue_oldest_wait_seconds"));
        Assert.Empty(factory.Repo.Invocations);

        // An old value would look like a healthy queue.
        factory.Repo.Setup(r => r.GetQueueDepthAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("db down"));
        await sampler.SampleOnceAsync(CancellationToken.None);
        await Task.Delay(500); // the exporter caches a response for 300 ms

        Assert.Null(PrometheusText.Value(await client.GetStringAsync("/metrics"), "skijob_queue_jobs", "state=\"due\""));
    }
}

public sealed class HostMetricsEndpointTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("host_metrics_").FullName;
    private HostProcess? _host;

    [Theory]
    [InlineData("localhost", "localhost")]
    [InlineData("localhost", "127.0.0.1")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("+", "127.0.0.1")] // every interface
    public async Task RealHost_ServesItsMetrics_IncludingJobDuration(string metricsHost, string requested)
    {
        var file = Path.Combine(_dir, "jobs.json");
        await new FileJobRepository(file, seedSampleJobs: false).EnqueueJobAsync(new Job { JobId = "J", JobType = "sync", Payload = "{}" });
        var port = FreePort();
        _host = new HostProcess(_dir, new Dictionary<string, string>
        {
            ["Host__NodeId"] = "metrics-node",
            ["Host__MinPoolSize"] = "1",
            ["Host__PollIntervalMs"] = "200",
            ["Host__ConsoleUrl"] = "http://127.0.0.1:9",
            ["Host__WorkerPath"] = "dotnet",
            ["Host__WorkerArguments"] = $"\"{Path.Combine(AppContext.BaseDirectory, "SkiJobControl.Worker.dll")}\"",
            ["Host__MetricsHost"] = metricsHost,
            ["Host__MetricsPort"] = port.ToString(),
            ["Repository__JobsFilePath"] = file,
            [SimulatedWorkHandler.DefaultDurationEnvVar] = "600"
        });

        using var http = new HttpClient();
        var metrics = "";
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (PrometheusText.Value(metrics, "skijob_job_duration_seconds_count", "result=\"success\"") is null)
        {
            Assert.False(_host.HasCrashed, _host.Log);
            Assert.True(DateTime.UtcNow < deadline, metrics + "\n" + _host.Log);
            await Task.Delay(400);
            try { metrics = await http.GetStringAsync($"http://{requested}:{port}/metrics"); }
            catch (HttpRequestException) { /* not listening yet */ }
        }

        Assert.Equal("1", PrometheusText.Value(metrics, "skijob_job_duration_seconds_count", "result=\"success\""));
        // Buckets fit jobs that take seconds: the 0.6 s job is told apart from 0.5 s and 1 s.
        Assert.Equal("0", PrometheusText.Value(metrics, "skijob_job_duration_seconds_bucket", "le=\"0.5\""));
        Assert.Equal("1", PrometheusText.Value(metrics, "skijob_jobs_dispatched_total"));
        Assert.Equal("1", PrometheusText.Value(metrics, "skijob_pool_size"));
        // Prometheus only sees the first failure as an increase if the counter was there before, at zero.
        Assert.Equal("0", PrometheusText.Value(metrics, "skijob_jobs_completed_total", "result=\"failed\""));
        Assert.Equal("0", PrometheusText.Value(metrics, "skijob_jobs_lost_total", "reason=\"ProcessExited\""));
        Assert.Equal("0", PrometheusText.Value(metrics, "skijob_jobs_lost_total", "reason=\"JobTimeout\""));
        Assert.Equal("0", PrometheusText.Value(metrics, "skijob_leases_reclaimed_total"));
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        _host?.Dispose();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a killed process may still be releasing its files on Windows */ }
    }
}

/// <summary>What a stopping Host counts last, e.g. the jobs it returned to the queue, is lost unless Prometheus comes by once more.</summary>
[Collection(nameof(ConsoleQueueMetricsTests))]
public sealed class MetricsServerTests : IAsyncDisposable
{
    private readonly HostMetrics _metrics = new(Mock.Of<IWorkerPool>(p => p.GetPoolSnapshot() == Array.Empty<WorkerSnapshot>()));
    private readonly HttpClient _http = new();
    private readonly string _url;
    private readonly SkiHostOptions _options;
    private readonly MetricsServer _server;

    public MetricsServerTests()
    {
        _options = new SkiHostOptions { MetricsPort = HostMetricsEndpointTests.FreePort(), MetricsFinalScrapeSeconds = 30 };
        _url = $"http://localhost:{_options.MetricsPort}/metrics";
        _server = new MetricsServer(Microsoft.Extensions.Options.Options.Create(_options), _metrics, NullLoggerFactory.Instance);
    }

    private void CountRelease() => _metrics.JobsCompleted.Add(1, new KeyValuePair<string, object?>("result", "released"));

    private Task StopAsync() => _server.StopAsync(CancellationToken.None);

    [Fact]
    public async Task Stop_WaitsUntilTheLastValuesAreScraped()
    {
        await _server.StartAsync(CancellationToken.None);
        await _http.GetStringAsync(_url);
        CountRelease();

        var stop = StopAsync();
        await Task.Delay(300);
        Assert.False(stop.IsCompleted);
        var metrics = await _http.GetStringAsync(_url);

        Assert.Equal("1", PrometheusText.Value(metrics, "skijob_jobs_completed_total", "result=\"released\""));
        await stop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Stop_DoesNotWait_WhenEverythingHasBeenScraped()
    {
        await _server.StartAsync(CancellationToken.None);
        CountRelease();
        await _http.GetStringAsync(_url);

        await StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Stop_DoesNotWait_WhenNobodyScrapes()
    {
        await _server.StartAsync(CancellationToken.None);
        CountRelease();

        await StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Stop_GivesUp_WhenNobodyComesBack()
    {
        _options.MetricsFinalScrapeSeconds = 1;
        await _server.StartAsync(CancellationToken.None);
        await _http.GetStringAsync(_url);
        CountRelease();

        await StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _http.Dispose();
        _metrics.Dispose();
    }
}

internal static class PrometheusText
{
    /// <summary>Value of the first sample of <paramref name="name"/> that has the label, or null.</summary>
    public static string? Value(string metrics, string name, string label = "")
    {
        var line = metrics.Split('\n').FirstOrDefault(l => Regex.IsMatch(l, $"^{name}[ {{]") && l.Contains(label, StringComparison.Ordinal));
        return line is null ? null : Regex.Match(line[(line.LastIndexOf('}') + 1)..].Replace(name, ""), @"\S+").Value;
    }
}
