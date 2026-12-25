using SkiJobControl.Console.Services;

namespace SkiJobControl.Console.Telemetry;

/// <summary>Keeps the queue depth in <see cref="ConsoleMetrics"/> current, so that a scrape never waits for the job store.</summary>
public sealed class QueueMetricsSampler : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    private readonly QueueStatsCache _stats;
    private readonly ConsoleMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger<QueueMetricsSampler> _logger;

    public QueueMetricsSampler(QueueStatsCache stats, ConsoleMetrics metrics, TimeProvider time, ILogger<QueueMetricsSampler> logger)
    {
        _stats = stats;
        _metrics = metrics;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // the file store works synchronously; do not hold up startup
        using var timer = new PeriodicTimer(Interval, _time);
        try
        {
            do { await SampleOnceAsync(stoppingToken); }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    public async Task SampleOnceAsync(CancellationToken ct)
    {
        try
        {
            _metrics.QueueStats = await _stats.GetAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No value is better than an old one that looks healthy.
            _metrics.QueueStats = null;
            _logger.LogWarning(ex, "Could not read the queue depth");
        }
    }
}
