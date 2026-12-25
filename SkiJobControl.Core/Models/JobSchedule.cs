namespace SkiJobControl.Core.Models;

/// <summary>Queues a job again and again at the times of a cron expression.</summary>
public sealed class JobSchedule
{
    public string ScheduleId { get; set; } = "";

    /// <summary>Five fields: minute, hour, day of month, month, day of week.</summary>
    public string Cron { get; set; } = "";

    /// <summary>IANA time zone in which <see cref="Cron"/> is meant, e.g. <c>Asia/Taipei</c>.</summary>
    public string TimeZone { get; set; } = "UTC";

    public string JobType { get; set; } = "";
    public string Payload { get; set; } = "{}";
    public int Priority { get; set; }
    public int MaxRetries { get; set; } = 3;
    public int? TimeoutSeconds { get; set; }
    public bool Enabled { get; set; } = true;

    public DateTime NextRunUtc { get; set; }

    /// <summary>The job queued last by the schedule itself; the next run is skipped while it is unfinished.</summary>
    public string? LastJobId { get; set; }
}
