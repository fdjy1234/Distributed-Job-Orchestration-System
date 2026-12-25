using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SkiJobControl.Console.Auth;
using SkiJobControl.Console.Services;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Controllers;

[ApiController]
[Authorize(Policies.View)]
[Route("api/schedules")]
public class SchedulesController(
    IScheduleRepository schedules, IJobRepository jobs, QueueStatsCache stats, AuditLogger audit, ISystemEventLog events, TimeProvider time) : ControllerBase
{
    /// <summary>Leaves room in a 128-character job id for the time of the run.</summary>
    private const string IdPattern = "^[A-Za-z0-9][A-Za-z0-9_.:-]{0,99}$";

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<JobSchedule>>> List(CancellationToken ct) => Ok(await schedules.ListAsync(ct));

    /// <summary>Create or replace a schedule.</summary>
    [HttpPut("{scheduleId}")]
    [Authorize(Policies.Operate)]
    public async Task<ActionResult<JobSchedule>> Save(
        [RegularExpression(IdPattern, ErrorMessage = "Must be 1-100 characters: letters, digits, '_', '.', ':' or '-', starting with a letter or digit.")] string scheduleId,
        [FromBody] ScheduleRequest request, CancellationToken ct)
    {
        var schedule = new JobSchedule
        {
            ScheduleId = scheduleId,
            Cron = request.Cron!.Trim(),
            TimeZone = string.IsNullOrWhiteSpace(request.TimeZone) ? "UTC" : request.TimeZone.Trim(),
            JobType = request.JobType!.Trim(),
            Payload = string.IsNullOrWhiteSpace(request.Payload) ? "{}" : request.Payload,
            Priority = request.Priority,
            MaxRetries = request.MaxRetries ?? 3,
            TimeoutSeconds = request.TimeoutSeconds,
            Enabled = request.Enabled
        };
        try { schedule.NextRunUtc = CronSchedule.Next(schedule.Cron, schedule.TimeZone, time.GetUtcNow().UtcDateTime); }
        catch (ArgumentException ex) { return Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid schedule", detail: ex.Message); }

        await schedules.SaveAsync(schedule, ct);
        audit.Record("schedule.save", scheduleId, "accepted",
            $"cron='{schedule.Cron}' zone={schedule.TimeZone} type={schedule.JobType} enabled={schedule.Enabled}");
        return Ok(await schedules.GetAsync(scheduleId, ct));
    }

    /// <summary>Delete a schedule. Jobs it has queued stay.</summary>
    [HttpDelete("{scheduleId}")]
    [Authorize(Policies.Operate)]
    public async Task<IActionResult> Delete(string scheduleId, CancellationToken ct)
    {
        if (!Identifiers.IsValid(scheduleId)) return NotFound();
        var deleted = await schedules.DeleteAsync(scheduleId, ct);
        audit.Record("schedule.delete", scheduleId, deleted ? "accepted" : "not_found");
        return deleted ? NoContent() : NotFound();
    }

    /// <summary>Queue the schedule's job now, in addition to its regular runs.</summary>
    [HttpPost("{scheduleId}/run")]
    [Authorize(Policies.Operate)]
    public async Task<ActionResult<Job>> Run(string scheduleId, CancellationToken ct)
    {
        if (!Identifiers.IsValid(scheduleId) || await schedules.GetAsync(scheduleId, ct) is not { } schedule) return NotFound();

        var job = JobScheduler.CreateJob(schedule, $"{scheduleId}_manual_{time.GetUtcNow():yyyyMMddHHmmss}");
        try { await jobs.EnqueueJobAsync(job, ct); }
        catch (InvalidOperationException)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "Job already exists", detail: $"Job {job.JobId} already exists.");
        }
        stats.Invalidate();
        audit.Record("schedule.run", scheduleId, "accepted", $"job={job.JobId}");
        await events.WriteAsync(SystemEventLevel.Info, $"Schedule {scheduleId} run by an operator: {job.JobId}", ct);
        return CreatedAtAction(nameof(JobsController.Get), "Jobs", new { jobId = job.JobId }, job);
    }
}

public sealed record ScheduleRequest : IValidatableObject
{
    /// <summary>minute hour day-of-month month day-of-week, e.g. <c>30 2 * * MON-FRI</c>.</summary>
    [Required, StringLength(100)]
    public string? Cron { get; init; }

    /// <summary>IANA name; UTC when omitted.</summary>
    [StringLength(64)]
    public string? TimeZone { get; init; }

    [Required(ErrorMessage = "JobType is required."), StringLength(64)]
    [RegularExpression(JobRules.TypePattern, ErrorMessage = JobRules.TypeMessage)]
    public string? JobType { get; init; }

    [StringLength(JobRules.MaxPayloadLength)]
    public string? Payload { get; init; }

    [Range(-1000, 1000)]
    public int Priority { get; init; }

    [Range(0, 20)]
    public int? MaxRetries { get; init; }

    [Range(1, JobRules.MaxTimeoutSeconds)]
    public int? TimeoutSeconds { get; init; }

    public bool Enabled { get; init; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (JobRules.ValidatePayload(Payload) is { } problem) yield return problem;
    }
}
