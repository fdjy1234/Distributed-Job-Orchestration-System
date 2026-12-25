using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Host.Options;

namespace SkiJobControl.Host;

/// <summary>Pulls jobs from the repository and hands them to idle workers.</summary>
public sealed class JobDispatcher
{
    private readonly IWorkerPool _pool;
    private readonly IJobRepository _repository;
    private readonly NodeControlState _state;
    private readonly SkiHostOptions _options;
    private readonly HostMetrics _metrics;
    private readonly ILogger<JobDispatcher> _logger;
    private readonly string _nodeId;

    public JobDispatcher(
        IWorkerPool pool,
        IJobRepository repository,
        NodeControlState state,
        IOptions<SkiHostOptions> options,
        NodeIdentity identity,
        HostMetrics metrics,
        ILogger<JobDispatcher> logger)
    {
        _pool = pool;
        _repository = repository;
        _state = state;
        _options = options.Value;
        _metrics = metrics;
        _logger = logger;
        _nodeId = identity.NodeId;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool assigned = false;
            try
            {
                assigned = await DispatchOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Job polling error");
            }

            // When a job was just assigned, immediately try to fill the next idle worker.
            try { await Task.Delay(assigned ? TimeSpan.FromMilliseconds(100) : _options.PollInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Attempts to dispatch a single job. Returns true when a job was handed to a worker.</summary>
    public async Task<bool> DispatchOnceAsync(CancellationToken ct)
    {
        if (!_state.AcceptsJobs) return false;

        var pid = _pool.TryReserveIdleWorker();
        if (pid is null) return false;

        Job? job;
        try
        {
            job = await _repository.DequeueJobAsync(_nodeId, _options.Lease, _options.JobTypes, ct);
        }
        catch
        {
            _pool.ReleaseReservation(pid.Value);
            throw;
        }

        if (job is null)
        {
            _pool.ReleaseReservation(pid.Value);
            return false;
        }

        if (_pool.AssignJob(pid.Value, job.JobId, job.ExecutionId!, job.TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null))
        {
            _logger.LogInformation("Assigned job {JobId} ({JobType}) to worker {Pid}", job.JobId, job.JobType, pid);
            _metrics.JobsDispatched.Add(1);
            return true;
        }

        _logger.LogWarning("Could not hand job {JobId} to worker {Pid}; returning it to the queue.", job.JobId, pid);
        _pool.ReleaseReservation(pid.Value);
        await _repository.FailJobAsync(job.JobId, job.ExecutionId!, "Host could not hand job to worker", ct);
        return false;
    }
}

/// <summary>Stable identity of this Host node.</summary>
public sealed class NodeIdentity
{
    public NodeIdentity(IOptions<SkiHostOptions> options)
    {
        NodeId = string.IsNullOrWhiteSpace(options.Value.NodeId)
            ? Environment.MachineName + "_" + Guid.NewGuid().ToString("N")[..8]
            : options.Value.NodeId;
        HostName = Environment.MachineName;
        Version = FileVersionInfo.GetVersionInfo(typeof(NodeIdentity).Assembly.Location).ProductVersion ?? "dev";
    }

    public string NodeId { get; }
    public string HostName { get; }
    public string Version { get; }
}
