using Grpc.Core;
using SkiJobControl.Console.Telemetry;
using SkiJobControl.Protos;

namespace SkiJobControl.Console.Services;

public class JobControlServiceImplementation : JobControlService.JobControlServiceBase
{
    private readonly INodeStatusBroadcaster _broadcaster;
    private readonly ISystemEventLog _events;
    private readonly WorkerStateTracker _workerStates;
    private readonly NodeSessionManager _sessionManager;
    private readonly ConsoleMetrics _metrics;
    private readonly ILogger<JobControlServiceImplementation> _logger;

    public JobControlServiceImplementation(
        INodeStatusBroadcaster broadcaster,
        ISystemEventLog events,
        WorkerStateTracker workerStates,
        NodeSessionManager sessionManager,
        ConsoleMetrics metrics,
        ILogger<JobControlServiceImplementation> logger)
    {
        _broadcaster = broadcaster;
        _events = events;
        _workerStates = workerStates;
        _sessionManager = sessionManager;
        _metrics = metrics;
        _logger = logger;
    }

    public override async Task OpenSession(IAsyncStreamReader<NodeStatus> requestStream, IServerStreamWriter<ControlCommand> responseStream, ServerCallContext context)
    {
        string? nodeId = null;
        // Cancelled by the client going away, or by NodeSessionManager when it declares this stream dead (stale node).
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        bool ClosedByConsole() => sessionCts.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested;

        try
        {
            await foreach (var status in requestStream.ReadAllAsync(sessionCts.Token))
            {
                if (string.IsNullOrWhiteSpace(status.NodeId)) continue;

                if (nodeId is null)
                {
                    if (!Identifiers.IsValid(status.NodeId))
                    {
                        throw new RpcException(new Status(StatusCode.InvalidArgument, "NodeId: " + Identifiers.ErrorMessage));
                    }
                    nodeId = status.NodeId;
                    var replacedPeer = _sessionManager.Register(nodeId, responseStream, context.Peer, sessionCts);
                    if (replacedPeer is not null && replacedPeer != context.Peer)
                    {
                        // Legitimate on reconnect from a new port, but also what impersonation would look like.
                        _logger.LogWarning("Node {NodeId} re-registered from {Peer}; previous session was from {OldPeer}.", nodeId, context.Peer, replacedPeer);
                    }
                    _logger.LogInformation("Node {NodeId} connected from {Peer}.", nodeId, context.Peer);
                    await _events.WriteAsync(SystemEventLevel.Info, $"Node connected: {nodeId}", context.CancellationToken);
                }
                else if (status.NodeId != nodeId)
                {
                    // A stream is bound to the node id it first announced.
                    _logger.LogWarning("Stream for {NodeId} sent a status for {Other}; ignoring.", nodeId, status.NodeId);
                    continue;
                }

                _sessionManager.UpdateStatus(nodeId, status);
                // A status read just before the session was dropped must not reach the UI.
                sessionCts.Token.ThrowIfCancellationRequested();
                _metrics.StatusUpdates.Add(1);
                await _broadcaster.NodeStatusUpdatedAsync(status, sessionCts.Token);
                await LogWorkerChangesAsync(status, sessionCts.Token);
            }
            _logger.LogInformation("Node {NodeId} closed its stream.", nodeId);
        }
        catch (OperationCanceledException) when (ClosedByConsole())
        {
            // The sweeper already removed the node, told the UI, logged the timeout and cleared its worker states.
            // End the call with an error so the Host sees the stream fail and reconnects through its backoff path.
            _logger.LogWarning("Closed stale session of node {NodeId}.", nodeId);
            throw new RpcException(new Status(StatusCode.Unavailable, "Session closed by Console: no status received within the stale timeout. Reconnect."));
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Node {NodeId} disconnected (cancelled).", nodeId);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.InvalidArgument)
        {
            _logger.LogWarning("Rejected session from {Peer}: {Detail}", context.Peer, ex.Status.Detail);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in session for node {NodeId}", nodeId);
            await _events.WriteAsync(SystemEventLevel.Error, $"Session error on node {nodeId ?? "unknown"}: {ex.Message}");
        }
        finally
        {
            if (nodeId is not null && _sessionManager.Unregister(nodeId, responseStream))
            {
                await _broadcaster.NodeDisconnectedAsync(nodeId);
                await _events.WriteAsync(SystemEventLevel.Warn, $"Node disconnected: {nodeId}");
                _workerStates.Forget(nodeId);
            }
        }
    }

    private async Task LogWorkerChangesAsync(NodeStatus status, CancellationToken ct)
    {
        foreach (var worker in status.Workers)
        {
            if (!_workerStates.HasChanged(status.NodeId, worker.ProcessId, $"{worker.Status}|{worker.JobId}")) continue;

            var job = string.IsNullOrEmpty(worker.JobId) ? "N/A" : worker.JobId;
            await _events.WriteAsync(SystemEventLevel.Info, $"{status.NodeId} Worker {worker.ProcessId} => {worker.Status} (Job: {job})", ct);
        }
    }
}
