using SkiJobControl.Core.Repositories;
using SkiJobControl.Worker;
using SkiJobControl.Worker.Handlers;

var repository = JobRepositoryFactory.CreateFromEnvironment();

// Register real handlers here. Unknown job types fall back to the simulated handler.
var simulated = new SimulatedWorkHandler();
var handlers = new JobHandlerRegistry()
    .Register("noop", new NoopHandler())
    .Register("sync", simulated)
    .Register("report", simulated)
    .Register("cleanup", simulated)
    .Register("email", simulated)
    .Register("backup", simulated)
    .WithFallback(simulated);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var loop = new WorkerLoop(repository, handlers, Console.In, Console.Out);
await loop.RunAsync(cts.Token);
