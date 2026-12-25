using System.Text.Json;
using System.Text.Json.Serialization;

namespace SkiJobControl.Core.Protocol;

/// <summary>
/// Line-oriented JSON protocol between Host (parent) and Worker (child) over stdin/stdout.
/// Every protocol line starts with <see cref="Prefix"/> so that ordinary log output written
/// to stdout by a job can never be mistaken for a protocol message.
/// </summary>
public static class WorkerProtocol
{
    public const string Prefix = "@ski:";

    // Host -> Worker
    public const string CmdStartJob = "StartJob";
    public const string CmdTerminate = "Terminate";
    public const string CmdCancelJob = "CancelJob";

    // Worker -> Host
    public const string MsgReady = "Ready";
    public const string MsgJobStarted = "JobStarted";
    public const string MsgProgress = "Progress";
    public const string MsgJobFinished = "JobFinished";
    public const string MsgJobFailed = "JobFailed";
    /// <summary>Error of a <see cref="MsgJobFailed"/> whose job went back to the queue because the worker was told to stop.</summary>
    public const string ReleasedError = "Host is stopping; job returned to the queue";
    public const string MsgExiting = "Exiting";

    public static string Encode(WorkerCommand command) => Prefix + JsonSerializer.Serialize(command, ProtocolJsonContext.Default.WorkerCommand);
    public static string Encode(WorkerMessage message) => Prefix + JsonSerializer.Serialize(message, ProtocolJsonContext.Default.WorkerMessage);

    public static bool TryDecodeCommand(string? line, out WorkerCommand command)
        => TryDecode(line, ProtocolJsonContext.Default.WorkerCommand, out command);

    public static bool TryDecodeMessage(string? line, out WorkerMessage message)
        => TryDecode(line, ProtocolJsonContext.Default.WorkerMessage, out message);

    private static bool TryDecode<T>(string? line, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, out T value) where T : class
    {
        value = null!;
        if (line is null) return false;
        var span = line.AsSpan().TrimStart();
        if (!span.StartsWith(Prefix)) return false;
        try
        {
            var decoded = JsonSerializer.Deserialize(span[Prefix.Length..], typeInfo);
            if (decoded is null) return false;
            value = decoded;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>Host → Worker command.</summary>
public sealed record WorkerCommand(string Type, string? JobId = null, string? ExecutionId = null)
{
    public static WorkerCommand StartJob(string jobId, string executionId) => new(WorkerProtocol.CmdStartJob, jobId, executionId);
    public static WorkerCommand CancelJob(string jobId, string executionId) => new(WorkerProtocol.CmdCancelJob, jobId, executionId);
    public static readonly WorkerCommand Terminate = new(WorkerProtocol.CmdTerminate);
}

/// <summary>Worker → Host message.</summary>
public sealed record WorkerMessage(
    string Type,
    string? JobId = null,
    int? Progress = null,
    string? Error = null)
{
    public static readonly WorkerMessage Ready = new(WorkerProtocol.MsgReady);
    public static readonly WorkerMessage Exiting = new(WorkerProtocol.MsgExiting);
    public static WorkerMessage JobStarted(string jobId) => new(WorkerProtocol.MsgJobStarted, jobId);
    public static WorkerMessage ProgressOf(string jobId, int percent) => new(WorkerProtocol.MsgProgress, jobId, Math.Clamp(percent, 0, 100));
    public static WorkerMessage JobFinished(string jobId) => new(WorkerProtocol.MsgJobFinished, jobId, 100);
    public static WorkerMessage JobFailed(string jobId, string error) => new(WorkerProtocol.MsgJobFailed, jobId, Error: error);
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WorkerCommand))]
[JsonSerializable(typeof(WorkerMessage))]
internal partial class ProtocolJsonContext : JsonSerializerContext;
