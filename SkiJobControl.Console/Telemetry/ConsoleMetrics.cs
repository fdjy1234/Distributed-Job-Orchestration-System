using System.Diagnostics.Metrics;
using SkiJobControl.Console.Services;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Telemetry;

/// <summary>Console metrics, exported via OpenTelemetry to <c>/metrics</c> (Prometheus format).</summary>
public sealed class ConsoleMetrics : IDisposable
{
    public const string MeterName = "SkiJobControl.Console";

    private readonly Meter _meter = new(MeterName);
    private volatile QueueDepth? _queueDepth;

    public Counter<long> StatusUpdates { get; }
    public Counter<long> CommandsSent { get; }

    /// <summary>Latest sample, set by <see cref="QueueDepthSampler"/>. Null, i.e. not reported, while the queue cannot be read.</summary>
    public QueueDepth? QueueDepth
    {
        get => _queueDepth;
        set => _queueDepth = value;
    }

    public ConsoleMetrics(NodeSessionManager sessions)
    {
        StatusUpdates = _meter.CreateCounter<long>("skijob.console.status_updates", description: "Node status messages received");
        CommandsSent = _meter.CreateCounter<long>("skijob.console.commands_sent", description: "Control commands sent to nodes (tag: type, result)");
        _meter.CreateObservableGauge("skijob.console.nodes_connected", () => sessions.Count, description: "Connected Host nodes");
        _meter.CreateObservableGauge("skijob.console.workers_active", () => sessions.GetNodeStatuses().Sum(s => s.ActiveWorkers), description: "Busy workers across all nodes");
        _meter.CreateObservableGauge("skijob.queue.jobs", () => QueueDepth is { } q
            ? new Measurement<int>[] { new(q.Due, State("due")), new(q.Scheduled, State("scheduled")), new(q.Processing, State("processing")) }
            : [], description: "Unfinished jobs (tag: state)");
        _meter.CreateObservableGauge("skijob.queue.oldest_wait", () => QueueDepth is { } q
            ? new Measurement<double>[] { new(q.OldestWait.TotalSeconds) }
            : [], unit: "s", description: "How long the longest-waiting due job has been waiting for a worker");
    }

    private static KeyValuePair<string, object?> State(string state) => new("state", state);

    public void Dispose() => _meter.Dispose();
}
