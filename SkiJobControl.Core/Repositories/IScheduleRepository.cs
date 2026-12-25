using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

public interface IScheduleRepository
{
    /// <summary>All schedules, ordered by id.</summary>
    Task<IReadOnlyList<JobSchedule>> ListAsync(CancellationToken ct = default);

    Task<JobSchedule?> GetAsync(string scheduleId, CancellationToken ct = default);

    /// <summary>Creates the schedule, or replaces it but keeps the stored <see cref="JobSchedule.LastJobId"/>.</summary>
    Task SaveAsync(JobSchedule schedule, CancellationToken ct = default);

    /// <summary>Returns false when it does not exist. Jobs it has queued stay.</summary>
    Task<bool> DeleteAsync(string scheduleId, CancellationToken ct = default);

    /// <summary>
    /// Moves an enabled schedule from the run at <paramref name="run"/> to the one at <paramref name="next"/>. Returns false,
    /// changing nothing, if it is no longer waiting for <paramref name="run"/>, e.g. because another Console was faster.
    /// </summary>
    /// <param name="jobId">The job queued for this run; null, when it was skipped, keeps the previous one.</param>
    Task<bool> AdvanceAsync(string scheduleId, DateTime run, DateTime next, string? jobId, CancellationToken ct = default);
}
