using SkiJobControl.Core.Models;

namespace SkiJobControl.Worker.Handlers;

public sealed record JobContext(Job Job, IProgress<int> Progress);

public interface IJobHandler
{
    Task ExecuteAsync(JobContext context, CancellationToken ct);
}

/// <summary>Routes a job to its handler by <see cref="Job.JobType"/> (case-insensitive).</summary>
public sealed class JobHandlerRegistry
{
    private readonly Dictionary<string, IJobHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);
    private IJobHandler? _fallback;

    public JobHandlerRegistry Register(string jobType, IJobHandler handler)
    {
        _handlers[jobType] = handler;
        return this;
    }

    public JobHandlerRegistry WithFallback(IJobHandler handler)
    {
        _fallback = handler;
        return this;
    }

    public IJobHandler? Resolve(string? jobType)
    {
        if (!string.IsNullOrEmpty(jobType) && _handlers.TryGetValue(jobType, out var h)) return h;
        return _fallback;
    }
}
