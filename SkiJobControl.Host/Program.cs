using Microsoft.Extensions.Options;
using SkiJobControl.Core;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Host;
using SkiJobControl.Host.Grpc;
using SkiJobControl.Host.Options;
using SkiJobControl.Protos;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOptions<SkiHostOptions>()
    .Bind(builder.Configuration.GetSection(SkiHostOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

// Leave room after the drain for workers to hand back their jobs, and for a last scrape of the metrics.
builder.Services.AddOptions<HostOptions>().Configure<IOptions<SkiHostOptions>>(
    (host, ski) => host.ShutdownTimeout = ski.Value.ShutdownDrain + TimeSpan.FromSeconds(15 + ski.Value.MetricsFinalScrapeSeconds));

var repoOptions = builder.Configuration.GetSection(JobRepositoryOptions.SectionName).Get<JobRepositoryOptions>() ?? new JobRepositoryOptions();
var jobRepository = JobRepositoryFactory.Create(repoOptions);
builder.Services.AddSingleton(jobRepository);

builder.Services.AddSingleton<NodeControlState>();
builder.Services.AddSingleton<NodeIdentity>();
builder.Services.AddSingleton(sp =>
{
    var opts = sp.GetRequiredService<IOptions<SkiHostOptions>>().Value;
    var launch = new WorkerLaunchOptions(
        ResolveWorkerPath(opts.WorkerPath),
        opts.WorkerArguments,
        JobRepositoryFactory.ToEnvironment(repoOptions, jobRepository));
    return new WorkerProcessManager(launch, opts.MinPoolSize, sp.GetRequiredService<ILogger<WorkerProcessManager>>());
});
builder.Services.AddSingleton<IWorkerPool>(sp => sp.GetRequiredService<WorkerProcessManager>());
builder.Services.AddSingleton<HostMetrics>();
var hostOptions = builder.Configuration.GetSection(SkiHostOptions.SectionName).Get<SkiHostOptions>() ?? new SkiHostOptions();
if (hostOptions.MetricsPort > 0)
{
    // Before HostService, so that it starts first and stops last.
    builder.Services.AddHostedService<MetricsServer>();
}
builder.Services.AddSingleton<JobDispatcher>();
builder.Services.AddSingleton<JobMaintenance>();
builder.Services.AddSingleton<ConsoleSessionClient>();

builder.Services.AddGrpcClient<JobControlService.JobControlServiceClient>((sp, o) =>
    {
        var opts = sp.GetRequiredService<IOptions<SkiHostOptions>>().Value;
        o.Address = new Uri(opts.ConsoleUrl);
    })
    .AddInterceptor(sp =>
    {
        var current = sp.GetRequiredService<IOptionsMonitor<SkiHostOptions>>(); // follows changes of appsettings.json
        return new ApiKeyInterceptor(() => current.CurrentValue.ApiKey);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        // HTTP/2 keep-alive pings detect half-open connections (e.g. network drop) on the long-lived stream.
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
        EnableMultipleHttp2Connections = true,
        PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan
    });

builder.Services.AddHostedService<HostService>();

var host = builder.Build();
host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SkiJobControl.Host").LogInformation("SkiJobControl Host {Version}", AppVersion.Current);
host.Run();

static string ResolveWorkerPath(string workerPath)
{
    if (Path.IsPathRooted(workerPath) || !workerPath.Contains(Path.DirectorySeparatorChar) && !workerPath.Contains('.'))
    {
        return workerPath; // absolute, or a bare command like "dotnet" resolved via PATH
    }
    // Relative to current dir first (dotnet run), then relative to the app base directory
    var fromCwd = Path.GetFullPath(workerPath);
    return File.Exists(fromCwd) ? fromCwd : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, workerPath));
}


// Otherwise the ASP.NET Core SDK makes it public, and the tests could not tell it from the Program of the Console.
internal partial class Program;
