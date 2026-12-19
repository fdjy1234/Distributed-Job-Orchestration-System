namespace SkiJobControl.Host;

/// <summary>Operator-controlled node flags shared between the dispatcher and the Console session.</summary>
public sealed class NodeControlState
{
    private volatile bool _paused;
    private volatile bool _draining;

    public bool Paused => _paused;
    public bool Draining => _draining;

    /// <summary>True when the node should not take new jobs.</summary>
    public bool AcceptsJobs => !_paused && !_draining;

    public void Pause() => _paused = true;

    public void Resume()
    {
        _paused = false;
        _draining = false;
    }

    public void Drain() => _draining = true;
}
