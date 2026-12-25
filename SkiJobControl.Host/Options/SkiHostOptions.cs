using System.ComponentModel.DataAnnotations;

namespace SkiJobControl.Host.Options;

/// <summary>Bound from the <c>Host</c> configuration section.</summary>
public sealed class SkiHostOptions : IValidatableObject
{
    public const string SectionName = "Host";

    /// <summary>Path to the Worker executable (or to <c>dotnet</c> when <see cref="WorkerArguments"/> points at a dll).</summary>
    public string WorkerPath { get; set; } = "SkiJobControl.Worker.exe";

    public string? WorkerArguments { get; set; }

    [Range(1, 256)]
    public int MinPoolSize { get; set; } = 2;

    /// <summary>gRPC (HTTP/2) endpoint of the Console.</summary>
    [Required]
    public string ConsoleUrl { get; set; } = "http://localhost:5250";

    /// <summary>Shared secret sent as <c>x-api-key</c> metadata. Must match <c>Security:ApiKey</c> on the Console.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Optional stable node id; defaults to machine name + random suffix.</summary>
    [RegularExpression("^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}$", ErrorMessage = "NodeId must start with a letter/digit and contain only letters, digits, '_', '.', ':' or '-' (max 128).")]
    public string? NodeId { get; set; }

    /// <summary>Only run jobs of these types (case-insensitive), e.g. because the others need software this machine lacks; empty runs any.</summary>
    public List<string> JobTypes { get; set; } = [];

    /// <summary>For jobs that do not bring their own timeout.</summary>
    [Range(1, 86400)]
    public int JobTimeoutSeconds { get; set; } = 300;

    [Range(5, 3600)]
    public int LeaseSeconds { get; set; } = 60;

    [Range(1, 1800)]
    public int LeaseRenewIntervalSeconds { get; set; } = 20;

    [Range(5, 3600)]
    public int ReclaimIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// How long a stopping Host waits for running jobs to finish before it returns them to the queue.
    /// Whatever stops the Host (docker, systemd, Kubernetes) must allow about 15 seconds more than this.
    /// </summary>
    [Range(0, 3600)]
    public int ShutdownDrainSeconds { get; set; } = 30;

    [Range(100, 60000)]
    public int PollIntervalMs { get; set; } = 3000;

    [Range(500, 60000)]
    public int StatusIntervalMs { get; set; } = 2000;

    /// <summary>Port that serves <c>/metrics</c> in Prometheus format; 0 turns it off. Hosts on one machine need different ports.</summary>
    [Range(0, 65535)]
    public int MetricsPort { get; set; }

    /// <summary>Address or host name to serve metrics on; <c>+</c> means every network interface.</summary>
    [Required]
    public string MetricsHost { get; set; } = "localhost";

    /// <summary>
    /// How long a stopping Host stays for Prometheus to fetch what was counted since its last scrape, at most.
    /// Must be longer than the scrape interval. A Host that nobody scrapes, or without news, does not wait.
    /// </summary>
    [Range(0, 300)]
    public int MetricsFinalScrapeSeconds { get; set; } = 20;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // Room for one failed renewal; otherwise a healthy job can lose its lease and run twice.
        if (LeaseRenewIntervalSeconds * 2 > LeaseSeconds)
        {
            yield return new ValidationResult(
                $"Host:LeaseRenewIntervalSeconds ({LeaseRenewIntervalSeconds}) must be at most half of Host:LeaseSeconds ({LeaseSeconds}).",
                [nameof(LeaseRenewIntervalSeconds), nameof(LeaseSeconds)]);
        }
    }

    public TimeSpan JobTimeout => TimeSpan.FromSeconds(JobTimeoutSeconds);
    public TimeSpan Lease => TimeSpan.FromSeconds(LeaseSeconds);
    public TimeSpan LeaseRenewInterval => TimeSpan.FromSeconds(LeaseRenewIntervalSeconds);
    public TimeSpan ReclaimInterval => TimeSpan.FromSeconds(ReclaimIntervalSeconds);
    public TimeSpan ShutdownDrain => TimeSpan.FromSeconds(ShutdownDrainSeconds);
    public TimeSpan PollInterval => TimeSpan.FromMilliseconds(PollIntervalMs);
    public TimeSpan StatusInterval => TimeSpan.FromMilliseconds(StatusIntervalMs);
}
