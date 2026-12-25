using Microsoft.AspNetCore.SignalR;
using SkiJobControl.Console.Hubs;
using SkiJobControl.Core.Models;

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

/// <summary>Pushes events to open browsers and stores them for those opened later.</summary>
public sealed class SignalRSystemEventLog : ISystemEventLog
{
    private readonly IHubContext<NodeHub> _hub;
    private readonly SystemEventWriter _writer;
    private readonly TimeProvider _time;
    private readonly ILogger<SignalRSystemEventLog> _logger;

    public SignalRSystemEventLog(IHubContext<NodeHub> hub, SystemEventWriter writer, TimeProvider time, ILogger<SignalRSystemEventLog> logger)
    {
        _hub = hub;
        _writer = writer;
        _time = time;
        _logger = logger;
    }

    public async Task WriteAsync(SystemEventLevel level, string message, CancellationToken ct = default)
    {
        var evt = new SystemEvent(level.ToString().ToLowerInvariant(), message, _time.GetLocalNow());
        _writer.Enqueue(new SystemEventRecord { Level = evt.Level, Message = message, TimestampUtc = evt.Timestamp.UtcDateTime });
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
