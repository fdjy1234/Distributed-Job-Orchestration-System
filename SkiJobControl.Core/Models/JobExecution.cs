namespace SkiJobControl.Core.Models;

public enum ExecutionOutcome
{
    Succeeded,
    /// <summary>The handler failed, or its worker died or ran into the timeout.</summary>
    Failed,
    /// <summary>Killed by an operator.</summary>
    Terminated,
    /// <summary>Given back to the queue because the Host was stopping.</summary>
    Released,
    /// <summary>The Host stopped renewing the lease, e.g. because it crashed.</summary>
    LeaseExpired
}

/// <summary>One attempt to run a job.</summary>
public sealed class JobExecution
{
    public string ExecutionId { get; set; } = "";
    public string WorkerId { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    /// <summary>Null, like <see cref="Outcome"/>, while it is running.</summary>
    public DateTime? FinishedUtc { get; set; }
    public ExecutionOutcome? Outcome { get; set; }
    public string? Error { get; set; }
}
