using SkiJobControl.Core.Repositories;
using SkiJobControl.Worker;
using SkiJobControl.Worker.Handlers;

var repository = JobRepositoryFactory.CreateFromEnvironment();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var loop = new WorkerLoop(repository, DefaultJobHandlers.Create(), Console.In, Console.Out);
await loop.RunAsync(cts.Token);
