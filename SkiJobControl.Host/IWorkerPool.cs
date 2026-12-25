namespace SkiJobControl.Host;

public enum WorkerLossReason
{
    ProcessExited,
    JobTimeout,
    OperatorTerminated,
    HostStopping
}

public sealed record WorkerSnapshot(
    int ProcessId,
    string? CurrentJobId,
    string? CurrentExecutionId,
    string Status,
    DateTime? JobStartedUtc,
    int Progress,
    TimeSpan? JobTimeout = null)
{
    public bool IsBusy => Status is WorkerProcessManager.StatusRunning or WorkerProcessManager.StatusAssigned;
}

/// <param name="Duration">Time since the job was assigned or, once the worker confirmed it, started.</param>
public sealed record WorkerLostJob(int ProcessId, string JobId, string ExecutionId, WorkerLossReason Reason, TimeSpan? Duration = null);

/// <param name="Duration">Null if the worker never started the job.</param>
/// <param name="Released">Not a failure: the worker gave the job back because the Host is stopping.</param>
public sealed record WorkerJobResult(int ProcessId, string JobId, bool Succeeded, string? Error, TimeSpan? Duration = null, bool Released = false);

/// <summary>Abstraction over <see cref="WorkerProcessManager"/> so the dispatcher and maintenance loops can be unit tested.</summary>
public interface IWorkerPool
{
    int TargetPoolSize { get; }

    /// <summary>Atomically reserves an idle worker so the same worker cannot be handed two jobs. Returns the pid, or null.</summary>
    int? TryReserveIdleWorker();

    /// <param name="timeout">The job's own timeout; null uses the one given to <see cref="KillTimedOutWorkers"/>.</param>
    bool AssignJob(int pid, string jobId, string executionId, TimeSpan? timeout);

    void ReleaseReservation(int pid);

    /// <summary>Kills a worker. If jobId is given, only kills when the worker is still running that job.</summary>
    bool KillWorker(int pid, string? jobId, WorkerLossReason reason);

    /// <summary>
    /// Kills workers whose current job has been running longer than its own timeout, or else <paramref name="timeout"/>, and returns them.
    /// Also kills workers that never became ready.
    /// </summary>
    IReadOnlyList<WorkerSnapshot> KillTimedOutWorkers(TimeSpan timeout);

    /// <summary>Asks the worker to cancel its current job cooperatively. Ignored if the worker has moved on to another execution.</summary>
    bool CancelJob(int pid, string jobId, string executionId);

    void Scale(int poolSize);

    IReadOnlyList<WorkerSnapshot> GetPoolSnapshot();

    /// <summary>Raised when a worker exits while it still owned a job.</summary>
    event Action<WorkerLostJob>? WorkerLostJob;

    /// <summary>Raised when a worker has become ready, or has finished its job, and can take the next one.</summary>
    event Action? WorkerIdle;

    /// <summary>Raised when a worker reports JobFinished / JobFailed.</summary>
    event Action<WorkerJobResult>? JobCompleted;
}
