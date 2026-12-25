using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using SkiJobControl.Core;
using SkiJobControl.Console.Auth;
using SkiJobControl.Console.Hubs;
using SkiJobControl.Console.Middleware;
using SkiJobControl.Console.Options;
using SkiJobControl.Console.Services;
using SkiJobControl.Console.Telemetry;
using SkiJobControl.Core.Repositories;

var builder = WebApplication.CreateBuilder(args);

// ---- Options ----
builder.Services.AddOptions<ConsoleOptions>()
    .Bind(builder.Configuration.GetSection(ConsoleOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection(SecurityOptions.SectionName));

var consoleOptions = builder.Configuration.GetSection(ConsoleOptions.SectionName).Get<ConsoleOptions>() ?? new ConsoleOptions();
var securityOptions = builder.Configuration.GetSection(SecurityOptions.SectionName).Get<SecurityOptions>() ?? new SecurityOptions();

// ---- Kestrel: HTTP/1.1 for UI/REST/SignalR, HTTP/2 for gRPC. TLS when a certificate is configured. ----
builder.WebHost.ConfigureKestrel(options =>
{
    var useTls = !string.IsNullOrWhiteSpace(consoleOptions.CertificatePath);
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 1 * 1024 * 1024;

    options.ListenAnyIP(consoleOptions.HttpPort, listen =>
    {
        listen.Protocols = HttpProtocols.Http1;
        if (useTls) listen.UseHttps(consoleOptions.CertificatePath!, consoleOptions.CertificatePassword);
    });

    options.ListenAnyIP(consoleOptions.GrpcPort, listen =>
    {
        listen.Protocols = HttpProtocols.Http2;
        if (useTls) listen.UseHttps(consoleOptions.CertificatePath!, consoleOptions.CertificatePassword);
    });
});

// ---- Authentication: API keys for REST and SignalR; gRPC checks them in ApiKeyServerInterceptor ----
builder.Services.AddAuthentication(ApiKeyDefaults.Scheme)
    .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(ApiKeyDefaults.Scheme, _ => { });
var view = new AuthorizationPolicyBuilder().RequireRole(nameof(ApiKeyRole.Viewer), nameof(ApiKeyRole.Operator)).Build();
builder.Services.AddAuthorizationBuilder()
    .SetDefaultPolicy(view)
    .AddPolicy(Policies.View, view)
    .AddPolicy(Policies.Operate, p => p.RequireRole(nameof(ApiKeyRole.Operator)));

// ---- Rate limiting: per client IP, REST endpoints only (gRPC streams and SignalR are long-lived) ----
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        if (securityOptions.RateLimitPerMinute <= 0 || !ctx.Request.Path.StartsWithSegments("/api"))
        {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }
        return RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = securityOptions.RateLimitPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });
});

builder.Services.AddProblemDetails();
builder.Services.AddHttpContextAccessor();

// ---- Job store (same configuration shape as the Host) ----
var repoOptions = builder.Configuration.GetSection(JobRepositoryOptions.SectionName).Get<JobRepositoryOptions>() ?? new JobRepositoryOptions();
var jobRepository = JobRepositoryFactory.Create(repoOptions);
builder.Services.AddSingleton(jobRepository);
builder.Services.AddSingleton(JobRepositoryFactory.CreateSchedules(repoOptions, jobRepository));
builder.Services.AddSingleton(JobRepositoryFactory.CreateEvents(repoOptions, jobRepository));

// ---- Application services ----
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<NodeSessionManager>();
builder.Services.AddSingleton<INodeStatusBroadcaster, SignalRNodeStatusBroadcaster>();
builder.Services.AddSingleton<ISystemEventLog, SignalRSystemEventLog>();
builder.Services.AddSingleton<SystemEventWriter>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SystemEventWriter>());
builder.Services.AddSingleton<WorkerStateTracker>();
builder.Services.AddSingleton<ConsoleMetrics>();
builder.Services.AddSingleton<AuditLogger>();
builder.Services.AddHostedService<StaleSessionSweeper>();
builder.Services.AddHostedService<QueueDepthSampler>();
builder.Services.AddHostedService<JobCleanup>();
builder.Services.AddHostedService<JobScheduler>();
builder.Services.AddSingleton<QueueStatsCache>();

builder.Services.AddGrpc(o =>
{
    o.Interceptors.Add<ApiKeyServerInterceptor>();
    o.MaxReceiveMessageSize = 1 * 1024 * 1024;
    o.EnableDetailedErrors = builder.Environment.IsDevelopment();
});
builder.Services.AddSignalR();
builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.AddSecurityDefinition(ApiKeyDefaults.Scheme, new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey,
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Name = ApiKeyDefaults.HeaderName
    });
    o.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        [new Microsoft.OpenApi.Models.OpenApiSecurityScheme
        {
            Reference = new Microsoft.OpenApi.Models.OpenApiReference { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = ApiKeyDefaults.Scheme }
        }] = Array.Empty<string>()
    });
});

// ---- Observability ----
builder.Services.AddHealthChecks().AddCheck<ClusterHealthCheck>("cluster");
builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics
    .AddAspNetCoreInstrumentation()
    .AddMeter(ConsoleMetrics.MeterName)
    .AddPrometheusExporter());

var app = builder.Build();

if (SecurityStartupValidator.Validate(securityOptions, app.Environment.IsDevelopment()) is { } securityProblem)
{
    throw new InvalidOperationException(securityProblem);
}

if (!securityOptions.IsEnabled)
{
    app.Logger.LogWarning("Neither Security:ApiKey nor Security:Keys is configured. REST, SignalR and gRPC endpoints accept anonymous access. Do not run like this in production.");
}

if (consoleOptions.TrustedProxies.Count > 0)
{
    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };
    forwarded.KnownProxies.Clear();
    forwarded.KnownIPNetworks.Clear();
    foreach (var proxy in consoleOptions.TrustedProxies)
    {
        if (System.Net.IPAddress.TryParse(proxy, out var address)) forwarded.KnownProxies.Add(address);
        else if (System.Net.IPNetwork.TryParse(proxy, out var network)) forwarded.KnownIPNetworks.Add(network);
        else throw new InvalidOperationException($"Console:TrustedProxies: '{proxy}' is neither an IP address nor a network such as 10.0.0.0/24.");
    }
    app.UseForwardedHeaders(forwarded); // before anything that looks at the client's address
}

app.UseExceptionHandler();
app.UseMiddleware<SecurityHeadersMiddleware>();
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// UseDefaultFiles must be registered before UseStaticFiles.
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapGrpcService<JobControlServiceImplementation>();
app.MapHub<NodeHub>("/hubs/node");
app.MapHealthChecks("/health").AllowAnonymous();
app.MapPrometheusScrapingEndpoint("/metrics").AllowAnonymous();
app.MapGet("/api/auth/check", () => Results.NoContent()).RequireAuthorization();
// Lets the Web UI hide what the key may not do; the server checks every request anyway.
app.MapGet("/api/auth/me", (HttpContext ctx) => Results.Ok(new
{
    name = ctx.User.Identity?.Name,
    canOperate = ctx.User.IsInRole(nameof(ApiKeyRole.Operator)),
    version = AppVersion.Current
})).RequireAuthorization();

app.Logger.LogInformation("SkiJobControl Console {Version}", AppVersion.Current);
app.Run();

// Exposed for WebApplicationFactory-based integration tests.
public partial class Program;
