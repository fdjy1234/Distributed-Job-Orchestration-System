using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SkiJobControl.Console.Services;
using SkiJobControl.Host.Grpc;
using SkiJobControl.Protos;

namespace SkiJobControl.Tests;

/// <summary>Edits the configuration file of a running Console.</summary>
public sealed class ApiKeyReloadTests : IDisposable
{
    private const string Viewer = "viewer-key-0123456789", Operator = "operator-key-0123456789", Host = "host-key-0123456789", New = "new-key-0123456789";

    private sealed class Factory(string file, int httpPort = 5249) : ConsoleApiFactory
    {
        protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings => 
            [new("Security:ApiKey", ""), new("Security:AllowAnonymous", "true"), new("Security:RateLimitPerMinute", "0"),
             new("Console:HttpPort", httpPort.ToString()), new("Console:GrpcPort", (httpPort == 5249 ? 5250 : HostMetricsEndpointTests.FreePort()).ToString())]; // the keys are in the file

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, c) => c.AddJsonFile(file, optional: false, reloadOnChange: true));
        }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("key_reload_").FullName;
    private readonly Factory _factory;

    public ApiKeyReloadTests()
    {
        _factory = new Factory(Path.Combine(_dir, "keys.json"));
        Write(("screen", Viewer, "Viewer"), ("alice", Operator, "Operator"), ("hosts", Host, "Host"));
    }

    private void Write(params (string Name, string Key, string Role)[] keys) =>
        WriteRaw(JsonSerializer.Serialize(new { Security = new { Keys = keys.Select(k => new { k.Name, k.Key, k.Role }) } }));

    private void WriteRaw(string json) => File.WriteAllText(Path.Combine(_dir, "keys.json"), json);

    private async Task<HttpStatusCode> Get(string key, string path = "/api/jobs/stats")
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", key);
        return (await client.GetAsync(path)).StatusCode;
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("not within 10 seconds");
    }

    private async Task<string> Events()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", Operator);
        return await client.GetStringAsync("/api/events?take=50");
    }

    private AsyncDuplexStreamingCall<NodeStatus, ControlCommand> OpenHost(string key)
    {
        var channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });
        return new JobControlService.JobControlServiceClient(channel.Intercept(new ApiKeyInterceptor(() => key))).OpenSession();
    }

    private bool Connected(string nodeId) => _factory.Services.GetRequiredService<NodeSessionManager>().GetActiveNodes().Contains(nodeId);

    private static async Task<WebSocket> OpenBrowser(int port, string key)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://localhost:{port}/hubs/node?access_token={key}"), CancellationToken.None);
        return socket;
    }

    /// <summary>Reads until the connection ends.</summary>
    private static async Task Ended(WebSocket socket)
    {
        var buffer = new byte[1024];
        try
        {
            while ((await socket.ReceiveAsync(buffer, CancellationToken.None)).MessageType != WebSocketMessageType.Close) { }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException) { /* cut off */ }
    }

    [Fact]
    public async Task AddedKeyWorks_RemovedKeyDoesNot_AndTheOthersAreUntouched()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(New));
        Assert.Equal(HttpStatusCode.OK, await Get(Viewer));

        Write(("alice", Operator, "Operator"), ("bob", New, "Viewer"));

        await Until(async () => await Get(New) == HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(Viewer));
        Assert.Equal(HttpStatusCode.OK, await Get(Operator));
        Assert.Contains("API keys changed: added bob; removed screen, hosts", await Events());
    }

    [Theory]
    [InlineData("""{ "Security": { "Keys": [""")] // not JSON, e.g. saved half-way
    [InlineData("""{ "Security": { "Keys": [ { "Name": "bob", "Key": "new-key-0123456789", "Role": "Operater" } ] } }""")]
    [InlineData("""{ "Security": { "Keys": [ { "Name": "bob", "Key": "short", "Role": "Viewer" } ] } }""")]
    [InlineData("""{ "Security": { "RateLimitPerMinute": "many", "Keys": [ { "Name": "bob", "Key": "new-key-0123456789", "Role": "Viewer" } ] } }""")]
    [InlineData("""{ "Security": { "AllowAnonymous": true } }""")] // must never open the Console to everybody
    public async Task MistakesInTheFile_AreReported_AndTheKeysInUseStay(string json)
    {
        Assert.Equal(HttpStatusCode.OK, await Get(Viewer));

        WriteRaw(json);

        await Until(async () => (await Events()).Contains("API keys were not changed"));
        Assert.DoesNotContain("new-key", await Events());
        Assert.Equal(HttpStatusCode.OK, await Get(Viewer));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(New));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(""));

        Write(("alice", Operator, "Operator"), ("bob", New, "Viewer")); // corrected
        await Until(async () => await Get(New) == HttpStatusCode.OK);
    }

    [Fact]
    public async Task RemovedKey_EndsTheBrowserConnectionsThatUseIt_AndNoOthers()
    {
        // The in-memory test server does not close a WebSocket whose request is aborted, so this takes the real one.
        var port = HostMetricsEndpointTests.FreePort();
        using var factory = new Factory(Path.Combine(_dir, "keys.json"), port);
        factory.UseKestrel();
        factory.StartServer();
        using var viewer = await OpenBrowser(port, Viewer);
        using var alice = await OpenBrowser(port, Operator);
        var (viewerEnded, aliceEnded) = (Ended(viewer), Ended(alice));

        Write(("alice", Operator, "Operator"));

        await viewerEnded.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        Assert.False(aliceEnded.IsCompleted);
    }

    [Fact]
    public async Task RemovedKey_DisconnectsTheHost()
    {
        using var host = OpenHost(Host);
        await host.RequestStream.WriteAsync(new NodeStatus { NodeId = "node-removed" });
        await Until(() => Task.FromResult(Connected("node-removed")));

        Write(("alice", Operator, "Operator"), ("new-hosts", New, "Host"));

        await Assert.ThrowsAsync<RpcException>(() => host.ResponseStream.MoveNext(CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => Task.FromResult(!Connected("node-removed")));
    }

    [Fact]
    public async Task KeyWithAnotherRole_EndsItsConnections()
    {
        using var host = OpenHost(Host);
        await host.RequestStream.WriteAsync(new NodeStatus { NodeId = "node-role" });
        await Until(() => Task.FromResult(Connected("node-role")));

        Write(("alice", Operator, "Operator"), ("hosts", Host, "Viewer"));

        await Until(() => Task.FromResult(!Connected("node-role")));
    }

    [Fact]
    public async Task Host_SendsTheKeyItHasNow()
    {
        string key = "old-key-0123456789";
        // same client: the Host keeps one for as long as it runs
        var channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });
        var client = new JobControlService.JobControlServiceClient(channel.Intercept(new ApiKeyInterceptor(() => key)));
        using (var refused = client.OpenSession())
            await Assert.ThrowsAsync<RpcException>(() => refused.ResponseStream.MoveNext(CancellationToken.None));
        key = Host;
        using var call = client.OpenSession();
        await call.RequestStream.WriteAsync(new NodeStatus { NodeId = "node-live" });
        await Until(() => Task.FromResult(Connected("node-live")));
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* still watched on Windows */ }
    }
}
