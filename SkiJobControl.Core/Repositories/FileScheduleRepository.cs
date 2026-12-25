using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

/// <summary>Schedules in a JSON file, for development and tests.</summary>
public sealed class FileScheduleRepository(string filePath) : IScheduleRepository
{
    private readonly JsonFileStore<JobSchedule> _store = new(filePath, () => []);

    public Task<IReadOnlyList<JobSchedule>> ListAsync(CancellationToken ct = default) =>
        _store.RunAsync<IReadOnlyList<JobSchedule>>(all => (all.OrderBy(s => s.ScheduleId, StringComparer.Ordinal).ToList(), false));

    public Task<JobSchedule?> GetAsync(string scheduleId, CancellationToken ct = default) =>
        _store.RunAsync(all => (all.Find(s => s.ScheduleId == scheduleId), false));

    public Task SaveAsync(JobSchedule schedule, CancellationToken ct = default) =>
        _store.RunAsync(all =>
        {
            schedule.LastJobId = all.Find(s => s.ScheduleId == schedule.ScheduleId)?.LastJobId;
            all.RemoveAll(s => s.ScheduleId == schedule.ScheduleId);
            all.Add(schedule);
            return (true, true);
        });

    public Task<bool> DeleteAsync(string scheduleId, CancellationToken ct = default) =>
        _store.RunAsync(all =>
        {
            var deleted = all.RemoveAll(s => s.ScheduleId == scheduleId) > 0;
            return (deleted, deleted);
        });

    public Task<bool> AdvanceAsync(string scheduleId, DateTime run, DateTime next, string? jobId, CancellationToken ct = default) =>
        _store.RunAsync(all =>
        {
            if (all.Find(s => s.ScheduleId == scheduleId && s.Enabled && s.NextRunUtc == run) is not { } schedule) return (false, false);
            schedule.NextRunUtc = next;
            schedule.LastJobId = jobId ?? schedule.LastJobId;
            return (true, true);
        });
}
