using System.Diagnostics.Metrics;
using SkiJobControl.Console.Services;

namespace SkiJobControl.Console.Telemetry;

/// <summary>Console metrics, exported via OpenTelemetry to <c>/metrics</c> (Prometheus format).</summary>
public sealed class ConsoleMetrics : IDisposable
{
    public const string MeterName = "SkiJobControl.Console";

    private readonly Meter _meter = new(MeterName);

    public Counter<long> StatusUpdates { get; }
    public Counter<long> CommandsSent { get; }

    public ConsoleMetrics(NodeSessionManager sessions)
    {
        StatusUpdates = _meter.CreateCounter<long>("skijob.console.status_updates", description: "Node status messages received");
        CommandsSent = _meter.CreateCounter<long>("skijob.console.commands_sent", description: "Control commands sent to nodes (tag: type, result)");
        _meter.CreateObservableGauge("skijob.console.nodes_connected", () => sessions.Count, description: "Connected Host nodes");
        _meter.CreateObservableGauge("skijob.console.workers_active", () => sessions.GetNodeStatuses().Sum(s => s.ActiveWorkers), description: "Busy workers across all nodes");
    }

    public void Dispose() => _meter.Dispose();
}
