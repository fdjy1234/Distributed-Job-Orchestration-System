using System.Collections.Concurrent;

namespace SkiJobControl.Console.Services;

/// <summary>
/// Remembers the last reported state of every worker so the system event log only records changes.
/// Singleton: gRPC services are transient, and the stale-node sweeper must be able to clear a node.
/// </summary>
public sealed class WorkerStateTracker
{
    private readonly ConcurrentDictionary<(string NodeId, int ProcessId), string> _states = new();

    /// <summary>Records <paramref name="state"/> and returns true when it differs from the last one seen.</summary>
    public bool HasChanged(string nodeId, int processId, string state)
    {
        var key = (nodeId, processId);
        if (_states.TryGetValue(key, out var previous) && previous == state) return false;
        _states[key] = state;
        return true;
    }

    /// <summary>Drops every worker of a node, so a reconnect logs its workers again.</summary>
    public void Forget(string nodeId)
    {
        foreach (var key in _states.Keys.Where(k => k.NodeId == nodeId))
        {
            _states.TryRemove(key, out _);
        }
    }
}
