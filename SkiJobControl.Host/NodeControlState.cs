namespace SkiJobControl.Host;

/// <summary>Operator-controlled node flags shared between the dispatcher and the Console session.</summary>
public sealed class NodeControlState
{
    private volatile bool _paused;
    private volatile bool _draining;
    private volatile bool _stopping;

    public bool Paused => _paused;
    public bool Draining => _draining || _stopping;

    /// <summary>The Host process is shutting down. Unlike a drain, an operator cannot undo it.</summary>
    public bool Stopping => _stopping;

    /// <summary>True when the node should not take new jobs.</summary>
    public bool AcceptsJobs => !_paused && !Draining;

    public void Pause() => _paused = true;

    public void Resume()
    {
        _paused = false;
        _draining = false;
    }

    public void Drain() => _draining = true;

    public void Stop() => _stopping = true;
}
