using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SkiJobControl.Console.Auth;
using SkiJobControl.Console.Options;
using SkiJobControl.Console.Services;
using SkiJobControl.Console.Telemetry;
using SkiJobControl.Protos;

namespace SkiJobControl.Console.Controllers;

[ApiController]
[Authorize(Policies.View)]
[Route("api/control")]
public class ControlController : ControllerBase
{
    private readonly NodeSessionManager _sessionManager;
    private readonly ConsoleMetrics _metrics;
    private readonly AuditLogger _audit;
    private readonly ISystemEventLog _events;
    private readonly ConsoleOptions _options;

    public ControlController(NodeSessionManager sessionManager, ConsoleMetrics metrics, AuditLogger audit, ISystemEventLog events,
        IOptions<ConsoleOptions> options)
    {
        _sessionManager = sessionManager;
        _metrics = metrics;
        _audit = audit;
        _events = events;
        _options = options.Value;
    }

    /// <summary>Latest status of every connected node.</summary>
    [HttpGet("nodes")]
    public IActionResult GetNodes() => Ok(_sessionManager.GetNodeStatuses());

    /// <summary>Session details (peer, connected/last-seen times) for a node.</summary>
    [HttpGet("nodes/{nodeId}")]
    public IActionResult GetNode(string nodeId)
        => _sessionManager.TryGetNode(nodeId, out var info) ? Ok(info) : NotFound();

    [HttpPost("terminate")]
    [Authorize(Policies.Operate)]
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
    [Authorize(Policies.Operate)]
    public Task<IActionResult> Pause(string nodeId, CancellationToken ct)
        => SendAsync(nodeId, new ControlCommand { PauseNode = new PauseNodeRequest() }, ct);

    /// <summary>Clear pause/drain flags.</summary>
    [HttpPost("nodes/{nodeId}/resume")]
    [Authorize(Policies.Operate)]
    public Task<IActionResult> Resume(string nodeId, CancellationToken ct)
        => SendAsync(nodeId, new ControlCommand { ResumeNode = new ResumeNodeRequest() }, ct);

    /// <summary>Finish running jobs, take no new ones (e.g. before maintenance).</summary>
    [HttpPost("nodes/{nodeId}/drain")]
    [Authorize(Policies.Operate)]
    public Task<IActionResult> Drain(string nodeId, CancellationToken ct)
        => SendAsync(nodeId, new ControlCommand { DrainNode = new DrainNodeRequest() }, ct);

    /// <summary>Change the worker pool size of a node.</summary>
    [HttpPost("nodes/{nodeId}/scale")]
    [Authorize(Policies.Operate)]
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
        var type = command.PayloadCase.ToString();
        var (outcome, message) = await _sessionManager.ExecuteCommandAsync(nodeId, command, _options.CommandTimeout, ct);

        var tag = outcome switch
        {
            CommandOutcome.Applied => "applied",
            CommandOutcome.Rejected => "rejected",
            CommandOutcome.Unconfirmed => "unconfirmed",
            _ => "node_not_found"
        };
        _metrics.CommandsSent.Add(1, new KeyValuePair<string, object?>("type", type), new KeyValuePair<string, object?>("result", tag));
        _audit.Record($"node.{type}", nodeId, tag, message.Length == 0 ? command.ToString() : $"{command} reason={message}");
        // Not cancelled with the request: other operators should see what happened to the node.
        await _events.WriteAsync(
            outcome == CommandOutcome.Applied ? SystemEventLevel.Info : SystemEventLevel.Warn,
            outcome switch
            {
                CommandOutcome.Applied => $"Command {type} applied by {nodeId}",
                CommandOutcome.Rejected => $"Command {type} rejected by {nodeId}: {message}",
                CommandOutcome.Unconfirmed => $"Command {type} sent to {nodeId}, but not confirmed within {_options.CommandTimeoutSeconds}s (id {command.CommandId})",
                _ => $"Command {type} failed: node {nodeId} not connected"
            },
            CancellationToken.None);

        var response = new CommandResponse(command.CommandId, nodeId, type, outcome.ToString());
        return outcome switch
        {
            CommandOutcome.Applied => Ok(response),
            CommandOutcome.Rejected => Problem(statusCode: StatusCodes.Status409Conflict, title: "The node rejected the command.", detail: message),
            CommandOutcome.Unconfirmed => Accepted(response),
            _ => Problem(statusCode: StatusCodes.Status404NotFound, title: "Node not found or session closed.")
        };
    }
}

public sealed record TerminateRequest(
    [Required, RegularExpression(Identifiers.Pattern, ErrorMessage = Identifiers.ErrorMessage)] string NodeId,
    [Range(1, int.MaxValue)] int ProcessId,
    string? JobId);

public sealed record ScaleRequest(int PoolSize);

/// <param name="Outcome"><see cref="CommandOutcome.Applied"/>, or <see cref="CommandOutcome.Unconfirmed"/> when the Host did not answer in time.</param>
public sealed record CommandResponse(string CommandId, string NodeId, string Type, string Outcome);
