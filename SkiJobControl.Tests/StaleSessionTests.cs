using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using SkiJobControl.Console.Services;
using SkiJobControl.Protos;

namespace SkiJobControl.Tests;

/// <summary>Records what the Console pushes to the Web UI's node grid.</summary>
public sealed class RecordingNodeStatusBroadcaster : INodeStatusBroadcaster
{
    public ConcurrentQueue<string> Events { get; } = new();

    public Task NodeStatusUpdatedAsync(NodeStatus status, CancellationToken ct = default)
    {
        Events.Enqueue("status:" + status.NodeId);
        return Task.CompletedTask;
    }

    public Task NodeDisconnectedAsync(string nodeId, CancellationToken ct = default)
    {
        Events.Enqueue("disconnected:" + nodeId);
        return Task.CompletedTask;
    }
}

public sealed class StaleSessionConsoleFactory : ConsoleApiFactory
{
    public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);
    public RecordingNodeStatusBroadcaster Broadcaster { get; } = new();
    public RecordingSystemEventLog Events { get; } = new();

    // The sweeper's own timer runs on real time (timeout / 3 = 20 s), far longer than the test; the test sweeps by hand.
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        [new("Console:StaleNodeTimeoutSeconds", "60")];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton<INodeStatusBroadcaster>(Broadcaster);
            services.AddSingleton<ISystemEventLog>(Events);
        });
    }
}

public class StaleSessionTests : IClassFixture<StaleSessionConsoleFactory>
{
    private readonly StaleSessionConsoleFactory _factory;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public StaleSessionTests(StaleSessionConsoleFactory factory) => _factory = factory;

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", ConsoleApiFactory.ApiKey);
        return client;
    }

    [Fact]
    public async Task SweptSession_IsClosed_SoAResumedHostCannotReappearAsAGhost()
    {
        const string node = "stale-node";
        var sessions = _factory.Services.GetRequiredService<NodeSessionManager>();
        var sweeper = _factory.Services.GetServices<IHostedService>().OfType<StaleSessionSweeper>().Single();

        using var channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });
        var grpc = new JobControlService.JobControlServiceClient(channel);
        using var call = grpc.OpenSession(new Metadata { { "x-api-key", ConsoleApiFactory.ApiKey } });

        await call.RequestStream.WriteAsync(new NodeStatus { NodeId = node, PoolSize = 1 });
        await WaitUntil(() => sessions.GetActiveNodes().Contains(node));

        // The Host freezes (SIGSTOP): no status for longer than the timeout, and the sweeper removes it.
        _factory.Time.Advance(TimeSpan.FromSeconds(61));
        await sweeper.SweepOnceAsync(CancellationToken.None);
        Assert.DoesNotContain(node, sessions.GetActiveNodes());
        Assert.Contains("disconnected:" + node, _factory.Broadcaster.Events);

        // The Console must close the stream it declared dead, so the Host's reconnect logic takes over.
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(new CancellationTokenSource(5000).Token));
        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
        Assert.True(_factory.Events.Has(SystemEventLevel.Warn, $"removed: {node}"));

        // The Host resumes (SIGCONT) and writes on the same stream: it must not come back as a ghost.
        var statusesBefore = _factory.Broadcaster.Events.Count(e => e == "status:" + node);
        try { await call.RequestStream.WriteAsync(new NodeStatus { NodeId = node, PoolSize = 1 }); }
        catch (Exception e) when (e is RpcException or InvalidOperationException) { /* the call is already over */ }
        await Task.Delay(200);

        Assert.Equal(statusesBefore, _factory.Broadcaster.Events.Count(e => e == "status:" + node));
        Assert.DoesNotContain(node, sessions.GetActiveNodes());
        var nodes = await Client().GetFromJsonAsync<JsonElement>("/api/control/nodes", Json);
        Assert.DoesNotContain(nodes.EnumerateArray(), n => n.GetProperty("nodeId").GetString() == node);
        Assert.Equal(HttpStatusCode.NotFound, (await Client().PostAsync($"/api/control/nodes/{node}/pause", null)).StatusCode);
        Assert.False(await sessions.SendCommandAsync(node, new ControlCommand()));
        // The sweeper reports the node once; the closed call adds no disconnect event or broadcast of its own.
        Assert.Single(_factory.Events.Events, e => e.Level == SystemEventLevel.Warn && e.Message.EndsWith(node, StringComparison.Ordinal));
        Assert.Single(_factory.Broadcaster.Events, e => e == "disconnected:" + node);

        // A fresh session (what ConsoleSessionClient does after its backoff) registers normally and takes commands.
        using var call2 = grpc.OpenSession(new Metadata { { "x-api-key", ConsoleApiFactory.ApiKey } });
        await call2.RequestStream.WriteAsync(new NodeStatus { NodeId = node, PoolSize = 1 });
        await WaitUntil(() => sessions.GetActiveNodes().Contains(node));
        var pause = Client().PostAsync($"/api/control/nodes/{node}/pause", null);
        Assert.True(await call2.ResponseStream.MoveNext(new CancellationTokenSource(5000).Token));
        Assert.Equal(ControlCommand.PayloadOneofCase.PauseNode, call2.ResponseStream.Current.PayloadCase);
        var reply = new NodeStatus { NodeId = node, PoolSize = 1 };
        reply.CommandResults.Add(new CommandResult { CommandId = call2.ResponseStream.Current.CommandId, Applied = true });
        await call2.RequestStream.WriteAsync(reply);
        Assert.Equal(HttpStatusCode.OK, (await pause.WaitAsync(TimeSpan.FromSeconds(10))).StatusCode);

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
