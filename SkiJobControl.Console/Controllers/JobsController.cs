using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SkiJobControl.Console.Auth;
using SkiJobControl.Console.Services;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Controllers;

[ApiController]
[Authorize(Policies.View)]
[Route("api/jobs")]
public class JobsController : ControllerBase
{
    private readonly IJobRepository _repository;
    private readonly AuditLogger _audit;
    private readonly ISystemEventLog _events;
    private readonly TimeProvider _time;
    private readonly QueueStatsCache _stats;

    public JobsController(IJobRepository repository, AuditLogger audit, ISystemEventLog events, TimeProvider time, QueueStatsCache stats)
    {
        _repository = repository;
        _audit = audit;
        _events = events;
        _time = time;
        _stats = stats;
    }

    /// <summary>Queue depth per status, at most <see cref="QueueStatsCache.MaxAge"/> old.</summary>
    [HttpGet("stats")]
    public async Task<ActionResult<QueueStats>> GetStats(CancellationToken ct) => Ok(await _stats.GetAsync(ct));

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
    [Authorize(Policies.Operate)]
    public async Task<ActionResult<Job>> Enqueue([FromBody] EnqueueJobRequest request, CancellationToken ct)
    {
        var job = new Job
        {
            JobId = string.IsNullOrWhiteSpace(request.JobId) ? $"JOB_{Guid.NewGuid():N}"[..20].ToUpperInvariant() : request.JobId.Trim(),
            JobType = request.JobType!.Trim(), // [Required]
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
        _stats.Invalidate();
        _audit.Record("job.enqueue", job.JobId, "accepted", $"type={job.JobType} priority={job.Priority}");
        await _events.WriteAsync(SystemEventLevel.Info, $"Job queued: {job.JobId} (type={job.JobType})", ct);
        return CreatedAtAction(nameof(Get), new { jobId = job.JobId }, job);
    }

    /// <summary>Enqueue a batch of simulated jobs, for demos and load testing.</summary>
    [HttpPost("mock")]
    [Authorize(Policies.Operate)]
    public async Task<ActionResult<MockJobsResult>> EnqueueMock([FromBody] MockJobsRequest request, CancellationToken ct)
    {
        var prefix = string.IsNullOrWhiteSpace(request.Prefix) ? "SIM" : request.Prefix.Trim().ToUpperInvariant();
        var jobType = string.IsNullOrWhiteSpace(request.JobType) ? "simulation" : request.JobType.Trim();
        var batch = _time.GetUtcNow().ToString("yyyyMMddHHmmss");

        var jobIds = new List<string>(request.Count);
        for (int i = 1; i <= request.Count; i++)
        {
            var job = new Job
            {
                JobId = $"{prefix}_{batch}_{i:D3}",
                JobType = jobType,
                Payload = $"{{\"durationMs\":{request.DurationMs},\"steps\":5,\"batch\":\"{prefix}\",\"seq\":{i}}}"
            };
            try
            {
                await _repository.EnqueueJobAsync(job, ct);
                jobIds.Add(job.JobId);
            }
            catch (InvalidOperationException)
            {
                // Same prefix submitted twice within one second; skip the duplicates.
            }
        }

        _stats.Invalidate();
        _audit.Record("job.enqueue_mock", prefix, "accepted", $"count={jobIds.Count} type={jobType}");
        await _events.WriteAsync(SystemEventLevel.Info, $"Mock jobs queued: {jobIds.Count} (prefix={prefix}, type={jobType})", ct);
        return Ok(new MockJobsResult(jobIds.Count, prefix, jobType, jobIds));
    }

    /// <summary>Re-queue a failed job with a fresh retry budget.</summary>
    [HttpPost("{jobId}/retry")]
    [Authorize(Policies.Operate)]
    public async Task<IActionResult> Retry(string jobId, CancellationToken ct)
    {
        if (!Identifiers.IsValid(jobId)) return NotFound();
        if (await _repository.RequeueFailedJobAsync(jobId, ct))
        {
            _stats.Invalidate();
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

public sealed record MockJobsRequest
{
    [Range(1, 200)]
    public int Count { get; init; } = 10;

    [StringLength(16)]
    [RegularExpression("^[A-Za-z0-9]*$", ErrorMessage = "Prefix may contain letters and digits only.")]
    public string? Prefix { get; init; } = "SIM";

    [StringLength(64)]
    [RegularExpression("^[A-Za-z0-9_.-]*$", ErrorMessage = "JobType may contain letters, digits, '_', '.' and '-'.")]
    public string? JobType { get; init; } = "simulation";

    /// <summary>Simulated run time of each job.</summary>
    [Range(0, 600_000)]
    public int DurationMs { get; init; } = 5000;
}

public sealed record MockJobsResult(int Queued, string Prefix, string JobType, IReadOnlyList<string> JobIds);

public sealed record EnqueueJobRequest : IValidatableObject
{
    public const int MaxPayloadLength = 64 * 1024;

    /// <summary>Optional; generated when omitted.</summary>
    [RegularExpression(Identifiers.Pattern, ErrorMessage = Identifiers.ErrorMessage)]
    public string? JobId { get; init; }

    /// <summary>Selects the job handler; blank is rejected because no handler could run the job.</summary>
    [Required(ErrorMessage = "JobType is required.")]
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
