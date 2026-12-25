using System.Diagnostics;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SkiJobControl.Host.Options;
using SkiJobControl.Protos;

namespace SkiJobControl.Host;

/// <summary>
/// Maintains the bidirectional gRPC session with the Console: pushes <see cref="NodeStatus"/> periodically
/// and dispatches incoming <see cref="ControlCommand"/>s. Reconnects with exponential backoff.
/// </summary>
public sealed class ConsoleSessionClient
{
    private readonly JobControlService.JobControlServiceClient _client;
    private readonly IWorkerPool _pool;
    private readonly NodeControlState _state;
    private readonly NodeIdentity _identity;
    private readonly SkiHostOptions _options;
    private readonly HostMetrics _metrics;
    private readonly ILogger<ConsoleSessionClient> _logger;

    // Results of handled commands, picked up by the status loop: a gRPC stream allows one writer at a time.
    private readonly Channel<CommandResult> _commandResults = Channel.CreateUnbounded<CommandResult>();

    private double _lastCpuUsage;
    private TimeSpan _lastCpuTime;
    private DateTime _lastCpuSampleUtc = DateTime.UtcNow;

    // Session telemetry for the periodic HealthCheck log (ticks; 0 = never). Written by the session loops, read by HostService.
    private long _sessionStartedTicks;
    private long _lastStatusSentTicks;
    private long _lastCommandTicks;
    private long _lastErrorTicks;

    public ConsoleSessionClient(
        JobControlService.JobControlServiceClient client,
        IWorkerPool pool,
        NodeControlState state,
        NodeIdentity identity,
        IOptions<SkiHostOptions> options,
        HostMetrics metrics,
        ILogger<ConsoleSessionClient> logger)
    {
        _client = client;
        _pool = pool;
        _state = state;
        _identity = identity;
        _options = options.Value;
        _metrics = metrics;
        _logger = logger;
    }

    /// <summary>Point-in-time view of the Console session, logged by the Host every 10 seconds.</summary>
    public SessionHealth GetHealth() => new(
        ToTime(Interlocked.Read(ref _sessionStartedTicks)),
        ToTime(Interlocked.Read(ref _lastStatusSentTicks)),
        ToTime(Interlocked.Read(ref _lastCommandTicks)),
        ToTime(Interlocked.Read(ref _lastErrorTicks)));

    private static DateTime? ToTime(long ticks) => ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
    private static void Stamp(ref long field) => Interlocked.Exchange(ref field, DateTime.UtcNow.Ticks);

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var retryDelay = TimeSpan.FromSeconds(1);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Per-session token so that when one side fails, the other loop is stopped too
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            try
            {
                _logger.LogInformation("Connecting to Console at {Url} as {NodeId}...", _options.ConsoleUrl, _identity.NodeId);
                using var call = _client.OpenSession(cancellationToken: sessionCts.Token);
                Stamp(ref _sessionStartedTicks);

                var sendTask = SendStatusLoopAsync(call.RequestStream, sessionCts.Token);
                var receiveTask = ReceiveCommandsLoopAsync(call.ResponseStream, sessionCts.Token);

                Task finished;
                try
                {
                    finished = await Task.WhenAny(sendTask, receiveTask);
                }
                finally
                {
                    Interlocked.Exchange(ref _sessionStartedTicks, 0);
                }
                sessionCts.Cancel();
                try { await Task.WhenAll(sendTask, receiveTask); } catch { /* observed below */ }

                if (finished.IsFaulted) throw finished.Exception!.GetBaseException();
                retryDelay = TimeSpan.FromSeconds(1);
                _logger.LogWarning("Session with Console ended.");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
            {
                Stamp(ref _lastErrorTicks);
                _logger.LogError("Console rejected our API key (Unauthenticated). Check Host:ApiKey.");
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied)
            {
                Stamp(ref _lastErrorTicks);
                _logger.LogError("Console refused our API key: it does not have the Host role. Check Host:ApiKey.");
            }
            catch (Exception ex)
            {
                Stamp(ref _lastErrorTicks);
                _logger.LogError("gRPC connection error: {Message}", ex.Message);
            }

            if (stoppingToken.IsCancellationRequested) break;
            _logger.LogInformation("Reconnecting in {Delay}s...", retryDelay.TotalSeconds);
            try { await Task.Delay(retryDelay, stoppingToken); } catch (OperationCanceledException) { break; }
            retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, 30));
        }
    }

    private async Task SendStatusLoopAsync(IClientStreamWriter<NodeStatus> stream, CancellationToken ct)
    {
        Task<bool>? newResult = null;
        while (!ct.IsCancellationRequested)
        {
            var status = BuildStatus();
            while (_commandResults.Reader.TryRead(out var result)) status.CommandResults.Add(result);
            await stream.WriteAsync(status, ct);
            Stamp(ref _lastStatusSentTicks);

            // An operator is waiting for command results, so they do not wait for the interval.
            if (newResult is null || newResult.IsCompleted) newResult = _commandResults.Reader.WaitToReadAsync(ct).AsTask();
            await Task.WhenAny(Task.Delay(_options.StatusInterval, ct), newResult);
            ct.ThrowIfCancellationRequested();
        }
    }

    public NodeStatus BuildStatus()
    {
        var pool = _pool.GetPoolSnapshot();
        var status = new NodeStatus
        {
            NodeId = _identity.NodeId,
            HostName = _identity.HostName,
            Version = _identity.Version,
            CpuUsage = GetCpuUsage(pool),
            RamUsageMb = GetRamUsageMb(pool),
            ActiveWorkers = pool.Count(w => w.IsBusy),
            PoolSize = _pool.TargetPoolSize,
            Paused = _state.Paused,
            Draining = _state.Draining
        };

        foreach (var w in pool)
        {
            status.Workers.Add(new WorkerInfo
            {
                ProcessId = w.ProcessId,
                JobId = w.CurrentJobId ?? "",
                Status = w.Status,
                Progress = w.Progress,
                JobStartedAtUnixMs = w.JobStartedUtc is { } s ? new DateTimeOffset(s, TimeSpan.Zero).ToUnixTimeMilliseconds() : 0
            });
        }
        return status;
    }

    private async Task ReceiveCommandsLoopAsync(IAsyncStreamReader<ControlCommand> stream, CancellationToken ct)
    {
        await foreach (var command in stream.ReadAllAsync(ct))
        {
            CommandResult result;
            try
            {
                result = HandleCommand(command);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Command {CommandId} ({Type}) failed", command.CommandId, command.PayloadCase);
                result = Rejected(command, $"Command failed: {ex.Message}");
            }
            _commandResults.Writer.TryWrite(result);
        }
    }

    private static CommandResult Rejected(ControlCommand command, string reason) =>
        new() { CommandId = command.CommandId, Applied = false, Message = reason };

    /// <summary>Carries out the command and returns the result to report to the Console.</summary>
    public CommandResult HandleCommand(ControlCommand command)
    {
        Stamp(ref _lastCommandTicks);
        _logger.LogInformation("Received command {CommandId} ({Type})", command.CommandId, command.PayloadCase);
        _metrics.CommandsReceived.Add(1, new KeyValuePair<string, object?>("type", command.PayloadCase.ToString()));

        if (_state.Stopping && command.PayloadCase != ControlCommand.PayloadOneofCase.TerminateWorker)
        {
            _logger.LogWarning("Command {Type} ignored: the Host is stopping.", command.PayloadCase);
            return Rejected(command, "The Host is stopping.");
        }

        switch (command.PayloadCase)
        {
            case ControlCommand.PayloadOneofCase.TerminateWorker:
                var req = command.TerminateWorker;
                // The pool raises WorkerLostJob when the process exits; HostService then marks the job Failed without retry.
                if (!_pool.KillWorker(req.ProcessId, req.JobId, WorkerLossReason.OperatorTerminated))
                {
                    _logger.LogWarning("Terminate ignored: worker {Pid} not found or not running job '{JobId}'.", req.ProcessId, req.JobId);
                    return Rejected(command, string.IsNullOrEmpty(req.JobId)
                        ? $"Worker {req.ProcessId} not found."
                        : $"Worker {req.ProcessId} not found or no longer running job {req.JobId}.");
                }
                break;

            case ControlCommand.PayloadOneofCase.PauseNode:
                _state.Pause();
                _logger.LogWarning("Node paused by operator; no new jobs will be taken.");
                break;

            case ControlCommand.PayloadOneofCase.ResumeNode:
                _state.Resume();
                _logger.LogInformation("Node resumed by operator.");
                break;

            case ControlCommand.PayloadOneofCase.DrainNode:
                _state.Drain();
                _logger.LogWarning("Node draining: finishing current jobs, taking no new ones.");
                break;

            case ControlCommand.PayloadOneofCase.ScalePool:
                var size = command.ScalePool.PoolSize;
                if (size is < 1 or > 256)
                {
                    _logger.LogWarning("ScalePool ignored: {Size} is out of range.", size);
                    return Rejected(command, $"Pool size {size} is out of range (1-256).");
                }
                _pool.Scale(size);
                break;

            default:
                _logger.LogWarning("Unknown command type {Type}", command.PayloadCase);
                return Rejected(command, $"This Host ({_identity.Version}) does not support the command.");
        }
        return new CommandResult { CommandId = command.CommandId, Applied = true };
    }

    private static readonly TimeSpan MinCpuSamplePeriod = TimeSpan.FromMilliseconds(250);

    private double GetCpuUsage(IReadOnlyList<WorkerSnapshot> pool)
    {
        // CPU usage of this host process + its workers since the last sample, normalized to all cores
        var now = DateTime.UtcNow;
        // A status sent early for a command result would measure a meaninglessly short period.
        if (now - _lastCpuSampleUtc < MinCpuSamplePeriod && _lastCpuTime != TimeSpan.Zero) return _lastCpuUsage;
        var total = TimeSpan.Zero;
        try { using var self = Process.GetCurrentProcess(); total += self.TotalProcessorTime; } catch { }
        foreach (var w in pool)
        {
            try { using var p = Process.GetProcessById(w.ProcessId); total += p.TotalProcessorTime; } catch { }
        }

        var elapsed = (now - _lastCpuSampleUtc).TotalMilliseconds;
        var used = (total - _lastCpuTime).TotalMilliseconds;
        _lastCpuTime = total;
        _lastCpuSampleUtc = now;
        if (elapsed <= 0 || used < 0) return 0;
        return _lastCpuUsage = Math.Clamp(used / (elapsed * Environment.ProcessorCount) * 100, 0, 100);
    }

    private static double GetRamUsageMb(IReadOnlyList<WorkerSnapshot> pool)
    {
        long bytes = 0;
        try { using var self = Process.GetCurrentProcess(); bytes += self.WorkingSet64; } catch { }
        foreach (var w in pool)
        {
            try { using var p = Process.GetProcessById(w.ProcessId); bytes += p.WorkingSet64; } catch { }
        }
        return bytes / 1024.0 / 1024.0;
    }
}

/// <param name="SessionStartedUtc">Start of the current session; <c>null</c> when not connected.</param>
public sealed record SessionHealth(DateTime? SessionStartedUtc, DateTime? LastStatusSentUtc, DateTime? LastCommandUtc, DateTime? LastErrorUtc)
{
    public bool SessionAlive => SessionStartedUtc is not null;
}
