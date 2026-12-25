using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

/// <summary>Events in a JSON file, for development and tests. Keeps the newest <see cref="MaxEvents"/>, as every change rewrites the file.</summary>
public sealed class FileSystemEventStore(string filePath) : ISystemEventStore
{
    public const int MaxEvents = 1000;

    private readonly JsonFileStore<SystemEventRecord> _store = new(filePath, () => []); // oldest first

    public Task AppendAsync(IReadOnlyList<SystemEventRecord> events, CancellationToken ct = default) =>
        _store.RunAsync(all =>
        {
            all.AddRange(events);
            if (all.Count > MaxEvents) all.RemoveRange(0, all.Count - MaxEvents);
            return (true, true);
        });

    public Task<IReadOnlyList<SystemEventRecord>> ListAsync(int take, CancellationToken ct = default) =>
        _store.RunAsync<IReadOnlyList<SystemEventRecord>>(all => (all.AsEnumerable().Reverse().Take(take).ToList(), false));

    public Task<int> DeleteAsync(DateTime beforeUtc, int limit, CancellationToken ct = default) =>
        _store.RunAsync(all =>
        {
            var left = limit;
            var deleted = all.RemoveAll(e => e.TimestampUtc < beforeUtc && left-- > 0);
            return (deleted, deleted > 0);
        });
}
