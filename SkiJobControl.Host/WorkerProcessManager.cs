using System.Diagnostics;
using Microsoft.Extensions.Logging;
using SkiJobControl.Core.Protocol;

namespace SkiJobControl.Host;

public sealed record WorkerLaunchOptions(
    string FileName,
    string? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>
/// Owns the pool of Worker child processes and the stdin/stdout protocol with them.
/// </summary>
public class WorkerProcessManager : IWorkerPool, IDisposable
{
    public const string StatusIdle = "Idle";
    public const string StatusAssigned = "Assigned";
    public const string StatusRunning = "Running";
    public const string StatusExiting = "Exiting";

    private readonly WorkerLaunchOptions _launch;
    private readonly ILogger<WorkerProcessManager> _logger;
    private readonly TimeProvider _time;
    private readonly List<WorkerProcessInfo> _pool = new();
    private readonly object _lock = new();
    private int _targetPoolSize;
    private volatile bool _stopping;

    public event Action<WorkerLostJob>? WorkerLostJob;
    public event Action<WorkerJobResult>? JobCompleted;
    public event Action? PoolChanged;

    public WorkerProcessManager(WorkerLaunchOptions launch, int minPoolSize, ILogger<WorkerProcessManager> logger, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minPoolSize, 1);
        _launch = launch;
        _targetPoolSize = minPoolSize;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    public int TargetPoolSize => _targetPoolSize;

    public void Initialize()
    {
        if (!File.Exists(_launch.FileName) && !IsOnPath(_launch.FileName))
        {
            throw new FileNotFoundException($"Worker executable not found: {Path.GetFullPath(_launch.FileName)}", _launch.FileName);
        }
        ReplenishPool();
    }

    private static bool IsOnPath(string fileName)
    {
        if (Path.IsPathRooted(fileName) || fileName.Contains(Path.DirectorySeparatorChar)) return false;
        var path = System.Environment.GetEnvironmentVariable("PATH") ?? "";
        var exts = OperatingSystem.IsWindows() ? new[] { "", ".exe", ".cmd", ".bat" } : new[] { "" };
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => exts.Any(ext => File.Exists(Path.Combine(dir, fileName + ext))));
    }

    private void ReplenishPool()
    {
        if (_stopping) return;
        lock (_lock)
        {
            while (_pool.Count < _targetPoolSize && !_stopping)
            {
                if (!StartNewWorker()) break;
            }
        }
        PoolChanged?.Invoke();
    }

    // Must be called while holding _lock
    private bool StartNewWorker()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _launch.FileName,
            Arguments = _launch.Arguments ?? "",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (_launch.Environment is not null)
        {
            foreach (var kv in _launch.Environment) startInfo.Environment[kv.Key] = kv.Value;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

        try
        {
            if (!process.Start()) return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start worker '{Worker}'", _launch.FileName);
            return false;
        }

        var info = new WorkerProcessInfo(process);
        process.Exited += (_, _) => HandleWorkerExit(info);
        _pool.Add(info);
        _ = Task.Run(() => ReadWorkerOutputAsync(info));
        _ = Task.Run(() => DrainStdErrAsync(info));
        _logger.LogInformation("Started worker {Pid}", info.Pid);
        return true;
    }

    private void HandleWorkerExit(WorkerProcessInfo info)
    {
        string? lostJob, lostExecution;
        WorkerLossReason reason;
        lock (_lock)
        {
            _pool.Remove(info);
            lostJob = info.CurrentJobId;
            lostExecution = info.CurrentExecutionId;
            reason = info.ExitReason ?? WorkerLossReason.ProcessExited;
            info.CurrentJobId = null;
            info.CurrentExecutionId = null;
        }

        _logger.LogInformation("Worker {Pid} exited (reason: {Reason})", info.Pid, reason);
        if (lostJob is not null)
        {
            WorkerLostJob?.Invoke(new WorkerLostJob(info.Pid, lostJob, lostExecution ?? "", reason));
        }
        info.Process.Dispose();
        ReplenishPool();
    }

    private async Task ReadWorkerOutputAsync(WorkerProcessInfo info)
    {
        try
        {
            // Read until EOF rather than checking HasExited, so final lines are not lost
            string? line;
            while ((line = await info.Process.StandardOutput.ReadLineAsync()) is not null)
            {
                if (WorkerProtocol.TryDecodeMessage(line, out var message))
                {
                    HandleWorkerMessage(info, message);
                }
                else
                {
                    _logger.LogDebug("[worker {Pid}] {Line}", info.Pid, line);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error reading output from worker {Pid}", info.Pid);
        }
    }

    private async Task DrainStdErrAsync(WorkerProcessInfo info)
    {
        // Prevent the child from blocking on a full stderr pipe
        try
        {
            string? line;
            while ((line = await info.Process.StandardError.ReadLineAsync()) is not null)
            {
                _logger.LogWarning("[worker {Pid}] {Line}", info.Pid, line);
            }
        }
        catch { /* process gone */ }
    }

    private void HandleWorkerMessage(WorkerProcessInfo info, WorkerMessage message)
    {
        WorkerJobResult? completed = null;
        lock (_lock)
        {
            switch (message.Type)
            {
                case WorkerProtocol.MsgReady:
                    // Don't let a late "Ready" overwrite an assignment the worker has not acknowledged yet
                    if (info.Status != StatusAssigned) info.Status = StatusIdle;
                    break;

                case WorkerProtocol.MsgJobStarted when message.JobId is not null:
                    info.CurrentJobId = message.JobId;
                    info.Status = StatusRunning;
                    info.JobStartedUtc = _time.GetUtcNow().UtcDateTime;
                    info.Progress = 0;
                    break;

                case WorkerProtocol.MsgProgress:
                    if (message.Progress is { } p && message.JobId == info.CurrentJobId) info.Progress = p;
                    break;

                case WorkerProtocol.MsgJobFinished:
                case WorkerProtocol.MsgJobFailed:
                    if (message.JobId is not null && message.JobId == info.CurrentJobId)
                    {
                        completed = new WorkerJobResult(info.Pid, message.JobId, message.Type == WorkerProtocol.MsgJobFinished, message.Error);
                        info.CurrentJobId = null;
                        info.CurrentExecutionId = null;
                        info.JobStartedUtc = null;
                        info.Progress = 0;
                        info.Status = StatusIdle;
                    }
                    else if (message.JobId is not null)
                    {
                        // e.g. "worker busy" rejection for a job that was never started
                        completed = new WorkerJobResult(info.Pid, message.JobId, false, message.Error);
                    }
                    break;

                case WorkerProtocol.MsgExiting:
                    info.Status = StatusExiting;
                    break;
            }
        }

        if (completed is not null) JobCompleted?.Invoke(completed);
    }

    public int? TryReserveIdleWorker()
    {
        lock (_lock)
        {
            var info = _pool.FirstOrDefault(w => w.Status == StatusIdle && !w.Process.HasExited);
            if (info is null) return null;
            info.Status = StatusAssigned;
            return info.Pid;
        }
    }

    public bool AssignJob(int pid, string jobId, string executionId)
    {
        lock (_lock)
        {
            var info = _pool.FirstOrDefault(w => w.Pid == pid);
            if (info is null) return false;
            try
            {
                info.CurrentJobId = jobId;
                info.CurrentExecutionId = executionId;
                // Record start time at assignment so a worker that never acknowledges still times out
                info.JobStartedUtc = _time.GetUtcNow().UtcDateTime;
                WriteCommand(info, WorkerCommand.StartJob(jobId, executionId));
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send job {JobId} to worker {Pid}", jobId, pid);
                info.CurrentJobId = null;
                info.CurrentExecutionId = null;
                info.JobStartedUtc = null;
                return false;
            }
        }
    }

    public void ReleaseReservation(int pid)
    {
        lock (_lock)
        {
            var info = _pool.FirstOrDefault(w => w.Pid == pid);
            if (info is not null && info.Status == StatusAssigned && info.CurrentJobId is null)
            {
                info.Status = StatusIdle;
            }
        }
    }

    public bool CancelJob(int pid, string jobId, string executionId)
    {
        lock (_lock)
        {
            var info = _pool.FirstOrDefault(w => w.Pid == pid);
            if (info is null || info.CurrentExecutionId != executionId) return false;
            try
            {
                WriteCommand(info, WorkerCommand.CancelJob(jobId, executionId));
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send cancel to worker {Pid}", pid);
                return false;
            }
        }
    }

    public bool KillWorker(int pid, string? jobId, WorkerLossReason reason)
    {
        lock (_lock)
        {
            var info = _pool.FirstOrDefault(w => w.Pid == pid);
            if (info is null) return false;
            if (!string.IsNullOrEmpty(jobId) && info.CurrentJobId != jobId) return false;
            try
            {
                info.ExitReason = reason;
                info.Process.Kill(entireProcessTree: true);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to kill worker {Pid}", pid);
                return false;
            }
        }
    }

    /// <summary>Kills workers whose current job has been running longer than <paramref name="timeout"/>.</summary>
    public IReadOnlyList<WorkerSnapshot> KillTimedOutWorkers(TimeSpan timeout)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var victims = GetPoolSnapshot()
            .Where(w => w.CurrentJobId is not null && w.JobStartedUtc is { } start && now - start > timeout)
            .ToList();

        foreach (var v in victims)
        {
            _logger.LogWarning("Worker {Pid} exceeded job timeout ({Timeout}) on job {JobId}; killing.", v.ProcessId, timeout, v.CurrentJobId);
            KillWorker(v.ProcessId, v.CurrentJobId, WorkerLossReason.JobTimeout);
        }
        return victims;
    }

    public void Scale(int poolSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(poolSize, 1);
        List<WorkerProcessInfo> surplusIdle;
        lock (_lock)
        {
            _targetPoolSize = poolSize;
            var surplus = _pool.Count - poolSize;
            surplusIdle = surplus > 0
                ? _pool.Where(w => w.Status == StatusIdle).Take(surplus).ToList()
                : new List<WorkerProcessInfo>();
            foreach (var w in surplusIdle)
            {
                // Mark so it cannot be reserved while shutting down
                w.Status = StatusExiting;
            }
        }

        foreach (var w in surplusIdle)
        {
            try { WriteCommand(w, WorkerCommand.Terminate); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to terminate surplus worker {Pid}", w.Pid); }
        }
        _logger.LogInformation("Pool scaled to {Size} (terminating {Count} idle workers)", poolSize, surplusIdle.Count);

        ReplenishPool();
    }

    public IReadOnlyList<WorkerSnapshot> GetPoolSnapshot()
    {
        lock (_lock)
        {
            return _pool.Select(w => new WorkerSnapshot(w.Pid, w.CurrentJobId, w.CurrentExecutionId, w.Status, w.JobStartedUtc, w.Progress)).ToList();
        }
    }

    private static void WriteCommand(WorkerProcessInfo info, WorkerCommand command)
    {
        info.Process.StandardInput.WriteLine(WorkerProtocol.Encode(command));
        info.Process.StandardInput.Flush();
    }

    public void Dispose()
    {
        _stopping = true;
        List<WorkerProcessInfo> workers;
        lock (_lock) workers = _pool.ToList();
        foreach (var w in workers)
        {
            try
            {
                WriteCommand(w, WorkerCommand.Terminate);
                if (!w.Process.WaitForExit(3000)) w.Process.Kill(true);
            }
            catch { /* already exited */ }
        }
    }

    private sealed class WorkerProcessInfo
    {
        public Process Process { get; }
        public int Pid { get; }
        public string? CurrentJobId { get; set; }
        public string? CurrentExecutionId { get; set; }
        public string Status { get; set; } = StatusIdle;
        public DateTime? JobStartedUtc { get; set; }
        public int Progress { get; set; }
        public WorkerLossReason? ExitReason { get; set; }

        public WorkerProcessInfo(Process process)
        {
            Process = process;
            Pid = process.Id;
        }
    }
}
