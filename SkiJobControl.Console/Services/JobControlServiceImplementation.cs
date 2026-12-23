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
        // Cancelled by the client going away, or by NodeSessionManager when it declares this stream dead
        // (stale node, or a command write failed); the closer then records which.
        using var closer = new SessionCloser(context.CancellationToken);
        bool ClosedByConsole() => closer.Reason is not null && !context.CancellationToken.IsCancellationRequested;

        try
        {
            await foreach (var status in requestStream.ReadAllAsync(closer.Token))
            {
                if (string.IsNullOrWhiteSpace(status.NodeId)) continue;

                if (nodeId is null)
                {
                    if (!Identifiers.IsValid(status.NodeId))
                    {
                        throw new RpcException(new Status(StatusCode.InvalidArgument, "NodeId: " + Identifiers.ErrorMessage));
                    }
                    nodeId = status.NodeId;
                    var replacedPeer = _sessionManager.Register(nodeId, responseStream, context.Peer, closer);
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

                // Taken out first: results are for whoever sent the command, not part of the node's lasting status.
                var results = status.CommandResults.ToList();
                status.CommandResults.Clear();
                _sessionManager.UpdateStatus(nodeId, status);
                await ReportCommandResultsAsync(nodeId, results, closer.Token);
                // A status read just before the session was dropped must not reach the UI.
                closer.Token.ThrowIfCancellationRequested();
                _metrics.StatusUpdates.Add(1);
                await _broadcaster.NodeStatusUpdatedAsync(status, closer.Token);
                await LogWorkerChangesAsync(status, closer.Token);
            }
            _logger.LogInformation("Node {NodeId} closed its stream.", nodeId);
        }
        catch (OperationCanceledException) when (ClosedByConsole())
        {
            // The node is already unregistered (the finally block below tells the UI if the sweeper did not).
            // End the call with an error so the Host sees the stream fail and reconnects through its backoff path.
            var detail = closer.Reason == SessionCloseReason.Stale
                ? "no status received within the stale timeout"
                : "a command could not be written to the stream";
            _logger.LogWarning("Closed session of node {NodeId}: {Detail}.", nodeId, detail);
            throw new RpcException(new Status(StatusCode.Unavailable, $"Session closed by Console: {detail}. Reconnect."));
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
            else if (nodeId is not null && closer.Reason == SessionCloseReason.CommandWriteFailed
                     && !_sessionManager.TryGetNode(nodeId, out _))
            {
                // SendCommandAsync dropped the node; nobody else reports it. (A stale node is reported by the sweeper.)
                // Checked whatever ended the call: the client may also have gone away by now.
                // Skipped if the Host has already reconnected, so the new session is not shown as gone.
                await _broadcaster.NodeDisconnectedAsync(nodeId);
                await _events.WriteAsync(SystemEventLevel.Warn, $"Node disconnected (command write failed): {nodeId}");
                _workerStates.Forget(nodeId);
            }
        }
    }

    private async Task ReportCommandResultsAsync(string nodeId, List<CommandResult> results, CancellationToken ct)
    {
        foreach (var result in results)
        {
            if (_sessionManager.TryCompleteCommand(nodeId, result)) continue;

            // The request gave up waiting; the operator was told the command is unconfirmed.
            await _events.WriteAsync(
                result.Applied ? SystemEventLevel.Info : SystemEventLevel.Warn,
                $"Late reply from {nodeId}: command {result.CommandId} " + (result.Applied ? "applied" : $"rejected: {result.Message}"),
                ct);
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
