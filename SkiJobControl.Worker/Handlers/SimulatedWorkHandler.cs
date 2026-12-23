using System.Text.Json;

namespace SkiJobControl.Worker.Handlers;

/// <summary>
/// Placeholder handler that simulates work. Payload options:
/// <c>{"durationMs": 5000, "steps": 5, "fail": false}</c>.
/// Replace or supplement with real handlers registered in <see cref="DefaultJobHandlers"/>.
/// </summary>
public sealed class SimulatedWorkHandler : IJobHandler
{
    public const string DefaultDurationEnvVar = "SKIJOB_SIMULATED_DURATION_MS";

    private readonly int _defaultDurationMs;

    public SimulatedWorkHandler(int? defaultDurationMs = null)
    {
        _defaultDurationMs = defaultDurationMs
            ?? (int.TryParse(Environment.GetEnvironmentVariable(DefaultDurationEnvVar), out var ms) ? ms : 5000);
    }

    public async Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        var (durationMs, steps, fail) = ParsePayload(context.Job.Payload);
        var stepDelay = steps > 0 ? durationMs / steps : 0;

        for (int i = 1; i <= steps; i++)
        {
            await Task.Delay(stepDelay, ct);
            context.Progress.Report(i * 100 / steps);
        }

        if (fail) throw new InvalidOperationException("Simulated failure requested by payload");
    }

    private (int durationMs, int steps, bool fail) ParsePayload(string? payload)
    {
        int durationMs = _defaultDurationMs, steps = 5;
        bool fail = false;
        if (string.IsNullOrWhiteSpace(payload)) return (durationMs, steps, fail);

        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (durationMs, steps, fail);
            if (doc.RootElement.TryGetProperty("durationMs", out var d) && d.TryGetInt32(out var dv)) durationMs = Math.Max(0, dv);
            if (doc.RootElement.TryGetProperty("steps", out var s) && s.TryGetInt32(out var sv)) steps = Math.Clamp(sv, 1, 100);
            if (doc.RootElement.TryGetProperty("fail", out var f) && f.ValueKind is JsonValueKind.True) fail = true;
        }
        catch (JsonException)
        {
            // Not a JSON object; use defaults
        }
        return (durationMs, steps, fail);
    }
}

/// <summary>Completes immediately; useful for smoke tests.</summary>
public sealed class NoopHandler : IJobHandler
{
    public Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        context.Progress.Report(100);
        return Task.CompletedTask;
    }
}
