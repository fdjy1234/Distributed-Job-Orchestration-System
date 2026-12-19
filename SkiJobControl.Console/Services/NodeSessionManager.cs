using System.Collections.Concurrent;
using Grpc.Core;
using SkiJobControl.Protos;

namespace SkiJobControl.Console.Services;

public sealed record NodeInfo(string NodeId, string Peer, DateTimeOffset ConnectedAtUtc, DateTimeOffset LastSeenUtc, NodeStatus? LastStatus);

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
    }

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly TimeProvider _time;

    public NodeSessionManager(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Registers a node session. Returns the peer of a session that was replaced, if any (used to detect impersonation / duplicate ids).</summary>
    public string? Register(string nodeId, IServerStreamWriter<ControlCommand> writer, string peer = "unknown")
    {
        var now = _time.GetUtcNow();
        var session = new Session { Writer = writer, Peer = peer, ConnectedAtUtc = now, LastSeenUtc = now };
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
            Unregister(nodeId, session.Writer);
            return false;
        }
        finally
        {
            session.WriteLock.Release();
        }
    }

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

    /// <summary>Removes and returns ids of nodes that have not sent a status within <paramref name="timeout"/>.</summary>
    public IReadOnlyList<string> RemoveStaleNodes(TimeSpan timeout)
    {
        var cutoff = _time.GetUtcNow() - timeout;
        var stale = new List<string>();
        foreach (var kv in _sessions)
        {
            if (kv.Value.LastSeenUtc < cutoff && _sessions.TryRemove(kv))
            {
                stale.Add(kv.Key);
            }
        }
        return stale;
    }
}
