using Microsoft.AspNetCore.SignalR;
using SkiJobControl.Console.Hubs;

namespace SkiJobControl.Console.Services;

/// <summary>Operator-facing event feed shown in the Web UI's "系統事件 Log" panel.</summary>
public interface ISystemEventLog
{
    Task WriteAsync(SystemEventLevel level, string message, CancellationToken ct = default);
}

public enum SystemEventLevel
{
    Info,
    Warn,
    Error
}

/// <summary>Event sent to UI clients as <c>AppendSystemLog</c>.</summary>
public sealed record SystemEvent(string Level, string Message, DateTimeOffset Timestamp);

public sealed class SignalRSystemEventLog : ISystemEventLog
{
    private readonly IHubContext<NodeHub> _hub;
    private readonly TimeProvider _time;
    private readonly ILogger<SignalRSystemEventLog> _logger;

    public SignalRSystemEventLog(IHubContext<NodeHub> hub, TimeProvider time, ILogger<SignalRSystemEventLog> logger)
    {
        _hub = hub;
        _time = time;
        _logger = logger;
    }

    public async Task WriteAsync(SystemEventLevel level, string message, CancellationToken ct = default)
    {
        var evt = new SystemEvent(level.ToString().ToLowerInvariant(), message, _time.GetLocalNow());
        try
        {
            // Same audience as node status: dashboard clients subscribed to every node.
            await _hub.Clients.Group(NodeHub.AllNodesGroup).SendAsync("AppendSystemLog", evt, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The event feed is best effort; it must never break the gRPC session or an API call.
            _logger.LogDebug(ex, "Failed to push system event to UI clients");
        }
    }
}
