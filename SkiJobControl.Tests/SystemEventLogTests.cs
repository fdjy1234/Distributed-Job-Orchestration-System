using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SkiJobControl.Console.Services;
using SkiJobControl.Protos;

namespace SkiJobControl.Tests;

/// <summary>Captures what the Console would push to the Web UI's "系統事件 Log" panel.</summary>
public sealed class RecordingSystemEventLog : ISystemEventLog
{
    public ConcurrentQueue<(SystemEventLevel Level, string Message)> Events { get; } = new();

    public Task WriteAsync(SystemEventLevel level, string message, CancellationToken ct = default)
    {
        Events.Enqueue((level, message));
        return Task.CompletedTask;
    }

    public bool Has(SystemEventLevel level, string fragment) =>
        Events.Any(e => e.Level == level && e.Message.Contains(fragment, StringComparison.Ordinal));
}

public sealed class EventLogConsoleFactory : ConsoleApiFactory
{
    public RecordingSystemEventLog Events { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddSingleton<ISystemEventLog>(Events));
    }
}

public class SystemEventLogTests : IClassFixture<EventLogConsoleFactory>
{
    private readonly EventLogConsoleFactory _factory;

    public SystemEventLogTests(EventLogConsoleFactory factory) => _factory = factory;

    [Fact]
    public async Task Session_LogsConnect_WorkerChangesOnce_AndDisconnect()
    {
        using var channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });
        var grpc = new JobControlService.JobControlServiceClient(channel);
        using var call = grpc.OpenSession(new Metadata { { "x-api-key", ConsoleApiFactory.ApiKey } });

        static NodeStatus Status(string workerStatus, string jobId)
        {
            var s = new NodeStatus { NodeId = "evt-node", PoolSize = 1 };
            s.Workers.Add(new WorkerInfo { ProcessId = 4242, Status = workerStatus, JobId = jobId });
            return s;
        }

        await call.RequestStream.WriteAsync(Status("Idle", ""));
        await call.RequestStream.WriteAsync(Status("Idle", ""));        // unchanged: must not be logged again
        await call.RequestStream.WriteAsync(Status("Running", "JOB_9"));

        await WaitUntil(() => _factory.Events.Has(SystemEventLevel.Info, "Worker 4242 => Running (Job: JOB_9)"));
        Assert.True(_factory.Events.Has(SystemEventLevel.Info, "Node connected: evt-node"));
        Assert.Single(_factory.Events.Events, e => e.Message.Contains("Worker 4242 => Idle", StringComparison.Ordinal));

        await call.RequestStream.CompleteAsync();
        await WaitUntil(() => _factory.Events.Has(SystemEventLevel.Warn, "Node disconnected: evt-node"));
    }

    [Fact]
    public async Task MockJobs_AndCommands_AreLogged()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", ConsoleApiFactory.ApiKey);

        var mock = await client.PostAsJsonAsync("/api/jobs/mock", new { count = 2, prefix = "EVT" });
        Assert.Equal(HttpStatusCode.OK, mock.StatusCode);
        Assert.True(_factory.Events.Has(SystemEventLevel.Info, "Mock jobs queued: 2 (prefix=EVT"));

        var pause = await client.PostAsync("/api/control/nodes/offline-node/pause", null);
        Assert.Equal(HttpStatusCode.NotFound, pause.StatusCode);
        Assert.True(_factory.Events.Has(SystemEventLevel.Warn, "node offline-node not connected"));
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met in time.");
            await Task.Delay(25);
        }
    }
}
