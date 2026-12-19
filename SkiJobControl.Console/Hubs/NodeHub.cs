using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace SkiJobControl.Console.Hubs;

[Authorize]
public class NodeHub : Hub
{
    public const string AllNodesGroup = "nodes:all";
    public static string NodeGroup(string nodeId) => "node:" + nodeId;

    /// <summary>Dashboard view: receive updates for every node.</summary>
    public Task SubscribeToAll() => Groups.AddToGroupAsync(Context.ConnectionId, AllNodesGroup);

    public Task UnsubscribeFromAll() => Groups.RemoveFromGroupAsync(Context.ConnectionId, AllNodesGroup);

    /// <summary>Detail view: receive updates for one node only.</summary>
    public Task SubscribeToNode(string nodeId) => Groups.AddToGroupAsync(Context.ConnectionId, NodeGroup(nodeId));

    public Task UnsubscribeFromNode(string nodeId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, NodeGroup(nodeId));
}
