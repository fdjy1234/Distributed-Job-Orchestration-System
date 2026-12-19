using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Host.Options;

namespace SkiJobControl.Host;

/// <summary>
/// Periodic housekeeping: renews leases of jobs running on this node, kills workers that exceeded
/// the job timeout, and reclaims expired leases left behind by crashed hosts.
/// </summary>
public sealed class JobMaintenance
{
    private readonly IWorkerPool _pool;
    private readonly IJobRepository _repository;
    private readonly SkiHostOptions _options;
    private readonly HostMetrics _metrics;
    private readonly ILogger<JobMaintenance> _logger;
    private readonly string _nodeId;
    private readonly TimeProvider _time;
    private DateTimeOffset _lastReclaim = DateTimeOffset.MinValue;

    public JobMaintenance(
        IWorkerPool pool,
        IJobRepository repository,
        IOptions<SkiHostOptions> options,
        NodeIdentity identity,
        HostMetrics metrics,
        ILogger<JobMaintenance> logger,
        TimeProvider? timeProvider = null)
    {
        _pool = pool;
        _repository = repository;
        _options = options.Value;
        _metrics = metrics;
        _logger = logger;
        _nodeId = identity.NodeId;
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RunOnceAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "Job maintenance error"); }

            try { await Task.Delay(_options.LeaseRenewInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        _pool.KillTimedOutWorkers(_options.JobTimeout);

        foreach (var w in _pool.GetPoolSnapshot().Where(w => w.CurrentJobId is not null))
        {
            var renewed = await _repository.RenewLeaseAsync(w.CurrentJobId!, _nodeId, _options.Lease, ct);
            if (!renewed)
            {
                // Lease was lost (expired + reclaimed by another host, or job state changed). Stop duplicate work.
                _logger.LogWarning("Lease for job {JobId} on worker {Pid} is no longer ours; cancelling.", w.CurrentJobId, w.ProcessId);
                _pool.CancelJob(w.ProcessId, w.CurrentJobId!);
            }
        }

        var now = _time.GetUtcNow();
        if (now - _lastReclaim >= _options.ReclaimInterval)
        {
            _lastReclaim = now;
            var reclaimed = await _repository.ReclaimExpiredLeasesAsync(ct);
            if (reclaimed > 0)
            {
                _metrics.LeasesReclaimed.Add(reclaimed);
                _logger.LogWarning("Reclaimed {Count} job(s) with expired leases", reclaimed);
            }
        }
    }
}

