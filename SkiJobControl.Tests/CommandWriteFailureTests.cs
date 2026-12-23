using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiJobControl.Console.Services;
using SkiJobControl.Console.Telemetry;
using SkiJobControl.Protos;

namespace SkiJobControl.Tests;

/// <summary>A response stream whose writes start failing once <see cref="Broken"/> is set, as a dead transport would.</summary>
public sealed class BreakableStreamWriter(IServerStreamWriter<ControlCommand> inner) : IServerStreamWriter<ControlCommand>
{
    public volatile bool Broken;

    public WriteOptions? WriteOptions
    {
        get => inner.WriteOptions;
        set => inner.WriteOptions = value;
    }

    public Task WriteAsync(ControlCommand message) => WriteAsync(message, CancellationToken.None);

    public Task WriteAsync(ControlCommand message, CancellationToken cancellationToken) =>
        Broken ? throw new IOException("Simulated broken response stream.") : inner.WriteAsync(message, cancellationToken);
}

/// <summary>The real service, with each call's response stream wrapped so a test can break it.</summary>
public sealed class FaultInjectingJobControlService(
    WriteFailureConsoleFactory factory,
    INodeStatusBroadcaster broadcaster,
    ISystemEventLog events,
    WorkerStateTracker workerStates,
    NodeSessionManager sessionManager,
    ConsoleMetrics metrics,
    ILogger<JobControlServiceImplementation> logger)
    : JobControlServiceImplementation(broadcaster, events, workerStates, sessionManager, metrics, logger)
{
    public override Task OpenSession(IAsyncStreamReader<NodeStatus> requestStream, IServerStreamWriter<ControlCommand> responseStream, ServerCallContext context)
    {
        var writer = new BreakableStreamWriter(responseStream);
        factory.Writers.Enqueue(writer);
        return base.OpenSession(requestStream, writer, context);
    }
}

public sealed class WriteFailureConsoleFactory : ConsoleApiFactory
{
    public RecordingNodeStatusBroadcaster Broadcaster { get; } = new();
    public RecordingSystemEventLog Events { get; } = new();
    /// <summary>Response streams of every call, oldest first.</summary>
    public ConcurrentQueue<BreakableStreamWriter> Writers { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(this);
            services.AddSingleton<INodeStatusBroadcaster>(Broadcaster);
            services.AddSingleton<ISystemEventLog>(Events);
            // gRPC resolves the service from DI before constructing it itself.
            services.AddScoped<JobControlServiceImplementation, FaultInjectingJobControlService>();
        });
    }
}

public class CommandWriteFailureTests : IClassFixture<WriteFailureConsoleFactory>
{
    private readonly WriteFailureConsoleFactory _factory;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public CommandWriteFailureTests(WriteFailureConsoleFactory factory) => _factory = factory;

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", ConsoleApiFactory.ApiKey);
        return client;
    }

    [Fact]
    public async Task FailedCommandWrite_ClosesTheSession_TellsTheUi_AndTheHostReconnects()
    {
        const string node = "write-fail-node";
        var sessions = _factory.Services.GetRequiredService<NodeSessionManager>();

        using var channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });
        var grpc = new JobControlService.JobControlServiceClient(channel);
        using var call = grpc.OpenSession(new Metadata { { "x-api-key", ConsoleApiFactory.ApiKey } });

        await call.RequestStream.WriteAsync(new NodeStatus { NodeId = node, PoolSize = 1 });
        await WaitUntil(() => sessions.GetActiveNodes().Contains(node));
        await WaitUntil(() => _factory.Broadcaster.Events.Contains("status:" + node));

        // The response stream breaks while the request stream still delivers status.
        Assert.True(_factory.Writers.TryPeek(out var writer));
        writer.Broken = true;
        Assert.Equal(HttpStatusCode.NotFound, (await Client().PostAsync($"/api/control/nodes/{node}/pause", null)).StatusCode);

        // The Console ends the call, so the Host's reconnect logic takes over.
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(new CancellationTokenSource(5000).Token));
        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);

        // The UI and the event log are told once, in the same terms as the REST API.
        Assert.Single(_factory.Broadcaster.Events, e => e == "disconnected:" + node);
        Assert.Single(_factory.Events.Events, e => e.Level == SystemEventLevel.Warn && e.Message == $"Node disconnected (command write failed): {node}");
        Assert.DoesNotContain(_factory.Events.Events, e => e.Message == $"Node disconnected: {node}");

        // Status sent on the dead stream must not bring the node back in the UI.
        var statusesBefore = _factory.Broadcaster.Events.Count(e => e == "status:" + node);
        try { await call.RequestStream.WriteAsync(new NodeStatus { NodeId = node, PoolSize = 1 }); }
        catch (Exception e) when (e is RpcException or InvalidOperationException) { /* the call is already over */ }
        await Task.Delay(200);

        Assert.Equal(statusesBefore, _factory.Broadcaster.Events.Count(e => e == "status:" + node));
        Assert.Equal("disconnected:" + node, _factory.Broadcaster.Events.Last(e => e.EndsWith(":" + node)));
        Assert.DoesNotContain(node, sessions.GetActiveNodes());
        var nodes = await Client().GetFromJsonAsync<JsonElement>("/api/control/nodes", Json);
        Assert.DoesNotContain(nodes.EnumerateArray(), n => n.GetProperty("nodeId").GetString() == node);
        Assert.False(await sessions.SendCommandAsync(node, new ControlCommand()));

        // A fresh session (what ConsoleSessionClient does after its backoff) registers normally and takes commands.
        using var call2 = grpc.OpenSession(new Metadata { { "x-api-key", ConsoleApiFactory.ApiKey } });
        await call2.RequestStream.WriteAsync(new NodeStatus { NodeId = node, PoolSize = 1 });
        await WaitUntil(() => sessions.GetActiveNodes().Contains(node));
        await WaitUntil(() => _factory.Broadcaster.Events.Last(e => e.EndsWith(":" + node)) == "status:" + node);
        Assert.True(_factory.Events.Has(SystemEventLevel.Info, $"Node connected: {node}"));
        Assert.Equal(HttpStatusCode.Accepted, (await Client().PostAsync($"/api/control/nodes/{node}/pause", null)).StatusCode);
        Assert.True(await call2.ResponseStream.MoveNext(new CancellationTokenSource(5000).Token));
        Assert.Equal(ControlCommand.PayloadOneofCase.PauseNode, call2.ResponseStream.Current.PayloadCase);

        await call2.RequestStream.CompleteAsync();
        await WaitUntil(() => !sessions.GetActiveNodes().Contains(node));
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met");
            await Task.Delay(25);
        }
    }
}
