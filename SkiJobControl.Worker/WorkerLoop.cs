using SkiJobControl.Core.Protocol;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Worker.Handlers;

namespace SkiJobControl.Worker;

/// <summary>
/// Worker main loop: reads <see cref="WorkerCommand"/>s from stdin, runs at most one job at a time,
/// and reports <see cref="WorkerMessage"/>s on stdout. All stdout protocol writes go through a single lock
/// so that progress lines and command replies never interleave.
/// </summary>
public sealed class WorkerLoop
{
    private readonly IJobRepository _repository;
    private readonly JobHandlerRegistry _handlers;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly object _outputLock = new();

    private CancellationTokenSource? _jobCts;
    private Task? _jobTask;
    private string? _currentJobId;

    public WorkerLoop(IJobRepository repository, JobHandlerRegistry handlers, TextReader input, TextWriter output)
    {
        _repository = repository;
        _handlers = handlers;
        _input = input;
        _output = output;
    }

    public async Task RunAsync(CancellationToken shutdownToken)
    {
        Send(WorkerMessage.Ready);
        try
        {
            while (!shutdownToken.IsCancellationRequested)
            {
                var line = await _input.ReadLineAsync(shutdownToken);
                if (line is null) break; // parent closed stdin

                if (!WorkerProtocol.TryDecodeCommand(line, out var command)) continue;

                switch (command.Type)
                {
                    case WorkerProtocol.CmdStartJob when command.JobId is { Length: > 0 } jobId:
                        StartJob(jobId, shutdownToken);
                        break;
                    case WorkerProtocol.CmdCancelJob:
                        if (command.JobId is null || command.JobId == _currentJobId) _jobCts?.Cancel();
                        break;
                    case WorkerProtocol.CmdTerminate:
                        _jobCts?.Cancel();
                        await AwaitJobAsync();
                        return;
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _jobCts?.Cancel();
            await AwaitJobAsync();
            Send(WorkerMessage.Exiting);
        }
    }

    private void StartJob(string jobId, CancellationToken shutdownToken)
    {
        if (_jobTask is { IsCompleted: false })
        {
            Send(WorkerMessage.JobFailed(jobId, $"Worker is busy with job {_currentJobId}"));
            return;
        }

        _currentJobId = jobId;
        _jobCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        _jobTask = ExecuteJobAsync(jobId, _jobCts.Token);
    }

    private async Task AwaitJobAsync()
    {
        if (_jobTask is null) return;
        try { await _jobTask; } catch { /* reported inside ExecuteJobAsync */ }
    }

    private async Task ExecuteJobAsync(string jobId, CancellationToken ct)
    {
        Send(WorkerMessage.JobStarted(jobId));
        try
        {
            var job = await _repository.GetJobByIdAsync(jobId, ct)
                      ?? throw new InvalidOperationException($"Job {jobId} not found");

            var handler = _handlers.Resolve(job.JobType)
                          ?? throw new InvalidOperationException($"No handler registered for job type '{job.JobType}'");

            // Synchronous progress so reports are ordered before JobFinished (Progress<T> posts asynchronously)
            var progress = new SyncProgress(p => Send(WorkerMessage.ProgressOf(jobId, p)));
            await handler.ExecuteAsync(new JobContext(job, progress), ct);

            await _repository.CompleteJobAsync(jobId, CancellationToken.None);
            Send(WorkerMessage.JobFinished(jobId));
        }
        catch (Exception ex)
        {
            var error = ex is OperationCanceledException ? "Cancelled" : ex.Message;
            try
            {
                await _repository.FailJobAsync(jobId, error, CancellationToken.None);
            }
            catch (Exception updateEx)
            {
                Console.Error.WriteLine($"Failed to update status of {jobId}: {updateEx.Message}");
            }
            Send(WorkerMessage.JobFailed(jobId, error));
        }
        finally
        {
            _currentJobId = null;
        }
    }

    private sealed class SyncProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private void Send(WorkerMessage message)
    {
        lock (_outputLock)
        {
            _output.WriteLine(WorkerProtocol.Encode(message));
            _output.Flush();
        }
    }
}
