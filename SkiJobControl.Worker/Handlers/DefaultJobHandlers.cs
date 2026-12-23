namespace SkiJobControl.Worker.Handlers;

/// <summary>The job types this Worker can run.</summary>
public static class DefaultJobHandlers
{
    /// <summary>
    /// Register real handlers here. There is deliberately no catch-all: a job whose type is not listed must fail,
    /// otherwise a mistyped type would be reported as Succeeded without doing any work.
    /// </summary>
    public static JobHandlerRegistry Create()
    {
        var simulated = new SimulatedWorkHandler();
        return new JobHandlerRegistry()
            .Register("noop", new NoopHandler())
            .Register("simulation", simulated) // default type of POST /api/jobs/mock
            .Register("sync", simulated)
            .Register("report", simulated)
            .Register("cleanup", simulated)
            .Register("email", simulated)
            .Register("backup", simulated);
    }
}
