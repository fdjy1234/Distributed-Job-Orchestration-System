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
    public const string LeaseLostError = "Lease lost; result discarded";

    public const string ReleasedError = "Host is stopping; job returned to the queue";

    private readonly IJobRepository _repository;
    private readonly JobHandlerRegistry _handlers;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly object _outputLock = new();

    private CancellationTokenSource? _jobCts;
    private Task? _jobTask;
    private string? _currentJobId;
    private string? _currentExecutionId;
    private volatile bool _busy;
    private volatile bool _terminating;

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
                        StartJob(jobId, command.ExecutionId ?? "", shutdownToken);
                        break;
                    case WorkerProtocol.CmdCancelJob:
                        // Matched by execution: a late cancel must not stop a newer execution of the same job.
                        if (command.ExecutionId is not null && command.ExecutionId == _currentExecutionId) _jobCts?.Cancel();
                        break;
                    case WorkerProtocol.CmdTerminate:
                        _terminating = true;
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

    private void StartJob(string jobId, string executionId, CancellationToken shutdownToken)
    {
        if (_busy)
        {
            Send(WorkerMessage.JobFailed(jobId, $"Worker is busy with job {_currentJobId}"));
            return;
        }

        _busy = true;
        _currentJobId = jobId;
        _currentExecutionId = executionId;
        _jobCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        _jobTask = ExecuteJobAsync(jobId, executionId, _jobCts.Token);
    }

    private async Task AwaitJobAsync()
    {
        if (_jobTask is null) return;
        try { await _jobTask; } catch { /* reported inside ExecuteJobAsync */ }
    }

    private async Task ExecuteJobAsync(string jobId, string executionId, CancellationToken ct)
    {
        Send(WorkerMessage.JobStarted(jobId));
        var result = await RunJobAsync(jobId, executionId, ct);

        // Before the result is sent: the Host answers it with the next job at once.
        _currentJobId = null;
        _currentExecutionId = null;
        _busy = false;
        Send(result);
    }

    /// <summary>Runs the job, stores its result and returns the message that tells the Host. Never throws.</summary>
    private async Task<WorkerMessage> RunJobAsync(string jobId, string executionId, CancellationToken ct)
    {
        try
        {
            var job = await _repository.GetJobByIdAsync(jobId, ct)
                      ?? throw new InvalidOperationException($"Job {jobId} not found");
            if (!job.IsOwnedBy(executionId)) return WorkerMessage.JobFailed(jobId, LeaseLostError); // reassigned before we started; do no work

            var handler = _handlers.Resolve(job.JobType)
                          ?? throw new InvalidOperationException($"No handler registered for job type '{job.JobType}'");

            // Synchronous progress so reports are ordered before JobFinished (Progress<T> posts asynchronously)
            var progress = new SyncProgress(p => Send(WorkerMessage.ProgressOf(jobId, p)));
            await handler.ExecuteAsync(new JobContext(job, progress), ct);

            var accepted = await _repository.CompleteJobAsync(jobId, executionId, CancellationToken.None);
            return accepted ? WorkerMessage.JobFinished(jobId) : WorkerMessage.JobFailed(jobId, LeaseLostError);
        }
        catch (Exception ex)
        {
            var error = ex is OperationCanceledException ? "Cancelled" : ex.Message;
            try
            {
                if (_terminating && ct.IsCancellationRequested)
                {
                    // The Host asked this worker to go away; that is not the job's fault, so it keeps its retries.
                    var released = await _repository.ReleaseJobAsync(jobId, executionId, CancellationToken.None);
                    return WorkerMessage.JobFailed(jobId, released ? ReleasedError : LeaseLostError);
                }

                // No effect when the lease was lost, so cancelling a stale execution never disturbs the new owner.
                if (await _repository.FailJobAsync(jobId, executionId, error, CancellationToken.None) is null)
                {
                    error = $"{LeaseLostError} ({error})";
                }
            }
            catch (Exception updateEx)
            {
                Console.Error.WriteLine($"Failed to update status of {jobId}: {updateEx.Message}");
            }
            return WorkerMessage.JobFailed(jobId, error);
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
