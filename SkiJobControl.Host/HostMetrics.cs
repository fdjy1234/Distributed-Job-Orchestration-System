using System.Diagnostics.Metrics;

namespace SkiJobControl.Host;

/// <summary>
/// Host-side metrics exposed through <see cref="System.Diagnostics.Metrics"/>.
/// Served in Prometheus format when <c>Host:MetricsPort</c> is set; <c>dotnet-counters monitor --counters SkiJobControl.Host</c> always works.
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
        JobsCompleted = _meter.CreateCounter<long>("skijob.jobs.completed", description: "Jobs reported finished by a worker (tag: result)");
        JobsLost = _meter.CreateCounter<long>("skijob.jobs.lost", description: "Jobs whose worker died (tag: reason)");
        LeasesReclaimed = _meter.CreateCounter<long>("skijob.leases.reclaimed", description: "Expired leases returned to the queue");
        CommandsReceived = _meter.CreateCounter<long>("skijob.commands.received", description: "Control commands received from the Console (tag: type)");
        JobDurationSeconds = _meter.CreateHistogram<double>("skijob.job.duration", unit: "s",
            description: "Time a worker spent on a job (tag: result = success, failed, released if the Host stopped, or lost if the worker died)",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.1, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800, 3600, 14400] });

        _meter.CreateObservableGauge("skijob.pool.size", () => pool.TargetPoolSize, description: "Configured worker pool size");
        _meter.CreateObservableGauge("skijob.pool.active", () => pool.GetPoolSnapshot().Count(w => w.IsBusy), description: "Workers currently busy");
    }

    /// <summary>
    /// Reports the counters used for alerts as zero. Prometheus cannot see an increase in a counter that first appears as 1,
    /// so the first failure would go unnoticed. Must be called once the exporter is running; earlier values are not collected.
    /// </summary>
    public void ReportZeros()
    {
        foreach (var result in new[] { "success", "failed", "released" }) JobsCompleted.Add(0, new KeyValuePair<string, object?>("result", result));
        foreach (var reason in Enum.GetNames<WorkerLossReason>()) JobsLost.Add(0, new KeyValuePair<string, object?>("reason", reason));
        JobsDispatched.Add(0);
        LeasesReclaimed.Add(0);
    }

    public void RecordDuration(TimeSpan? duration, string result)
    {
        if (duration is { } d) JobDurationSeconds.Record(d.TotalSeconds, new KeyValuePair<string, object?>("result", result));
    }

    public bool Owns(Instrument instrument) => ReferenceEquals(instrument.Meter, _meter);

    public void Dispose() => _meter.Dispose();
}
