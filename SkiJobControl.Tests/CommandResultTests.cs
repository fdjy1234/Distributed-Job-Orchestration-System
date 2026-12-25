using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SkiJobControl.Console.Services;
using SkiJobControl.Host;
using SkiJobControl.Host.Grpc;
using SkiJobControl.Host.Options;
using SkiJobControl.Protos;

namespace SkiJobControl.Tests;

/// <summary>The REST answer to a command tells the operator what the Host did with it. The test plays the Host.</summary>
public sealed class CommandResultTests : IClassFixture<EventLogConsoleFactory>
{
    private readonly EventLogConsoleFactory _factory;

    public CommandResultTests(EventLogConsoleFactory factory) => _factory = factory;

    [Fact]
    public async Task AppliedCommand_Returns200()
    {
        await using var host = await FakeHost.ConnectAsync(_factory, "ack-applied");

        var post = Pause(host.NodeId);
        await host.ReplyAsync(await host.ReadCommandAsync(), applied: true);
        var response = await post;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Applied", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
        Assert.True(_factory.Events.Has(SystemEventLevel.Info, "Command PauseNode applied by ack-applied"));
    }

    [Fact]
    public async Task RejectedCommand_Returns409_WithTheHostsReason()
    {
        await using var host = await FakeHost.ConnectAsync(_factory, "ack-rejected");

        var post = Client().PostAsJsonAsync("/api/control/terminate", new { nodeId = host.NodeId, processId = 99999 });
        await host.ReplyAsync(await host.ReadCommandAsync(), applied: false, "worker 99999 not found");
        var response = await post;

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("worker 99999 not found", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        Assert.True(_factory.Events.Has(SystemEventLevel.Warn, "Command TerminateWorker rejected by ack-rejected: worker 99999 not found"));
    }

    [Fact]
    public async Task CommandWithoutReply_Returns202_AndALateReplyIsLogged()
    {
        await using var host = await FakeHost.ConnectAsync(_factory, "ack-late");

        var response = await Pause(host.NodeId); // waits for Console:CommandTimeoutSeconds
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Unconfirmed", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
        Assert.True(_factory.Events.Has(SystemEventLevel.Warn, "Command PauseNode sent to ack-late, but not confirmed"));

        var command = await host.ReadCommandAsync();
        await host.ReplyAsync(command, applied: true);
        await FakeHost.WaitUntil(() => _factory.Events.Has(SystemEventLevel.Info, $"Late reply from ack-late: command {command.CommandId} applied"));
    }

    [Fact]
    public async Task ReplyFromAnotherNode_DoesNotConfirmTheCommand()
    {
        await using var target = await FakeHost.ConnectAsync(_factory, "ack-target");
        await using var other = await FakeHost.ConnectAsync(_factory, "ack-other");

        var post = Pause(target.NodeId);
        await other.ReplyAsync(await target.ReadCommandAsync(), applied: true);

        Assert.Equal(HttpStatusCode.Accepted, (await post).StatusCode);
    }

    /// <summary>The Host's own client on the other end. Its status interval is long, so an answer proves results are sent at once.</summary>
    [Fact]
    public async Task RealHostClient_ReportsAppliedAndRejectedCommands()
    {
        var pool = new Mock<IWorkerPool>();
        pool.Setup(p => p.GetPoolSnapshot()).Returns([]);
        pool.Setup(p => p.Scale(7)).Throws(new InvalidOperationException("boom"));
        var state = new NodeControlState();
        var options = Microsoft.Extensions.Options.Options.Create(new SkiHostOptions { NodeId = "ack-real", ApiKey = ConsoleApiFactory.ApiKey, StatusIntervalMs = 60_000 });
        using var metrics = new HostMetrics(pool.Object);
        using var channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });
        var client = new JobControlService.JobControlServiceClient(channel.Intercept(new ApiKeyInterceptor(() => ConsoleApiFactory.ApiKey)));
        var session = new ConsoleSessionClient(client, pool.Object, state, new NodeIdentity(options), options, metrics, NullLogger<ConsoleSessionClient>.Instance);
        using var stop = new CancellationTokenSource();
        var run = session.RunAsync(stop.Token);
        var sessions = _factory.Services.GetRequiredService<NodeSessionManager>();
        await FakeHost.WaitUntil(() => sessions.GetActiveNodes().Contains("ack-real"));

        Assert.Equal(HttpStatusCode.OK, (await Pause("ack-real")).StatusCode);
        Assert.True(state.Paused);
        Assert.True(sessions.TryGetNode("ack-real", out var node) && node.LastStatus!.Paused); // the answer brings the new status along

        await AssertRejected(Client().PostAsJsonAsync("/api/control/terminate", new { nodeId = "ack-real", processId = 4242, jobId = "J1" }), "Worker 4242 not found or no longer running job J1.");
        await AssertRejected(Client().PostAsJsonAsync("/api/control/nodes/ack-real/scale", new { poolSize = 7 }), "Command failed: boom");

        state.Stop();
        await AssertRejected(Client().PostAsync("/api/control/nodes/ack-real/resume", null), "The Host is stopping.");
        Assert.True(state.Draining);

        stop.Cancel();
        await run;
    }

    private static async Task AssertRejected(Task<HttpResponseMessage> request, string reason)
    {
        var response = await request;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(reason, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
    }

    private Task<HttpResponseMessage> Pause(string nodeId) => Client().PostAsync($"/api/control/nodes/{nodeId}/pause", null);

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", ConsoleApiFactory.ApiKey);
        return client;
    }
}

/// <summary>A Host's side of the gRPC session, driven by the test.</summary>
public sealed class FakeHost : IAsyncDisposable
{
    private readonly GrpcChannel _channel;
    private readonly AsyncDuplexStreamingCall<NodeStatus, ControlCommand> _call;

    public string NodeId { get; }

    private FakeHost(ConsoleApiFactory factory, string nodeId)
    {
        NodeId = nodeId;
        _channel = GrpcChannel.ForAddress(factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = factory.Server.CreateHandler() });
        _call = new JobControlService.JobControlServiceClient(_channel).OpenSession(new Metadata { { "x-api-key", ConsoleApiFactory.ApiKey } });
    }

    public static async Task<FakeHost> ConnectAsync(ConsoleApiFactory factory, string nodeId)
    {
        var host = new FakeHost(factory, nodeId);
        await host._call.RequestStream.WriteAsync(new NodeStatus { NodeId = nodeId, PoolSize = 1 });
        var sessions = factory.Services.GetRequiredService<NodeSessionManager>();
        await WaitUntil(() => sessions.GetActiveNodes().Contains(nodeId));
        return host;
    }

    public async Task<ControlCommand> ReadCommandAsync()
    {
        using var timeout = new CancellationTokenSource(5000);
        Assert.True(await _call.ResponseStream.MoveNext(timeout.Token));
        return _call.ResponseStream.Current;
    }

    public Task ReplyAsync(ControlCommand command, bool applied, string message = "")
    {
        var status = new NodeStatus { NodeId = NodeId, PoolSize = 1 };
        status.CommandResults.Add(new CommandResult { CommandId = command.CommandId, Applied = applied, Message = message });
        return _call.RequestStream.WriteAsync(status);
    }

    public static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met");
            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _call.RequestStream.CompleteAsync();
        _call.Dispose();
        _channel.Dispose();
    }
}
