using System.Diagnostics.Metrics;

namespace SkiJobControl.Host;

/// <summary>
/// Host-side metrics exposed through <see cref="System.Diagnostics.Metrics"/>.
/// Sent to an OpenTelemetry (OTLP) endpoint when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set (see <c>Program.cs</c>);
/// <c>dotnet-counters monitor --counters SkiJobControl.Host</c> works without one.
/// </summary>
public sealed class HostMetrics : IDisposable
{
    public const string MeterName = "SkiJobControl.Host";

    private readonly Meter _meter = new(MeterName);

    public Counter<long> JobsDispatched { get; }
    public Counter<long> JobsCompleted { get; }
    public Counter<long> JobsLost { get; }
    public Counter<long> LeasesReclaimed { get; }
    public Counter<long> CommandsReceived { get; }
    public Histogram<double> JobDurationSeconds { get; }

    public HostMetrics(IWorkerPool pool)
    {
        JobsDispatched = _meter.CreateCounter<long>("skijob.jobs.dispatched", description: "Jobs handed to a worker");
        JobsCompleted = _meter.CreateCounter<long>("skijob.jobs.completed", description: "Jobs a worker stopped working on (tag: result = success, failed, or released when the Host is stopping)");
        JobsLost = _meter.CreateCounter<long>("skijob.jobs.lost", description: "Jobs whose worker died (tag: reason)");
        LeasesReclaimed = _meter.CreateCounter<long>("skijob.leases.reclaimed", description: "Expired leases returned to the queue");
        CommandsReceived = _meter.CreateCounter<long>("skijob.commands.received", description: "Control commands received from the Console (tag: type)");
        JobDurationSeconds = _meter.CreateHistogram<double>("skijob.job.duration", unit: "s", description: "Wall-clock duration of jobs a worker finished (tag: result)",
            tags: null, advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.1, 0.5, 1, 5, 10, 30, 60, 120, 300, 600, 1800, 3600] });

        _meter.CreateObservableGauge("skijob.pool.size", () => pool.TargetPoolSize, description: "Configured worker pool size");
        _meter.CreateObservableGauge("skijob.pool.active", () => pool.GetPoolSnapshot().Count(w => w.IsBusy), description: "Workers currently busy");
    }

    public void Dispose() => _meter.Dispose();
}
