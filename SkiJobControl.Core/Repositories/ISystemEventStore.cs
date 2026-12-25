using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

public interface ISystemEventStore
{
    Task AppendAsync(IReadOnlyList<SystemEventRecord> events, CancellationToken ct = default);

    /// <summary>The newest events, newest first.</summary>
    Task<IReadOnlyList<SystemEventRecord>> ListAsync(int take, CancellationToken ct = default);

    /// <summary>Deletes up to <paramref name="limit"/> events older than <paramref name="beforeUtc"/>. Returns how many.</summary>
    Task<int> DeleteAsync(DateTime beforeUtc, int limit, CancellationToken ct = default);
}
