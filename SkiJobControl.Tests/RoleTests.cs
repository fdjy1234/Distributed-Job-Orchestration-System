using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiJobControl.Core;
using SkiJobControl.Console.Auth;
using SkiJobControl.Console.Options;
using SkiJobControl.Console.Services;
using SkiJobControl.Protos;

namespace SkiJobControl.Tests;

/// <summary>Only per-role keys are configured; there is no shared Security:ApiKey.</summary>
public sealed class RolesConsoleApiFactory : ConsoleApiFactory
{
    public const string Viewer = "viewer-key-0123456789", Operator = "operator-key-0123456789", Host = "host-key-0123456789";

    public AuditCapture Audit { get; } = new();

    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
    [
        new("Security:ApiKey", ""),
        new("Security:Keys:0:Name", "wall-display"), new("Security:Keys:0:Key", Viewer), new("Security:Keys:0:Role", "Viewer"),
        new("Security:Keys:1:Name", "alice"), new("Security:Keys:1:Key", Operator), new("Security:Keys:1:Role", "Operator"),
        new("Security:Keys:2:Name", "hosts"), new("Security:Keys:2:Key", Host), new("Security:Keys:2:Role", "Host"),
    ];

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(Audit));
    }

    public sealed class AuditCapture : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        private sealed class Ignore : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => false;
            public void Log<TState>(LogLevel l, EventId e, TState s, Exception? x, Func<TState, Exception?, string> f) { }
        }
        public ILogger CreateLogger(string categoryName) => categoryName == AuditLogger.Category ? this : new Ignore();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel l, EventId e, TState s, Exception? x, Func<TState, Exception?, string> f) => Lines.Enqueue(f(s, x));
        public void Dispose() { }
    }
}

public class RoleTests : IClassFixture<RolesConsoleApiFactory>
{
    private readonly RolesConsoleApiFactory _factory;

    public RoleTests(RolesConsoleApiFactory factory) => _factory = factory;

    private HttpClient Client(string key)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", key);
        return client;
    }

    [Theory]
    [InlineData(RolesConsoleApiFactory.Viewer, HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData(RolesConsoleApiFactory.Operator, HttpStatusCode.OK, HttpStatusCode.Created)]
    [InlineData(RolesConsoleApiFactory.Host, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(ConsoleApiFactory.ApiKey, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized)] // not configured here
    public async Task Rest_FollowsTheRole(string key, HttpStatusCode read, HttpStatusCode write)
    {
        var client = Client(key);
        Assert.Equal(read, (await client.GetAsync("/api/jobs/stats")).StatusCode);
        Assert.Equal(read, (await client.GetAsync("/api/control/nodes")).StatusCode);
        Assert.Equal(read, (await client.PostAsync($"/hubs/node/negotiate?negotiateVersion=1&access_token={key}", null)).StatusCode);
        Assert.Equal(write, (await client.PostAsJsonAsync("/api/jobs", new { jobType = "noop" })).StatusCode);
    }

    [Theory]
    [InlineData(RolesConsoleApiFactory.Viewer, "wall-display", false)]
    [InlineData(RolesConsoleApiFactory.Operator, "alice", true)]
    public async Task Me_TellsTheUiWhatTheKeyMayDo(string key, string name, bool canOperate)
    {
        var me = await Client(key).GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal((name, canOperate), (me.GetProperty("name").GetString(), me.GetProperty("canOperate").GetBoolean()));
        Assert.Equal(AppVersion.Current, me.GetProperty("version").GetString());
    }

    [Fact]
    public async Task Audit_RecordsTheNameOfTheKey()
    {
        var id = $"AUDIT_{Guid.NewGuid():N}";
        await Client(RolesConsoleApiFactory.Operator).PostAsJsonAsync("/api/jobs", new { jobId = id, jobType = "noop" });
        Assert.Contains("user=alice", Assert.Single(_factory.Audit.Lines, l => l.Contains(id)));
    }

    [Theory]
    [InlineData(RolesConsoleApiFactory.Viewer)]
    [InlineData(RolesConsoleApiFactory.Operator)]
    public async Task Grpc_RefusesKeysWithoutTheHostRole(string key)
    {
        using var channel = Channel();
        using var call = Open(channel, key);
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);
    }

    [Fact]
    public async Task Grpc_AcceptsAHostKey()
    {
        using var channel = Channel();
        using var call = Open(channel, RolesConsoleApiFactory.Host);
        await call.RequestStream.WriteAsync(new NodeStatus { NodeId = "role-node" });
        var sessions = _factory.Services.GetRequiredService<NodeSessionManager>();
        for (var i = 0; i < 200 && !sessions.GetActiveNodes().Contains("role-node"); i++) await Task.Delay(25);
        Assert.Contains("role-node", sessions.GetActiveNodes());
        await call.RequestStream.CompleteAsync();
    }

    private GrpcChannel Channel() =>
        GrpcChannel.ForAddress(_factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _factory.Server.CreateHandler() });

    private static AsyncDuplexStreamingCall<NodeStatus, ControlCommand> Open(GrpcChannel channel, string key) =>
        new JobControlService.JobControlServiceClient(channel).OpenSession(new Metadata { { "x-api-key", key } });

    [Fact]
    public void EveryActionThatIsNotAGet_RequiresTheOperatePolicy()
    {
        var actions = typeof(Program).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any(a => a.HttpMethods.Any(h => h != "GET")))
            .ToList();

        Assert.NotEmpty(actions);
        Assert.All(actions, m => Assert.Contains(m.GetCustomAttributes<AuthorizeAttribute>(), a => a.Policy == Policies.Operate));
    }

    private static ApiKeyEntry Entry(string name = "alice", string key = "0123456789abcdef", string? role = "Viewer") =>
        new() { Name = name, Key = key, Role = role };

    public static TheoryData<string, ApiKeyEntry[]> BadKeys => new()
    {
        { "Name", [Entry(name: "")] },
        { "Name", [Entry(name: "a\nb")] },
        { "Key", [Entry(key: " ")] },
        { "Role", [Entry(role: null)] },
        { "Role", [Entry(role: "Operater")] },
        { "Role", [Entry(role: "1")] },
        { "Name", [Entry(), Entry(name: "ALICE", key: "another-key-01234")] },
        { "Name", [Entry(name: "operator")] },                    // the audit name of the shared key
        { "Key", [Entry(), Entry(name: "bob")] },
        { "Key", [Entry(key: "shared-key-0123456789")] },
    };

    [Theory]
    [MemberData(nameof(BadKeys))]
    public void StartupValidator_RejectsBadKeys_EvenInDevelopment(string field, ApiKeyEntry[] keys)
    {
        var problem = SecurityStartupValidator.Validate(new SecurityOptions { ApiKey = "shared-key-0123456789", Keys = [.. keys] }, isDevelopment: true);

        Assert.Contains($":{field}", problem);
        Assert.All(keys.Where(k => k.Key.Trim().Length > 0), k => Assert.DoesNotContain(k.Key, problem));
    }

    /// <summary>The configuration binder silently drops list entries it cannot convert, which could even turn authentication off.</summary>
    [Fact]
    public void MistypedRole_InTheConfiguration_IsReported()
    {
        var security = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Keys:0:Name"] = "alice", ["Keys:0:Key"] = "0123456789abcdef", ["Keys:0:Role"] = "Operater", ["AllowAnonymous"] = "true"
        }).Build().Get<SecurityOptions>()!;

        Assert.True(security.IsEnabled);
        Assert.Contains(":Role", SecurityStartupValidator.Validate(security, isDevelopment: false));
    }

    [Theory]
    [InlineData("小王", true)]
    [InlineData("José", true)]
    [InlineData("alice@example.com", true)]
    [InlineData("team:ops-1", true)]
    [InlineData("a b", false)]
    [InlineData("a=b", false)]
    [InlineData("小王\n", false)]
    public void StartupValidator_AcceptsNamesInAnyLanguage_ThatCannotForgeAuditFields(string name, bool ok) =>
        Assert.Equal(ok, SecurityStartupValidator.Validate(new SecurityOptions { Keys = [Entry(name: name)] }, isDevelopment: false) is null);

    [Fact]
    public async Task Audit_RecordsRefusedRequests()
    {
        await Client(RolesConsoleApiFactory.Viewer).PostAsync("/api/control/nodes/refused-node/pause", null);
        var line = Assert.Single(_factory.Audit.Lines, l => l.Contains("refused-node"));
        Assert.Contains("access.denied target=/api/control/nodes/refused-node/pause outcome=forbidden user=wall-display ", line);
    }

    [Theory]
    [InlineData("0123456789abcdef", true)]
    [InlineData("short", false)]
    public void StartupValidator_KeysAloneAreEnoughInProduction_WhenLongEnough(string key, bool ok) =>
        Assert.Equal(ok, SecurityStartupValidator.Validate(new SecurityOptions { Keys = [Entry(key: key)] }, isDevelopment: false) is null);
}
