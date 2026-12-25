using System.Diagnostics.Metrics;
using SkiJobControl.Console.Services;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Telemetry;

/// <summary>Console metrics, exported via OpenTelemetry to <c>/metrics</c> (Prometheus format).</summary>
public sealed class ConsoleMetrics : IDisposable
{
    public const string MeterName = "SkiJobControl.Console";

    private readonly Meter _meter = new(MeterName);

    public Counter<long> StatusUpdates { get; }
    public Counter<long> CommandsSent { get; }

    public ObservableGauge<int> QueueJobs { get; }

    private sealed record Sample(QueueStats Stats);
    private volatile Sample? _queue;

    /// <summary>Latest queue depth, set by <see cref="QueueMetricsSampler"/>; null reports nothing.</summary>
    public QueueStats? QueueStats
    {
        get => _queue?.Stats;
        set => _queue = value is { } stats ? new Sample(stats) : null;
    }

    public ConsoleMetrics(NodeSessionManager sessions)
    {
        StatusUpdates = _meter.CreateCounter<long>("skijob.console.status_updates", description: "Node status messages received");
        CommandsSent = _meter.CreateCounter<long>("skijob.console.commands_sent", description: "Control commands sent to nodes (tag: type, result)");
        _meter.CreateObservableGauge("skijob.console.nodes_connected", () => sessions.Count, description: "Connected Host nodes");
        _meter.CreateObservableGauge("skijob.console.workers_active", () => sessions.GetNodeStatuses().Sum(s => s.ActiveWorkers), description: "Busy workers across all nodes");
        QueueJobs = _meter.CreateObservableGauge("skijob.queue.jobs", MeasureQueue, description: "Jobs in the store (tag: status)");
    }

    private IEnumerable<Measurement<int>> MeasureQueue()
    {
        if (QueueStats is not { } stats) return [];
        return
        [
            new(stats.Pending, new KeyValuePair<string, object?>("status", "pending")),
            new(stats.Processing, new KeyValuePair<string, object?>("status", "processing")),
            new(stats.Succeeded, new KeyValuePair<string, object?>("status", "succeeded")),
            new(stats.Failed, new KeyValuePair<string, object?>("status", "failed"))
        ];
    }

    public void Dispose() => _meter.Dispose();
}
