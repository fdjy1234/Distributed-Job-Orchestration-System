using System.ComponentModel.DataAnnotations;
using SkiJobControl.Console.Auth;

namespace SkiJobControl.Console.Options;

/// <summary>Bound from the <c>Console</c> configuration section.</summary>
public sealed class ConsoleOptions
{
    public const string SectionName = "Console";

    /// <summary>HTTP/1.1 port for the Web UI, REST API and SignalR.</summary>
    [Range(1, 65535)]
    public int HttpPort { get; set; } = 5249;

    /// <summary>HTTP/2 port for gRPC (h2c unless <see cref="CertificatePath"/> is set).</summary>
    [Range(1, 65535)]
    public int GrpcPort { get; set; } = 5250;

    /// <summary>Optional PFX certificate; when set both endpoints use TLS.</summary>
    public string? CertificatePath { get; set; }

    public string? CertificatePassword { get; set; }

    /// <summary>A node not heard from for this long is considered disconnected and removed.</summary>
    [Range(5, 3600)]
    public int StaleNodeTimeoutSeconds { get; set; } = 15;

    /// <summary>How long a control request waits for the Host to report what it did with the command.</summary>
    [Range(1, 60)]
    public int CommandTimeoutSeconds { get; set; } = 5;

    /// <summary>How often the queue depth reported by <c>/metrics</c> is read from the job store.</summary>
    [Range(1, 3600)]
    public int QueueMetricsIntervalSeconds { get; set; } = 15;

    /// <summary>Succeeded and Failed jobs, and system events, are deleted this many days after their last update; 0 keeps them forever.</summary>
    [Range(0, 3650)]
    public int JobRetentionDays { get; set; } = 30;

    /// <summary>
    /// Addresses (<c>10.0.0.5</c>) or networks (<c>10.0.0.0/24</c>) of load balancers whose <c>X-Forwarded-For</c> is believed.
    /// Without it every client behind a load balancer shares one rate limit and one address in the audit log.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = [];

    public TimeSpan CommandTimeout => TimeSpan.FromSeconds(CommandTimeoutSeconds);
    public TimeSpan StaleNodeTimeout => TimeSpan.FromSeconds(StaleNodeTimeoutSeconds);
}

/// <summary>Bound from the <c>Security</c> configuration section. The keys may change while the Console runs, see <see cref="ApiKeys"/>.</summary>
public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    /// <summary>
    /// Shared secret required on REST (<c>X-Api-Key</c>), SignalR (<c>access_token</c>) and gRPC (<c>x-api-key</c>).
    /// Grants every role; prefer <see cref="Keys"/> where people and Hosts should not share one secret.
    /// When this and <see cref="Keys"/> are empty, authentication is disabled (development only; a warning is logged).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>Audit name of whoever uses <see cref="ApiKey"/>.</summary>
    public const string SharedKeyName = "operator";

    /// <summary>One key per person, tool or group of Hosts, each limited to a role.</summary>
    public List<ApiKeyEntry> Keys { get; set; } = [];

    public bool IsEnabled => !string.IsNullOrWhiteSpace(ApiKey) || Keys.Count > 0;

    /// <summary>
    /// Outside the Development environment the Console refuses to start without <see cref="ApiKey"/>
    /// (or <see cref="Keys"/>) unless this is explicitly set (e.g. behind an authenticating reverse proxy).
    /// </summary>
    public bool AllowAnonymous { get; set; }

    /// <summary>Requests per minute per client IP for REST endpoints (0 disables rate limiting).</summary>
    [Range(0, 100_000)]
    public int RateLimitPerMinute { get; set; } = 300;

    /// <summary>Minimum key length enforced when a key is configured.</summary>
    public const int MinApiKeyLength = 16;
}

/// <summary>An entry of <c>Security:Keys</c>. Checked at startup by <see cref="SecurityStartupValidator"/>.</summary>
public sealed class ApiKeyEntry
{
    /// <summary>Recorded in the audit log for everything done with this key.</summary>
    public string Name { get; set; } = "";

    public string Key { get; set; } = "";

    /// <summary>
    /// Name of an <see cref="ApiKeyRole"/>. A string because the configuration binder silently drops list entries
    /// it cannot convert, so a typo would go unnoticed.
    /// </summary>
    public string? Role { get; set; }

    /// <summary>The role, or null if <see cref="Role"/> does not name one.</summary>
    public ApiKeyRole? ParsedRole =>
        Enum.GetValues<ApiKeyRole>().Cast<ApiKeyRole?>().FirstOrDefault(r => string.Equals(r.ToString(), Role?.Trim(), StringComparison.OrdinalIgnoreCase));
}
