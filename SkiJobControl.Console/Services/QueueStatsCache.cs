using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Services;

/// <summary>
/// Counting jobs reads the whole table. Every open browser asks for the counts every few seconds and <c>/health</c> is
/// anonymous, so they all share one query.
/// </summary>
public sealed class QueueStatsCache(IJobRepository repository, TimeProvider time)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(3);

    private readonly object _lock = new();
    private Task<QueueStats>? _query;
    private long _startedAt;

    public Task<QueueStats> GetAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            // A failure is shared as well: an unreachable store must not get one attempt per request.
            if (_query is null || (_query.IsCompleted && time.GetElapsedTime(_startedAt) >= MaxAge))
            {
                _startedAt = time.GetTimestamp();
                _query = QueryAsync();
            }
            return _query.WaitAsync(ct); // a caller that gives up does not cancel the query for the others
        }
    }

    /// <summary>Makes the next caller see a change the Console has just made.</summary>
    public void Invalidate()
    {
        lock (_lock) _query = null;
    }

    private async Task<QueueStats> QueryAsync() => await repository.GetQueueStatsAsync(CancellationToken.None);
}
