using System.Collections.Concurrent;
using Grpc.Core;
using SkiJobControl.Protos;

namespace SkiJobControl.Console.Services;

public sealed record NodeInfo(string NodeId, string Peer, DateTimeOffset ConnectedAtUtc, DateTimeOffset LastSeenUtc, NodeStatus? LastStatus);

public enum CommandOutcome
{
    /// <summary>The Host carried out the command.</summary>
    Applied,
    /// <summary>The Host refused the command or could not carry it out.</summary>
    Rejected,
    /// <summary>The command was sent but no result came back in time. It may still take effect.</summary>
    Unconfirmed,
    NodeNotFound,
}

/// <summary>Why the Console ended a node's gRPC stream on its own.</summary>
public enum SessionCloseReason
{
    /// <summary>No status within the stale timeout; <see cref="StaleSessionSweeper"/> broadcasts, logs and clears worker states.</summary>
    Stale,
    /// <summary>A command could not be written to the stream; the gRPC call broadcasts, logs and clears worker states.</summary>
    CommandWriteFailed,
}

/// <summary>
/// Lets <see cref="NodeSessionManager"/> end a gRPC call it has dropped, and tells the call why.
/// Owned and disposed by the call; read with <see cref="Token"/>.
/// </summary>
public sealed class SessionCloser : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private int _reason = -1;

    /// <param name="callToken">Cancelled when the client goes away; <see cref="Token"/> is cancelled then too.</param>
    public SessionCloser(CancellationToken callToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(callToken);
    }

    public CancellationToken Token => _cts.Token;

    /// <summary>Set when the Console closed the session; null if it did not (the client went away or the call is still open).</summary>
    public SessionCloseReason? Reason => Volatile.Read(ref _reason) is var r and >= 0 ? (SessionCloseReason)r : null;

    /// <summary>Records the reason (the first one wins) before cancelling, so the call sees it once its read is cancelled.</summary>
    public void Close(SessionCloseReason reason)
    {
        Interlocked.CompareExchange(ref _reason, (int)reason, -1);
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { /* the call has already ended */ }
    }

    public void Dispose() => _cts.Dispose();
}

public class NodeSessionManager
{
    private sealed class Session
    {
        public required IServerStreamWriter<ControlCommand> Writer { get; init; }
        public required string Peer { get; init; }
        public required DateTimeOffset ConnectedAtUtc { get; init; }
        // IServerStreamWriter does not support concurrent WriteAsync calls
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public NodeStatus? LastStatus { get; set; }
        public DateTimeOffset LastSeenUtc { get; set; }
        /// <summary>Owned by the gRPC call; closed here to end a stream the Console has declared dead.</summary>
        public SessionCloser? Closer { get; init; }

        public void Close(SessionCloseReason reason) => Closer?.Close(reason);
    }

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, (string NodeId, TaskCompletionSource<CommandResult> Reply)> _pendingCommands = new();
    private readonly TimeProvider _time;

    public NodeSessionManager(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Registers a node session. Returns the peer of a session that was replaced, if any (used to detect impersonation / duplicate ids).</summary>
    /// <param name="closer">
    /// Closed when the session is dropped as stale (see <see cref="RemoveStaleNodes"/>) or because a command write failed
    /// (see <see cref="SendCommandAsync"/>), with the reason recorded on it.
    /// The gRPC call should read with its token so it ends and the Host reconnects. The caller owns and disposes it.
    /// </param>
    public string? Register(string nodeId, IServerStreamWriter<ControlCommand> writer, string peer = "unknown", SessionCloser? closer = null)
    {
        var now = _time.GetUtcNow();
        var session = new Session { Writer = writer, Peer = peer, ConnectedAtUtc = now, LastSeenUtc = now, Closer = closer };
        string? replacedPeer = null;
        _sessions.AddOrUpdate(nodeId, session, (_, old) =>
        {
            replacedPeer = old.Peer;
            return session;
        });
        return replacedPeer;
    }

    /// <summary>Removes the node. If a writer is given, only removes it if it still owns the session (avoids removing a reconnected session).</summary>
    public bool Unregister(string nodeId, IServerStreamWriter<ControlCommand>? writer = null)
    {
        if (writer is null) return _sessions.TryRemove(nodeId, out _);

        return _sessions.TryGetValue(nodeId, out var s)
               && ReferenceEquals(s.Writer, writer)
               && _sessions.TryRemove(new KeyValuePair<string, Session>(nodeId, s));
    }

    public void UpdateStatus(string nodeId, NodeStatus status)
    {
        if (_sessions.TryGetValue(nodeId, out var s))
        {
            s.LastStatus = status;
            s.LastSeenUtc = _time.GetUtcNow();
        }
    }

    public async Task<bool> SendCommandAsync(string nodeId, ControlCommand command, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(nodeId, out var session)) return false;

        await session.WriteLock.WaitAsync(ct);
        try
        {
            await session.Writer.WriteAsync(command, ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // The stream is broken: drop the node and end its call, so the Host reconnects with a fresh session
            // instead of streaming status nobody tracks. The call tells the UI and the event log.
            if (Unregister(nodeId, session.Writer)) session.Close(SessionCloseReason.CommandWriteFailed);
            return false;
        }
        finally
        {
            session.WriteLock.Release();
        }
    }

    /// <summary>Sends a command and waits for the Host to report what it did with it.</summary>
    /// <param name="ct">Only cancels sending: once a command is out, its outcome is awaited so it can be recorded.</param>
    public async Task<(CommandOutcome Outcome, string Message)> ExecuteCommandAsync(
        string nodeId, ControlCommand command, TimeSpan timeout, CancellationToken ct = default)
    {
        var reply = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCommands[command.CommandId] = (nodeId, reply); // before sending: the reply can be faster than we are
        try
        {
            if (!await SendCommandAsync(nodeId, command, ct)) return (CommandOutcome.NodeNotFound, "");
            var result = await reply.Task.WaitAsync(timeout, _time, CancellationToken.None);
            return (result.Applied ? CommandOutcome.Applied : CommandOutcome.Rejected, result.Message);
        }
        catch (TimeoutException)
        {
            return (CommandOutcome.Unconfirmed, "");
        }
        finally
        {
            _pendingCommands.TryRemove(command.CommandId, out _);
        }
    }

    /// <summary>Hands a Host's result to the waiting request. Returns false if nobody waits for it (any more) from this node.</summary>
    public bool TryCompleteCommand(string nodeId, CommandResult result) =>
        _pendingCommands.TryGetValue(result.CommandId, out var pending)
        && pending.NodeId == nodeId
        && pending.Reply.TrySetResult(result);

    public IEnumerable<string> GetActiveNodes() => _sessions.Keys;

    public int Count => _sessions.Count;

    public bool TryGetNode(string nodeId, out NodeInfo info)
    {
        if (_sessions.TryGetValue(nodeId, out var s))
        {
            info = new NodeInfo(nodeId, s.Peer, s.ConnectedAtUtc, s.LastSeenUtc, s.LastStatus);
            return true;
        }
        info = default!;
        return false;
    }

    public IReadOnlyList<NodeInfo> GetNodes() =>
        _sessions.Select(kv => new NodeInfo(kv.Key, kv.Value.Peer, kv.Value.ConnectedAtUtc, kv.Value.LastSeenUtc, kv.Value.LastStatus)).ToList();

    public IReadOnlyList<NodeStatus> GetNodeStatuses() =>
        _sessions.Values.Select(s => s.LastStatus).Where(s => s is not null).Cast<NodeStatus>().ToList();

    /// <summary>
    /// Removes and returns ids of nodes that have not sent a status within <paramref name="timeout"/>,
    /// and closes their streams so a Host that resumes later reconnects instead of writing to a session nobody tracks.
    /// </summary>
    public IReadOnlyList<string> RemoveStaleNodes(TimeSpan timeout)
    {
        var cutoff = _time.GetUtcNow() - timeout;
        var stale = new List<string>();
        foreach (var kv in _sessions)
        {
            if (kv.Value.LastSeenUtc < cutoff && _sessions.TryRemove(kv))
            {
                kv.Value.Close(SessionCloseReason.Stale);
                stale.Add(kv.Key);
            }
        }
        return stale;
    }
}
