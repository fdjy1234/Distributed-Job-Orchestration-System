using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SkiJobControl.Console.Services;
using SkiJobControl.Protos;

namespace SkiJobControl.Tests;

public class ConsoleApiFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-secret-key-0123456789";
    public string JobsFile { get; } = Path.Combine(Path.GetTempPath(), $"console_jobs_{Guid.NewGuid():N}.json");

    protected virtual IEnumerable<KeyValuePair<string, string?>> ExtraSettings => [];

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        var settings = new Dictionary<string, string?>
        {
            ["Security:ApiKey"] = ApiKey,
            ["Repository:Provider"] = "File",
            ["Repository:JobsFilePath"] = JobsFile,
            ["Console:StaleNodeTimeoutSeconds"] = "3600",
            ["Console:CommandTimeoutSeconds"] = "1"
        };
        foreach (var (key, value) in ExtraSettings) settings[key] = value;
        builder.UseConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileNameWithoutExtension(JobsFile) + "*")) File.Delete(file);
    }
}

public class ConsoleApiTests : IClassFixture<ConsoleApiFactory>
{
    private readonly ConsoleApiFactory _factory;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public ConsoleApiTests(ConsoleApiFactory factory) => _factory = factory;

    private HttpClient Client(string? apiKey = ConsoleApiFactory.ApiKey)
    {
        var client = _factory.CreateClient();
        if (apiKey is not null) client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    /// <summary>The SignalR JavaScript client sends the key this way when it opens the connection.</summary>
    [Theory]
    [InlineData(ConsoleApiFactory.ApiKey, HttpStatusCode.OK)]
    [InlineData("wrong", HttpStatusCode.Unauthorized)]
    public async Task SignalR_Negotiate_AcceptsTheKeyAsBearerToken(string key, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hubs/node/negotiate?negotiateVersion=1");
        request.Headers.Authorization = new("Bearer", key);
        Assert.Equal(expected, (await Client(apiKey: null).SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Health_IsAnonymous()
    {
        var response = await Client(apiKey: null).GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("wrong", HttpStatusCode.Unauthorized)]
    [InlineData(ConsoleApiFactory.ApiKey, HttpStatusCode.NoContent)]
    public async Task AuthCheck_RequiresValidApiKey(string? key, HttpStatusCode expected)
    {
        var response = await Client(key).GetAsync("/api/auth/check");
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Jobs_EnqueueThenListAndStats()
    {
        var client = Client();
        var id = $"IT_{Guid.NewGuid():N}";

        var create = await client.PostAsJsonAsync("/api/jobs", new { jobId = id, jobType = "noop", priority = 7 });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var duplicate = await client.PostAsJsonAsync("/api/jobs", new { jobId = id, jobType = "noop" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{id}", Json);
        Assert.Equal("Pending", job.GetProperty("status").GetString());
        Assert.Equal(7, job.GetProperty("priority").GetInt32());

        var stats = await client.GetFromJsonAsync<JsonElement>("/api/jobs/stats", Json);
        Assert.True(stats.GetProperty("pending").GetInt32() >= 1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Jobs_Enqueue_RejectsBlankJobType(string? jobType)
    {
        var response = await Client().PostAsJsonAsync("/api/jobs", new { jobType });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(problem.GetProperty("errors").TryGetProperty("JobType", out _));
    }

    [Fact]
    public async Task Jobs_Mock_EnqueuesBatchOfPendingJobs()
    {
        var client = Client();
        var prefix = "M" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var response = await client.PostAsJsonAsync("/api/jobs/mock", new { count = 3, prefix });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(3, result.GetProperty("queued").GetInt32());
        Assert.Equal("simulation", result.GetProperty("jobType").GetString());
        var ids = result.GetProperty("jobIds").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(3, ids.Count);
        Assert.All(ids, id => Assert.StartsWith(prefix + "_", id));

        var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{ids[0]}", Json);
        Assert.Equal("Pending", job.GetProperty("status").GetString());
        Assert.Equal("simulation", job.GetProperty("jobType").GetString());
    }

    [Theory]
    [InlineData(0, "SIM")]
    [InlineData(201, "SIM")]
    [InlineData(5, "bad prefix!")]
    public async Task Jobs_Mock_RejectsInvalidRequests(int count, string prefix)
    {
        var response = await Client().PostAsJsonAsync("/api/jobs/mock", new { count, prefix });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Jobs_Mock_RequiresApiKey()
    {
        var response = await Client(apiKey: null).PostAsJsonAsync("/api/jobs/mock", new { count = 1 });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Control_UnknownNode_Returns404()
    {
        var response = await Client().PostAsync("/api/control/nodes/no-such-node/pause", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Grpc_OpenSession_RegistersNode_AndDeliversRestCommands()
    {
        var handler = _factory.Server.CreateHandler();
        using var channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = handler });
        var grpc = new JobControlService.JobControlServiceClient(channel);
        var headers = new Metadata { { "x-api-key", ConsoleApiFactory.ApiKey } };

        using var call = grpc.OpenSession(headers);
        await call.RequestStream.WriteAsync(new NodeStatus { NodeId = "it-node", HostName = "test", PoolSize = 2 });

        var sessions = _factory.Services.GetRequiredService<NodeSessionManager>();
        await WaitUntil(() => sessions.GetActiveNodes().Contains("it-node"));

        var nodes = await Client().GetFromJsonAsync<JsonElement>("/api/control/nodes", Json);
        Assert.Contains(nodes.EnumerateArray(), n => n.GetProperty("nodeId").GetString() == "it-node");

        var scale = Client().PostAsJsonAsync("/api/control/nodes/it-node/scale", new { poolSize = 4 });

        Assert.True(await call.ResponseStream.MoveNext(new CancellationTokenSource(5000).Token));
        var command = call.ResponseStream.Current;
        Assert.Equal(ControlCommand.PayloadOneofCase.ScalePool, command.PayloadCase);
        Assert.Equal(4, command.ScalePool.PoolSize);

        var reply = new NodeStatus { NodeId = "it-node", PoolSize = 4 };
        reply.CommandResults.Add(new CommandResult { CommandId = command.CommandId, Applied = true });
        await call.RequestStream.WriteAsync(reply);
        Assert.Equal(HttpStatusCode.OK, (await scale).StatusCode);

        await call.RequestStream.CompleteAsync();
        await WaitUntil(() => !sessions.GetActiveNodes().Contains("it-node"));
    }

    [Fact]
    public async Task Grpc_OpenSession_WithoutApiKey_IsUnauthenticated()
    {
        using var channel = GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });
        var grpc = new JobControlService.JobControlServiceClient(channel);

        using var call = grpc.OpenSession();
        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            await call.RequestStream.WriteAsync(new NodeStatus { NodeId = "x" });
            await call.ResponseStream.MoveNext(CancellationToken.None);
        });
        Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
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
