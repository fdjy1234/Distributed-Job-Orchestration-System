using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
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

// ---- Authentication: shared API key for REST, SignalR and gRPC ----
builder.Services.AddAuthentication(ApiKeyDefaults.Scheme)
    .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(ApiKeyDefaults.Scheme, _ => { });
builder.Services.AddAuthorization();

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
builder.Services.AddSingleton(JobRepositoryFactory.Create(repoOptions));

// ---- Application services ----
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<NodeSessionManager>();
builder.Services.AddSingleton<INodeStatusBroadcaster, SignalRNodeStatusBroadcaster>();
builder.Services.AddSingleton<ISystemEventLog, SignalRSystemEventLog>();
builder.Services.AddSingleton<WorkerStateTracker>();
builder.Services.AddSingleton<ConsoleMetrics>();
builder.Services.AddSingleton<AuditLogger>();
builder.Services.AddHostedService<StaleSessionSweeper>();
builder.Services.AddHostedService<QueueDepthSampler>();
builder.Services.AddHostedService<JobCleanup>();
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
    app.Logger.LogWarning("Security:ApiKey is not configured. REST, SignalR and gRPC endpoints accept anonymous access. Do not run like this in production.");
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

app.Run();

// Exposed for WebApplicationFactory-based integration tests.
public partial class Program;
