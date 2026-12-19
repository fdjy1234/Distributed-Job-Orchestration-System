using Microsoft.Extensions.Options;
using SkiJobControl.Console.Options;

namespace SkiJobControl.Console.Services;

/// <summary>
/// Removes nodes whose gRPC stream is still technically open but which stopped sending status
/// (half-open TCP connections, frozen hosts) and notifies UI clients.
/// </summary>
public sealed class StaleSessionSweeper : BackgroundService
{
    private readonly NodeSessionManager _sessions;
    private readonly INodeStatusBroadcaster _broadcaster;
    private readonly ISystemEventLog _events;
    private readonly WorkerStateTracker _workerStates;
    private readonly ConsoleOptions _options;
    private readonly ILogger<StaleSessionSweeper> _logger;

    public StaleSessionSweeper(
        NodeSessionManager sessions,
        INodeStatusBroadcaster broadcaster,
        ISystemEventLog events,
        WorkerStateTracker workerStates,
        IOptions<ConsoleOptions> options,
        ILogger<StaleSessionSweeper> logger)
    {
        _sessions = sessions;
        _broadcaster = broadcaster;
        _events = events;
        _workerStates = workerStates;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.StaleNodeTimeoutSeconds / 3.0));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await SweepOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task SweepOnceAsync(CancellationToken ct)
    {
        foreach (var nodeId in _sessions.RemoveStaleNodes(_options.StaleNodeTimeout))
        {
            _logger.LogWarning("Node {NodeId} is stale (no status for {Timeout}); removed.", nodeId, _options.StaleNodeTimeout);
            try { await _broadcaster.NodeDisconnectedAsync(nodeId, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to broadcast disconnect for {NodeId}", nodeId); }

            // The gRPC session's own cleanup will find the node already unregistered, so it is cleared here.
            _workerStates.Forget(nodeId);
            await _events.WriteAsync(SystemEventLevel.Warn,
                $"Node timed out (no status for {_options.StaleNodeTimeoutSeconds}s), removed: {nodeId}", ct);
        }
    }
}
