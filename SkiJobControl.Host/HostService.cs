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
        _processManager.Initialize();

        // Job polling is independent of the Console connection: jobs keep running if the Console is down.
        await Task.WhenAll(
            _dispatcher.RunAsync(stoppingToken),
            _maintenance.RunAsync(stoppingToken),
            _session.RunAsync(stoppingToken),
            ProcessWorkQueueAsync(stoppingToken),
            RunHealthCheckLoopAsync(stoppingToken));
    }

    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(10);

    private async Task RunHealthCheckLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                LogHealthCheck();
                await Task.Delay(HealthCheckInterval, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void LogHealthCheck()
    {
        var health = _session.GetHealth();
        var pool = _processManager.GetPoolSnapshot();
        var now = DateTime.UtcNow;
        static double Ago(DateTime? t, DateTime now) => t is { } v ? Math.Round((now - v).TotalSeconds, 1) : -1;

        _logger.LogInformation(
            "HealthCheck | SessionAlive={SessionAlive} | SessionUptimeSec={SessionUptimeSec} | LastStatusSentSecAgo={LastStatusSentSecAgo} | LastCommandSecAgo={LastCommandSecAgo} | LastGrpcErrorSecAgo={LastGrpcErrorSecAgo} | WorkerPool={WorkerPool} | ActiveWorkers={ActiveWorkers}",
            health.SessionAlive,
            health.SessionStartedUtc is { } started ? Math.Round((now - started).TotalSeconds) : -1,
            Ago(health.LastStatusSentUtc, now),
            Ago(health.LastCommandUtc, now),
            Ago(health.LastErrorUtc, now),
            pool.Count,
            pool.Count(w => w.IsBusy));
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
            // Operator intent: fail permanently, do not retry.
            if (await _jobRepository.AbortJobAsync(lost.JobId, lost.ExecutionId, "Terminated by operator", ct))
                _logger.LogWarning("Job {JobId} marked Failed (terminated by operator on worker {Pid})", lost.JobId, lost.ProcessId);
            else
                LogNoLongerOwned(lost);
            return;
        }

        var error = lost.Reason switch
        {
            WorkerLossReason.JobTimeout => "Job exceeded timeout and worker was killed",
            _ => "Worker process exited unexpectedly"
        };
        var status = await _jobRepository.FailJobAsync(lost.JobId, lost.ExecutionId, error, ct);
        if (status is null)
        {
            LogNoLongerOwned(lost);
            return;
        }
        _logger.LogWarning("Worker {Pid} lost job {JobId} ({Reason}); job is now {Status}.", lost.ProcessId, lost.JobId, lost.Reason, status);
    }

    // Normal when the worker saved its result just before exiting, or the job was reclaimed after its lease expired.
    private void LogNoLongerOwned(WorkerLostJob lost) =>
        _logger.LogInformation("Worker {Pid} exited ({Reason}); job {JobId} is no longer owned by that execution, leaving it unchanged.",
            lost.ProcessId, lost.Reason, lost.JobId);
}
