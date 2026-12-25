using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using SkiJobControl.Host.Options;

namespace SkiJobControl.Host;

/// <summary>Serves <c>/metrics</c> in Prometheus format on <c>Host:MetricsPort</c>. A web server of its own, so nothing else is exposed.</summary>
public sealed class MetricsServer(IOptions<SkiHostOptions> options, HostMetrics metrics, ILoggerFactory loggerFactory) : IHostedService, IAsyncDisposable
{
    private readonly SkiHostOptions _options = options.Value;
    private readonly ILogger _logger = loggerFactory.CreateLogger<MetricsServer>();
    private readonly MeterListener _listener = new();
    private readonly TaskCompletionSource _finalScrape = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication? _app;
    private volatile bool _scraped;
    private volatile bool _hasNews; // something was counted since the last scrape began
    private volatile bool _stopping;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Empty: the other builders would also listen where ASPNETCORE_URLS or appsettings.json say.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddSingleton(loggerFactory);
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel => Listen(kestrel, _options.MetricsHost, _options.MetricsPort));
        builder.Services.AddOpenTelemetry().WithMetrics(m => m
            .AddMeter(HostMetrics.MeterName)
            .AddPrometheusExporter(o => o.ScrapeResponseCacheDurationMilliseconds = 0)); // the last scrape must not get older values

        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/metrics"))
            {
                await next();
                return;
            }
            var final = _stopping;
            _hasNews = false; // before the values are read: what is counted meanwhile may not be in the answer
            await next();
            if (context.Response.StatusCode != StatusCodes.Status200OK) return;
            _scraped = true;
            if (final) _finalScrape.TrySetResult();
        });
        _app.UseOpenTelemetryPrometheusScrapingEndpoint("/metrics");
        await _app.StartAsync(cancellationToken); // throws when the port is taken

        _listener.InstrumentPublished = (instrument, listener) => { if (metrics.Owns(instrument)) listener.EnableMeasurementEvents(instrument); };
        _listener.SetMeasurementEventCallback<long>((_, value, _, _) => { if (value != 0) _hasNews = true; });
        _listener.SetMeasurementEventCallback<double>((_, _, _, _) => _hasNews = true);
        _listener.Start();
    }

    private static void Listen(KestrelServerOptions kestrel, string host, int port)
    {
        if (host is "+" or "*") kestrel.ListenAnyIP(port);
        else if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) kestrel.ListenLocalhost(port);
        else foreach (var address in Dns.GetHostAddresses(host)) kestrel.Listen(address, port); // also takes an IP address
    }

    /// <summary>Called when the jobs have ended and been handed back. Being killed while waiting here only costs the last values.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app is null) return;
        _stopping = true;
        if (_scraped && _hasNews && _options.MetricsFinalScrapeSeconds > 0)
        {
            _logger.LogInformation("Waiting up to {Seconds}s for the last metrics to be scraped", _options.MetricsFinalScrapeSeconds);
            try { await _finalScrape.Task.WaitAsync(TimeSpan.FromSeconds(_options.MetricsFinalScrapeSeconds), cancellationToken); }
            catch (TimeoutException) { _logger.LogWarning("The last metrics were not scraped; is Host:MetricsFinalScrapeSeconds longer than the scrape interval?"); }
            catch (OperationCanceledException) { }
        }
        await _app.StopAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Dispose();
        if (_app is not null) await _app.DisposeAsync();
    }
}
