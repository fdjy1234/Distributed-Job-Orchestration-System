using Microsoft.AspNetCore.SignalR;
using SkiJobControl.Console.Hubs;
using SkiJobControl.Protos;

namespace SkiJobControl.Console.Services;

/// <summary>Pushes node events to UI clients. Abstracted so the gRPC service can be tested without SignalR.</summary>
public interface INodeStatusBroadcaster
{
    Task NodeStatusUpdatedAsync(NodeStatus status, CancellationToken ct = default);
    Task NodeDisconnectedAsync(string nodeId, CancellationToken ct = default);
}

public sealed class SignalRNodeStatusBroadcaster : INodeStatusBroadcaster
{
    private readonly IHubContext<NodeHub> _hub;

    public SignalRNodeStatusBroadcaster(IHubContext<NodeHub> hub) => _hub = hub;

    public Task NodeStatusUpdatedAsync(NodeStatus status, CancellationToken ct = default)
    {
        // Clients subscribe either to everything (dashboard) or to a single node (detail view);
        // sending to both groups avoids broadcasting to connections that did not ask for it.
        return Task.WhenAll(
            _hub.Clients.Group(NodeHub.AllNodesGroup).SendAsync("UpdateNodeStatus", status, ct),
            _hub.Clients.Group(NodeHub.NodeGroup(status.NodeId)).SendAsync("UpdateNodeStatus", status, ct));
    }

    public Task NodeDisconnectedAsync(string nodeId, CancellationToken ct = default)
    {
        return Task.WhenAll(
            _hub.Clients.Group(NodeHub.AllNodesGroup).SendAsync("NodeDisconnected", nodeId, ct),
            _hub.Clients.Group(NodeHub.NodeGroup(nodeId)).SendAsync("NodeDisconnected", nodeId, ct));
    }
}
