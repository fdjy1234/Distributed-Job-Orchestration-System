namespace SkiJobControl.Core.Models;

public class Job
{
    public string JobId { get; set; } = string.Empty;

    /// <summary>Logical job type used by the Worker to route the payload to a handler (e.g. "sync", "report").</summary>
    public string JobType { get; set; } = string.Empty;

    public string Payload { get; set; } = string.Empty;

    public JobStatus Status { get; set; } = JobStatus.Pending;

    /// <summary>Higher value is dequeued first.</summary>
    public int Priority { get; set; }

    /// <summary>Job is not eligible for dequeue before this time (null = immediately).</summary>
    public DateTime? ScheduledAtUtc { get; set; }

    public string? WorkerId { get; set; }

    /// <summary>While <see cref="JobStatus.Processing"/>, the job returns to <see cref="JobStatus.Pending"/> once this lease expires.</summary>
    public DateTime? LeaseExpireUtc { get; set; }

    public int RetryCount { get; set; }

    public int MaxRetries { get; set; } = 3;

    public string? LastError { get; set; }

    public DateTime UpdateTimeUtc { get; set; } = DateTime.UtcNow;

    public bool IsDue(DateTime nowUtc) => ScheduledAtUtc is null || ScheduledAtUtc <= nowUtc;

    public bool IsLeaseExpired(DateTime nowUtc) =>
        Status == JobStatus.Processing && LeaseExpireUtc is { } expire && expire <= nowUtc;
}
