using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Host;

/// <summary>Composes the dispatcher, maintenance and Console session loops and reacts to worker events.</summary>
public sealed class HostService : BackgroundService
{
    private readonly ILogger<HostService> _logger;
    private readonly WorkerProcessManager _processManager;
    private readonly IJobRepository _jobRepository;
    private readonly JobDispatcher _dispatcher;
    private readonly JobMaintenance _maintenance;
    private readonly ConsoleSessionClient _session;
    private readonly HostMetrics _metrics;

    // Worker events fire on process/IO threads; queue them so repository I/O is awaited and logged, not fire-and-forget.
    private readonly Channel<Func<CancellationToken, Task>> _work = Channel.CreateUnbounded<Func<CancellationToken, Task>>();

    public HostService(
        ILogger<HostService> logger,
        WorkerProcessManager processManager,
        IJobRepository jobRepository,
        JobDispatcher dispatcher,
        JobMaintenance maintenance,
        ConsoleSessionClient session,
        HostMetrics metrics)
    {
        _logger = logger;
        _processManager = processManager;
        _jobRepository = jobRepository;
        _dispatcher = dispatcher;
        _maintenance = maintenance;
        _session = session;
        _metrics = metrics;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _processManager.WorkerLostJob += lost => Enqueue(ct => HandleLostJobAsync(lost, ct));
        _processManager.JobCompleted += result => Enqueue(_ =>
        {
            _metrics.JobsCompleted.Add(1, new KeyValuePair<string, object?>("result", result.Succeeded ? "success" : "failed"));
            if (result.Succeeded)
                _logger.LogInformation("Job {JobId} finished on worker {Pid}", result.JobId, result.ProcessId);
            else
                _logger.LogWarning("Job {JobId} failed on worker {Pid}: {Error}", result.JobId, result.ProcessId, result.Error);
            return Task.CompletedTask;
        });
        _session.OperatorTerminatedWorker += (pid, jobId) => Enqueue(async ct =>
        {
            // Operator intent: fail permanently, do not retry.
            await _jobRepository.UpdateJobStatusAsync(jobId, JobStatus.Failed, ct: ct);
            _logger.LogWarning("Job {JobId} marked Failed (terminated by operator on worker {Pid})", jobId, pid);
        });

        _processManager.Initialize();

        // Job polling is independent of the Console connection: jobs keep running if the Console is down.
        await Task.WhenAll(
            _dispatcher.RunAsync(stoppingToken),
            _maintenance.RunAsync(stoppingToken),
            _session.RunAsync(stoppingToken),
            ProcessWorkQueueAsync(stoppingToken));
    }

    private void Enqueue(Func<CancellationToken, Task> work) => _work.Writer.TryWrite(work);

    private async Task ProcessWorkQueueAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var work in _work.Reader.ReadAllAsync(ct))
            {
                try { await work(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { _logger.LogError(ex, "Error handling worker event"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task HandleLostJobAsync(WorkerLostJob lost, CancellationToken ct)
    {
        _metrics.JobsLost.Add(1, new KeyValuePair<string, object?>("reason", lost.Reason.ToString()));

        if (lost.Reason == WorkerLossReason.OperatorTerminated)
        {
            // Handled by the OperatorTerminatedWorker event (permanent failure).
            return;
        }

        var error = lost.Reason switch
        {
            WorkerLossReason.JobTimeout => "Job exceeded timeout and worker was killed",
            _ => "Worker process exited unexpectedly"
        };
        var status = await _jobRepository.FailJobAsync(lost.JobId, error, ct);
        _logger.LogWarning("Worker {Pid} lost job {JobId} ({Reason}); job is now {Status}.", lost.ProcessId, lost.JobId, lost.Reason, status);
    }
}
