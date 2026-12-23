using System.Runtime.InteropServices;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Worker;
using SkiJobControl.Worker.Handlers;

var repository = JobRepositoryFactory.CreateFromEnvironment();

using var cts = new CancellationTokenSource();
// Ctrl+C and systemd signal the Host and its workers alike. Under a Host (redirected stdin) the worker keeps going:
// the Host lets jobs finish and then sends Terminate, or closes stdin by exiting.
var underHost = Console.IsInputRedirected;
void OnSignal(PosixSignalContext context)
{
    context.Cancel = true;
    if (!underHost) cts.Cancel();
}
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);

var loop = new WorkerLoop(repository, DefaultJobHandlers.Create(), Console.In, Console.Out);
await loop.RunAsync(cts.Token);
