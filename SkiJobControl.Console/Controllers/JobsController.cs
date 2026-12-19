using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SkiJobControl.Console.Services;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Controllers;

[ApiController]
[Authorize]
[Route("api/jobs")]
public class JobsController : ControllerBase
{
    private readonly IJobRepository _repository;
    private readonly AuditLogger _audit;

    public JobsController(IJobRepository repository, AuditLogger audit)
    {
        _repository = repository;
        _audit = audit;
    }

    /// <summary>Queue depth per status.</summary>
    [HttpGet("stats")]
    public async Task<ActionResult<QueueStats>> GetStats(CancellationToken ct) => Ok(await _repository.GetQueueStatsAsync(ct));

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Job>>> List(
        [FromQuery] JobStatus? status,
        [FromQuery, Range(1, 1000)] int take = 100,
        CancellationToken ct = default)
        => Ok(await _repository.ListJobsAsync(status, take, ct));

    [HttpGet("{jobId}")]
    public async Task<ActionResult<Job>> Get(string jobId, CancellationToken ct)
    {
        if (!Identifiers.IsValid(jobId)) return NotFound();
        return await _repository.GetJobByIdAsync(jobId, ct) is { } job ? Ok(job) : NotFound();
    }

    /// <summary>Enqueue a new job.</summary>
    [HttpPost]
    public async Task<ActionResult<Job>> Enqueue([FromBody] EnqueueJobRequest request, CancellationToken ct)
    {
        var job = new Job
        {
            JobId = string.IsNullOrWhiteSpace(request.JobId) ? $"JOB_{Guid.NewGuid():N}"[..20].ToUpperInvariant() : request.JobId.Trim(),
            JobType = request.JobType?.Trim() ?? "",
            Payload = string.IsNullOrWhiteSpace(request.Payload) ? "{}" : request.Payload,
            Priority = request.Priority,
            ScheduledAtUtc = request.ScheduledAtUtc?.UtcDateTime,
            MaxRetries = request.MaxRetries ?? 3
        };
        try
        {
            await _repository.EnqueueJobAsync(job, ct);
        }
        catch (InvalidOperationException)
        {
            _audit.Record("job.enqueue", job.JobId, "conflict");
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "Job already exists", detail: $"Job {job.JobId} already exists.");
        }
        _audit.Record("job.enqueue", job.JobId, "accepted", $"type={job.JobType} priority={job.Priority}");
        return CreatedAtAction(nameof(Get), new { jobId = job.JobId }, job);
    }

    /// <summary>Re-queue a failed job with a fresh retry budget.</summary>
    [HttpPost("{jobId}/retry")]
    public async Task<IActionResult> Retry(string jobId, CancellationToken ct)
    {
        if (!Identifiers.IsValid(jobId)) return NotFound();
        if (await _repository.RequeueFailedJobAsync(jobId, ct))
        {
            _audit.Record("job.retry", jobId, "accepted");
            return NoContent();
        }

        var job = await _repository.GetJobByIdAsync(jobId, ct);
        _audit.Record("job.retry", jobId, job is null ? "not_found" : "conflict");
        return job is null
            ? NotFound()
            : Problem(statusCode: StatusCodes.Status409Conflict, title: "Job is not failed",
                detail: $"Job is {job.Status}; only Failed jobs can be retried.");
    }
}

public sealed record EnqueueJobRequest : IValidatableObject
{
    public const int MaxPayloadLength = 64 * 1024;

    /// <summary>Optional; generated when omitted.</summary>
    [RegularExpression(Identifiers.Pattern, ErrorMessage = Identifiers.ErrorMessage)]
    public string? JobId { get; init; }

    [StringLength(64)]
    [RegularExpression("^[A-Za-z0-9_.-]*$", ErrorMessage = "JobType may contain letters, digits, '_', '.' and '-'.")]
    public string? JobType { get; init; }

    /// <summary>JSON document passed to the job handler.</summary>
    [StringLength(MaxPayloadLength)]
    public string? Payload { get; init; }

    [Range(-1000, 1000)]
    public int Priority { get; init; }

    public DateTimeOffset? ScheduledAtUtc { get; init; }

    [Range(0, 20)]
    public int? MaxRetries { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Payload)) yield break;

        bool valid;
        try
        {
            using var _ = JsonDocument.Parse(Payload, new JsonDocumentOptions { MaxDepth = 32 });
            valid = true;
        }
        catch (JsonException)
        {
            valid = false;
        }
        if (!valid) yield return new ValidationResult("Payload must be a valid JSON document.", [nameof(Payload)]);
    }
}
