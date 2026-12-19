using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SkiJobControl.Console.Services;
using SkiJobControl.Console.Telemetry;
using SkiJobControl.Protos;

namespace SkiJobControl.Console.Controllers;

[ApiController]
[Authorize]
[Route("api/control")]
public class ControlController : ControllerBase
{
    private readonly NodeSessionManager _sessionManager;
    private readonly ConsoleMetrics _metrics;
    private readonly AuditLogger _audit;
    private readonly ISystemEventLog _events;

    public ControlController(NodeSessionManager sessionManager, ConsoleMetrics metrics, AuditLogger audit, ISystemEventLog events)
    {
        _sessionManager = sessionManager;
        _metrics = metrics;
        _audit = audit;
        _events = events;
    }

    /// <summary>Latest status of every connected node.</summary>
    [HttpGet("nodes")]
    public IActionResult GetNodes() => Ok(_sessionManager.GetNodeStatuses());

    /// <summary>Session details (peer, connected/last-seen times) for a node.</summary>
    [HttpGet("nodes/{nodeId}")]
    public IActionResult GetNode(string nodeId)
        => _sessionManager.TryGetNode(nodeId, out var info) ? Ok(info) : NotFound();

    [HttpPost("terminate")]
    public Task<IActionResult> TerminateWorker([FromBody] TerminateRequest request, CancellationToken ct)
    {
        if (request.JobId is { Length: > 0 } && !Identifiers.IsValid(request.JobId))
        {
            return Task.FromResult<IActionResult>(ValidationProblem(detail: "JobId: " + Identifiers.ErrorMessage));
        }
        return SendAsync(request.NodeId, new ControlCommand
        {
            TerminateWorker = new TerminateWorkerRequest { ProcessId = request.ProcessId, JobId = request.JobId ?? "" }
        }, ct);
    }

    /// <summary>Stop the node from taking new jobs; running jobs continue.</summary>
    [HttpPost("nodes/{nodeId}/pause")]
    public Task<IActionResult> Pause(string nodeId, CancellationToken ct)
        => SendAsync(nodeId, new ControlCommand { PauseNode = new PauseNodeRequest() }, ct);

    /// <summary>Clear pause/drain flags.</summary>
    [HttpPost("nodes/{nodeId}/resume")]
    public Task<IActionResult> Resume(string nodeId, CancellationToken ct)
        => SendAsync(nodeId, new ControlCommand { ResumeNode = new ResumeNodeRequest() }, ct);

    /// <summary>Finish running jobs, take no new ones (e.g. before maintenance).</summary>
    [HttpPost("nodes/{nodeId}/drain")]
    public Task<IActionResult> Drain(string nodeId, CancellationToken ct)
        => SendAsync(nodeId, new ControlCommand { DrainNode = new DrainNodeRequest() }, ct);

    /// <summary>Change the worker pool size of a node.</summary>
    [HttpPost("nodes/{nodeId}/scale")]
    public Task<IActionResult> Scale(string nodeId, [FromBody] ScaleRequest request, CancellationToken ct)
    {
        if (request.PoolSize is < 1 or > 256)
        {
            return Task.FromResult<IActionResult>(ValidationProblem(detail: "PoolSize must be between 1 and 256."));
        }
        return SendAsync(nodeId, new ControlCommand { ScalePool = new ScalePoolRequest { PoolSize = request.PoolSize } }, ct);
    }

    private async Task<IActionResult> SendAsync(string nodeId, ControlCommand command, CancellationToken ct)
    {
        if (!Identifiers.IsValid(nodeId)) return NotFound();
        command.CommandId = Guid.NewGuid().ToString();
        bool success = await _sessionManager.SendCommandAsync(nodeId, command, ct);
        _metrics.CommandsSent.Add(1,
            new KeyValuePair<string, object?>("type", command.PayloadCase.ToString()),
            new KeyValuePair<string, object?>("result", success ? "sent" : "node_not_found"));
        _audit.Record($"node.{command.PayloadCase}", nodeId, success ? "sent" : "node_not_found", command.ToString());
        await _events.WriteAsync(
            success ? SystemEventLevel.Info : SystemEventLevel.Warn,
            success ? $"Command {command.PayloadCase} sent to {nodeId}" : $"Command {command.PayloadCase} failed: node {nodeId} not connected",
            ct);
        return success
            ? Ok(new CommandAccepted(command.CommandId, nodeId, command.PayloadCase.ToString()))
            : Problem(statusCode: StatusCodes.Status404NotFound, title: "Node not found or session closed.");
    }
}

public sealed record TerminateRequest(
    [Required, RegularExpression(Identifiers.Pattern, ErrorMessage = Identifiers.ErrorMessage)] string NodeId,
    [Range(1, int.MaxValue)] int ProcessId,
    string? JobId);

public sealed record ScaleRequest(int PoolSize);

public sealed record CommandAccepted(string CommandId, string NodeId, string Type);
