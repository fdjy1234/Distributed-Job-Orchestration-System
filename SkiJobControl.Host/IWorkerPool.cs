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
    int Progress)
{
    public bool IsBusy => Status is WorkerProcessManager.StatusRunning or WorkerProcessManager.StatusAssigned;
}

public sealed record WorkerLostJob(int ProcessId, string JobId, string ExecutionId, WorkerLossReason Reason);

/// <param name="Duration">How long the worker ran the job; null when it never started it.</param>
public sealed record WorkerJobResult(int ProcessId, string JobId, bool Succeeded, string? Error, TimeSpan? Duration = null);

/// <summary>Abstraction over <see cref="WorkerProcessManager"/> so the dispatcher and maintenance loops can be unit tested.</summary>
public interface IWorkerPool
{
    int TargetPoolSize { get; }

    /// <summary>Atomically reserves an idle worker so the same worker cannot be handed two jobs. Returns the pid, or null.</summary>
    int? TryReserveIdleWorker();

    bool AssignJob(int pid, string jobId, string executionId);

    void ReleaseReservation(int pid);

    /// <summary>Kills a worker. If jobId is given, only kills when the worker is still running that job.</summary>
    bool KillWorker(int pid, string? jobId, WorkerLossReason reason);

    /// <summary>
    /// Kills workers whose current job has been running longer than <paramref name="timeout"/> and returns them.
    /// Also kills workers that never became ready.
    /// </summary>
    IReadOnlyList<WorkerSnapshot> KillTimedOutWorkers(TimeSpan timeout);

    /// <summary>Asks the worker to cancel its current job cooperatively. Ignored if the worker has moved on to another execution.</summary>
    bool CancelJob(int pid, string jobId, string executionId);

    void Scale(int poolSize);

    IReadOnlyList<WorkerSnapshot> GetPoolSnapshot();

    /// <summary>Raised when a worker exits while it still owned a job.</summary>
    event Action<WorkerLostJob>? WorkerLostJob;

    /// <summary>Raised when a worker reports JobFinished / JobFailed.</summary>
    event Action<WorkerJobResult>? JobCompleted;
}
