using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;
using SkiJobControl.Worker.Handlers;

namespace SkiJobControl.Tests;

/// <summary>
/// Kills a real Host process that is running a job and checks that a second Host finishes it.
/// The Console is unreachable: jobs must not depend on it.
/// </summary>
public abstract class HostCrashContract : IDisposable
{
    private readonly List<HostProcess> _hosts = [];
    protected string Dir { get; } = Directory.CreateTempSubdirectory("host_crash_").FullName;

    protected abstract IJobRepository Repo { get; }

    /// <summary>Repository settings of the Hosts.</summary>
    protected abstract Dictionary<string, string> RepositorySettings { get; }

    /// <summary>Only the Host dies, e.g. killed by the OOM killer. Its Worker must notice and stop, or the job would run twice.</summary>
    protected async Task HostKilled_ItsWorkerGivesUpTheJob_AndAnotherHostFinishesItCore()
    {
        await Repo.EnqueueJobAsync(new Job { JobId = "J", JobType = "sync", Payload = "{}" });
        var first = StartHost("first", leaseSeconds: 60, jobDurationMs: 60_000);
        await WaitForJobAsync(j => j.Status == JobStatus.Processing && first.HasLogged("Assigned job J"));

        first.Kill(withWorkers: false);

        // Long before the lease expires, so it was the Worker that gave the job back.
        var returned = await WaitForJobAsync(j => j.Status == JobStatus.Pending);
        Assert.Equal(1, returned.RetryCount);
        Assert.NotEqual("Lease expired", returned.LastError);

        StartHost("second", leaseSeconds: 60, jobDurationMs: 10);
        await AssertFinishedBySecondHostAsync();
    }

    /// <summary>Host and Workers vanish together, e.g. a power failure. Only the expired lease tells the others.</summary>
    protected async Task MachineLost_AnotherHostReclaimsTheLeaseAndFinishesTheJobCore()
    {
        await Repo.EnqueueJobAsync(new Job { JobId = "J", JobType = "sync", Payload = "{}" });
        var first = StartHost("first", leaseSeconds: 5, jobDurationMs: 60_000);
        await WaitForJobAsync(j => j.Status == JobStatus.Processing && first.HasLogged("Assigned job J"));

        first.Kill(withWorkers: true);
        StartHost("second", leaseSeconds: 5, jobDurationMs: 10);

        await AssertFinishedBySecondHostAsync();
    }

    private async Task AssertFinishedBySecondHostAsync()
    {
        var job = await WaitForJobAsync(j => j.Status == JobStatus.Succeeded);
        Assert.Equal(("second", 1), (job.WorkerId, job.RetryCount));
    }

    private async Task<Job> WaitForJobAsync(Func<Job, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (true)
        {
            var job = (await Repo.GetJobByIdAsync("J"))!;
            if (condition(job)) return job;
            if (DateTime.UtcNow > deadline || _hosts.Any(h => h.HasCrashed))
            {
                throw new TimeoutException($"Job is {job.Status}, retry {job.RetryCount}, error '{job.LastError}'.\n" + string.Join("\n", _hosts.Select(h => h.Log)));
            }
            await Task.Delay(100);
        }
    }

    private HostProcess StartHost(string nodeId, int leaseSeconds, int jobDurationMs)
    {
        var settings = new Dictionary<string, string>(RepositorySettings)
        {
            ["Host__NodeId"] = nodeId,
            ["Host__MinPoolSize"] = "1",
            ["Host__PollIntervalMs"] = "200",
            ["Host__LeaseSeconds"] = leaseSeconds.ToString(),
            ["Host__LeaseRenewIntervalSeconds"] = "2",
            ["Host__ReclaimIntervalSeconds"] = "5",
            ["Host__ConsoleUrl"] = "http://127.0.0.1:9",
            ["Host__WorkerPath"] = "dotnet",
            ["Host__WorkerArguments"] = $"\"{Path.Combine(AppContext.BaseDirectory, "SkiJobControl.Worker.dll")}\"",
            [SimulatedWorkHandler.DefaultDurationEnvVar] = jobDurationMs.ToString()
        };
        var host = new HostProcess(Dir, settings);
        _hosts.Add(host);
        return host;
    }

    public virtual void Dispose()
    {
        foreach (var host in _hosts) host.Dispose();
        try { Directory.Delete(Dir, recursive: true); }
        catch (IOException) { /* a killed process may still be releasing its files on Windows */ }
        GC.SuppressFinalize(this);
    }
}

public sealed class FileHostCrashTests : HostCrashContract
{
    private readonly string _file;

    public FileHostCrashTests()
    {
        _file = Path.Combine(Dir, "jobs.json");
        Repo = new FileJobRepository(_file, seedSampleJobs: false);
    }

    protected override IJobRepository Repo { get; }

    protected override Dictionary<string, string> RepositorySettings => new()
    {
        ["Repository__Provider"] = "File",
        ["Repository__JobsFilePath"] = _file
    };

    [Fact] public Task HostKilled_ItsWorkerGivesUpTheJob_AndAnotherHostFinishesIt() => HostKilled_ItsWorkerGivesUpTheJob_AndAnotherHostFinishesItCore();
    [Fact] public Task MachineLost_AnotherHostReclaimsTheLeaseAndFinishesTheJob() => MachineLost_AnotherHostReclaimsTheLeaseAndFinishesTheJobCore();
}

/// <summary>Needs a database, see <see cref="OracleJobRepositoryContractTests"/>.</summary>
[Collection(OracleFactAttribute.Collection)]
public sealed class OracleHostCrashTests : HostCrashContract
{
    private IJobRepository? _repo;

    protected override IJobRepository Repo => _repo ??= OracleJobRepositoryContractTests.CreateEmpty();

    protected override Dictionary<string, string> RepositorySettings => new()
    {
        ["Repository__Provider"] = "Oracle",
        ["Repository__ConnectionString"] = Environment.GetEnvironmentVariable(OracleFactAttribute.EnvVar)!
    };

    [OracleFact] public Task HostKilled_ItsWorkerGivesUpTheJob_AndAnotherHostFinishesIt() => HostKilled_ItsWorkerGivesUpTheJob_AndAnotherHostFinishesItCore();
    [OracleFact] public Task MachineLost_AnotherHostReclaimsTheLeaseAndFinishesTheJob() => MachineLost_AnotherHostReclaimsTheLeaseAndFinishesTheJobCore();
}
