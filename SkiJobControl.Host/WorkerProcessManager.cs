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
    /// <summary>The process runs but has not reported Ready yet, so it gets no job.</summary>
    public const string StatusStarting = "Starting";
    public const string StatusIdle = "Idle";
    public const string StatusAssigned = "Assigned";
    public const string StatusRunning = "Running";
    public const string StatusExiting = "Exiting";

    /// <summary>A worker that has not reported Ready by then is killed.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    /// <summary>How long a worker may take to stop its job after Terminate before it is killed.</summary>
    private static readonly TimeSpan TerminateGrace = TimeSpan.FromSeconds(5);
    private const int MaxRestartDelaySeconds = 30;

    private readonly WorkerLaunchOptions _launch;
    private readonly ILogger<WorkerProcessManager> _logger;
    private readonly TimeProvider _time;
    private readonly List<WorkerProcessInfo> _pool = new();
    private readonly object _lock = new();
    private int _targetPoolSize;
    private volatile bool _stopping;
    private int _exitsInProgress;   // removed from the pool, but WorkerLostJob has not been raised yet
    private int _startFailures;     // consecutive; reset by the next worker that reports Ready
    private ITimer? _restartTimer;  // not null while backing off: no worker is started until it fires

    public event Action<WorkerLostJob>? WorkerLostJob;
    public event Action<WorkerJobResult>? JobCompleted;
    public event Action? WorkerIdle;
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
            while (_pool.Count < _targetPoolSize && !_stopping && _restartTimer is null)
            {
                if (!StartNewWorker()) ScheduleRestart();
            }
        }
        PoolChanged?.Invoke();
    }

    /// <summary>
    /// Backs off 1s, 2s, 4s ... 30s before the pool is filled again. Failures during a back-off belong to the same
    /// round (e.g. every worker of the pool crashed at once) and do not extend it. Must be called while holding _lock.
    /// </summary>
    private void ScheduleRestart()
    {
        if (_stopping || _restartTimer is not null) return;

        var delay = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, _startFailures), MaxRestartDelaySeconds));
        _startFailures++;
        _logger.LogError("Worker start failed {Failures} time(s) in a row; next attempt in {Delay}s", _startFailures, delay.TotalSeconds);
        _restartTimer = _time.CreateTimer(_ => EndBackoff(), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void EndBackoff()
    {
        lock (_lock)
        {
            _restartTimer?.Dispose();
            _restartTimer = null;
        }
        ReplenishPool();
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

        var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start()) return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start worker '{Worker}'", _launch.FileName);
            process.Dispose();
            return false;
        }

        var info = new WorkerProcessInfo(process, _time.GetUtcNow().UtcDateTime);
        _pool.Add(info);
        // Take the readers now: the Process is disposed as soon as it exits, which must not cut off its last lines.
        var (stdout, stderr) = (process.StandardOutput, process.StandardError);
        _ = Task.Run(() => ReadWorkerOutputAsync(info, stdout));
        _ = Task.Run(() => DrainStdErrAsync(info, stderr));
        _logger.LogInformation("Started worker {Pid}", info.Pid);

        // Enabled last: also raises Exited when the process is already gone, which would be missed if nobody listened yet.
        process.Exited += (_, _) => HandleWorkerExit(info);
        process.EnableRaisingEvents = true;
        return true;
    }

    private void HandleWorkerExit(WorkerProcessInfo info)
    {
        string? lostJob, lostExecution;
        WorkerLossReason reason;
        TimeSpan? duration;
        lock (_lock)
        {
            _pool.Remove(info);
            _exitsInProgress++;
            lostJob = info.CurrentJobId;
            lostExecution = info.CurrentExecutionId;
            duration = JobDuration(info);
            reason = info.ExitReason ?? (_stopping && info.TerminateRequested ? WorkerLossReason.HostStopping : WorkerLossReason.ProcessExited);
            info.CurrentJobId = null;
            info.CurrentExecutionId = null;

            // A worker that dies while running a job is replaced at once; the job's own retry limit bounds that loop.
            // Any other unexpected exit would repeat forever, so it backs off.
            if (lostJob is null && reason == WorkerLossReason.ProcessExited && !info.TerminateRequested) ScheduleRestart();
        }

        _logger.LogInformation("Worker {Pid} exited (reason: {Reason}, exit code: {ExitCode})", info.Pid, reason, info.Process.ExitCode);
        if (lostJob is not null)
        {
            WorkerLostJob?.Invoke(new WorkerLostJob(info.Pid, lostJob, lostExecution ?? "", reason, duration));
        }
        lock (_lock) _exitsInProgress--;
        info.Process.Dispose();
        ReplenishPool();
    }

    private TimeSpan? JobDuration(WorkerProcessInfo info) => _time.GetUtcNow().UtcDateTime - info.JobStartedUtc;

    private async Task ReadWorkerOutputAsync(WorkerProcessInfo info, StreamReader stdout)
    {
        try
        {
            // Read until EOF rather than checking HasExited, so final lines are not lost
            string? line;
            while ((line = await stdout.ReadLineAsync()) is not null)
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

    private async Task DrainStdErrAsync(WorkerProcessInfo info, StreamReader stderr)
    {
        // Prevent the child from blocking on a full stderr pipe
        try
        {
            string? line;
            while ((line = await stderr.ReadLineAsync()) is not null)
            {
                _logger.LogWarning("[worker {Pid}] {Line}", info.Pid, line);
            }
        }
        catch { /* process gone */ }
    }

    private void HandleWorkerMessage(WorkerProcessInfo info, WorkerMessage message)
    {
        WorkerJobResult? completed = null;
        var idle = false;
        lock (_lock)
        {
            switch (message.Type)
            {
                case WorkerProtocol.MsgReady:
                    info.Ready = true;
                    _startFailures = 0;
                    // Scale may already have asked it to exit
                    if (info.Status == StatusStarting) info.Status = StatusIdle;
                    idle = true;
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
                        var succeeded = message.Type == WorkerProtocol.MsgJobFinished;
                        completed = new WorkerJobResult(info.Pid, message.JobId, succeeded, message.Error, JobDuration(info),
                            Released: !succeeded && _stopping && info.TerminateRequested);
                        info.CurrentJobId = null;
                        info.CurrentExecutionId = null;
                        info.JobStartedUtc = null;
                        info.Progress = 0;
                        info.Status = StatusIdle;
                        idle = true;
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
        if (idle) WorkerIdle?.Invoke();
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

    public bool AssignJob(int pid, string jobId, string executionId, TimeSpan? timeout)
    {
        lock (_lock)
        {
            var info = _pool.FirstOrDefault(w => w.Pid == pid);
            if (info is null) return false;
            try
            {
                info.CurrentJobId = jobId;
                info.CurrentExecutionId = executionId;
                info.JobTimeout = timeout;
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

    /// <summary>Kills workers whose current job has been running longer than its own timeout, or else <paramref name="timeout"/>.</summary>
    public IReadOnlyList<WorkerSnapshot> KillTimedOutWorkers(TimeSpan timeout)
    {
        KillWorkersThatDidNotStart();

        var now = _time.GetUtcNow().UtcDateTime;
        var victims = GetPoolSnapshot()
            .Where(w => w.CurrentJobId is not null && w.JobStartedUtc is { } start && now - start > (w.JobTimeout ?? timeout))
            .ToList();

        foreach (var v in victims)
        {
            _logger.LogWarning("Worker {Pid} exceeded job timeout ({Timeout}) on job {JobId}; killing.", v.ProcessId, v.JobTimeout ?? timeout, v.CurrentJobId);
            KillWorker(v.ProcessId, v.CurrentJobId, WorkerLossReason.JobTimeout);
        }
        return victims;
    }

    private void KillWorkersThatDidNotStart()
    {
        List<int> stuck;
        lock (_lock)
        {
            var deadline = _time.GetUtcNow().UtcDateTime - StartTimeout;
            stuck = _pool.Where(w => !w.Ready && w.StartedUtc < deadline).Select(w => w.Pid).ToList();
        }
        foreach (var pid in stuck)
        {
            _logger.LogWarning("Worker {Pid} did not report Ready within {Timeout}; killing.", pid, StartTimeout);
            KillWorker(pid, null, WorkerLossReason.ProcessExited);
        }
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
                ? _pool.Where(w => w.Status is StatusStarting or StatusIdle).Take(surplus).ToList()
                : new List<WorkerProcessInfo>();
            foreach (var w in surplusIdle)
            {
                // Mark so it cannot be reserved while shutting down
                w.Status = StatusExiting;
                w.TerminateRequested = true;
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
            return _pool.Select(w => new WorkerSnapshot(w.Pid, w.CurrentJobId, w.CurrentExecutionId, w.Status, w.JobStartedUtc, w.Progress, w.JobTimeout)).ToList();
        }
    }

    private static void WriteCommand(WorkerProcessInfo info, WorkerCommand command)
    {
        info.Process.StandardInput.WriteLine(WorkerProtocol.Encode(command));
        info.Process.StandardInput.Flush();
    }

    /// <summary>
    /// Stops replacing workers and waits up to <paramref name="drain"/> for running jobs to finish. Workers that are still
    /// busy are told to give their job back, and killed if they do not. Every WorkerLostJob event has been raised on return.
    /// </summary>
    public async Task ShutdownAsync(TimeSpan drain)
    {
        _stopping = true;
        var busy = BusyWorkers();
        if (busy.Count > 0) _logger.LogInformation("Stopping: waiting up to {Drain} for {Count} running job(s)", drain, busy.Count);
        if (await WaitUntilAsync(() => BusyWorkers().Count == 0, drain)) return;

        foreach (var w in BusyWorkers())
        {
            _logger.LogWarning("Job {JobId} on worker {Pid} did not finish in time; returning it to the queue.", w.CurrentJobId, w.Pid);
            lock (_lock) w.TerminateRequested = true;
            try { WriteCommand(w, WorkerCommand.Terminate); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to terminate worker {Pid}", w.Pid); }
        }
        if (await WaitUntilAsync(() => BusyWorkers().Count == 0, TerminateGrace)) return;

        foreach (var w in BusyWorkers()) KillWorker(w.Pid, null, WorkerLossReason.HostStopping);
        await WaitUntilAsync(() => BusyWorkers().Count == 0, TerminateGrace);
    }

    private List<WorkerProcessInfo> BusyWorkers()
    {
        lock (_lock) return _pool.Where(w => w.CurrentJobId is not null).ToList();
    }

    private async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var start = _time.GetTimestamp();
        while (true)
        {
            bool settled;
            lock (_lock) settled = _exitsInProgress == 0 && condition();
            if (settled) return true;
            if (_time.GetElapsedTime(start) >= timeout) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(50), _time);
        }
    }

    public void Dispose()
    {
        _stopping = true;
        List<WorkerProcessInfo> workers;
        lock (_lock)
        {
            _restartTimer?.Dispose();
            workers = _pool.ToList();
        }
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
        public string Status { get; set; } = StatusStarting;
        public DateTime StartedUtc { get; }
        public bool Ready { get; set; }
        public bool TerminateRequested { get; set; }
        public DateTime? JobStartedUtc { get; set; }
        public TimeSpan? JobTimeout { get; set; }
        public int Progress { get; set; }
        public WorkerLossReason? ExitReason { get; set; }

        public WorkerProcessInfo(Process process, DateTime startedUtc)
        {
            StartedUtc = startedUtc;
            Process = process;
            Pid = process.Id;
        }
    }
}
