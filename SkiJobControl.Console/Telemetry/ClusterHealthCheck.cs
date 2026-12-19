using Microsoft.Extensions.Diagnostics.HealthChecks;
using SkiJobControl.Console.Services;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Telemetry;

/// <summary>Degraded when no Host node is connected; Unhealthy when the job store is unreachable.</summary>
public sealed class ClusterHealthCheck : IHealthCheck
{
    private readonly NodeSessionManager _sessions;
    private readonly IJobRepository _repository;

    public ClusterHealthCheck(NodeSessionManager sessions, IJobRepository repository)
    {
        _sessions = sessions;
        _repository = repository;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        QueueStats stats;
        try
        {
            stats = await _repository.GetQueueStatsAsync(ct);
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Job repository unreachable", ex);
        }

        var data = new Dictionary<string, object>
        {
            ["nodes"] = _sessions.Count,
            ["pending"] = stats.Pending,
            ["processing"] = stats.Processing,
            ["failed"] = stats.Failed
        };

        return _sessions.Count == 0
            ? HealthCheckResult.Degraded("No Host nodes connected", data: data)
            : HealthCheckResult.Healthy($"{_sessions.Count} node(s) connected", data);
    }
}
