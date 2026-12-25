using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Services;

/// <summary>
/// Shares one queue count between everybody who asks within a few seconds. Counting reads the whole jobs table, and it is
/// asked for by every open browser, by the anonymous <c>/health</c> endpoint and by the metrics.
/// </summary>
public sealed class QueueStatsCache
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(5);

    private sealed record Entry(QueueStats Stats, long LoadedAt, int Version);

    private readonly IJobRepository _repository;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _loading = new(1, 1);
    private volatile Entry? _entry;
    private int _version;

    public QueueStatsCache(IJobRepository repository, TimeProvider time)
    {
        _repository = repository;
        _time = time;
    }

    /// <summary>Throws when the job store cannot be read; failures are not cached.</summary>
    public async Task<QueueStats> GetAsync(CancellationToken ct = default)
    {
        if (Current() is { } cached) return cached.Stats;

        await _loading.WaitAsync(ct);
        try
        {
            if (Current() is { } loadedMeanwhile) return loadedMeanwhile.Stats;
            var version = Volatile.Read(ref _version); // before counting: a change during the count makes it outdated
            var entry = new Entry(await _repository.GetQueueStatsAsync(ct), _time.GetTimestamp(), version);
            _entry = entry;
            return entry.Stats;
        }
        finally
        {
            _loading.Release();
        }
    }

    /// <summary>Call after this Console changed the queue, so the operator who did it sees the new numbers at once.</summary>
    public void Invalidate() => Interlocked.Increment(ref _version);

    private Entry? Current() =>
        _entry is { } e && e.Version == Volatile.Read(ref _version) && _time.GetElapsedTime(e.LoadedAt) < MaxAge ? e : null;
}
