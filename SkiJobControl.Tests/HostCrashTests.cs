using System.Collections.Concurrent;
using System.Diagnostics;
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

    private sealed class HostProcess : IDisposable
    {
        // The Host's own output (same configuration and framework): the copy next to the tests lacks assemblies
        // that the test project takes from the ASP.NET Core shared framework.
        private static readonly string HostDll = Path.Combine(
            AppContext.BaseDirectory.Replace($"{Path.DirectorySeparatorChar}SkiJobControl.Tests{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                $"{Path.DirectorySeparatorChar}SkiJobControl.Host{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal),
            "SkiJobControl.Host.dll");

        private readonly Process _process;
        private bool _killed;
        private readonly ConcurrentQueue<string> _log = new();

        /// <param name="workingDirectory">Without an appsettings.json, so only <paramref name="settings"/> apply.</param>
        public HostProcess(string workingDirectory, Dictionary<string, string> settings)
        {
            var start = new ProcessStartInfo("dotnet", $"\"{HostDll}\"")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var (key, value) in settings) start.Environment[key] = value;
            _process = new Process { StartInfo = start };
            _process.OutputDataReceived += (_, e) => { if (e.Data is not null) _log.Enqueue(e.Data); };
            _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) _log.Enqueue(e.Data); };
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public string Log => string.Join("\n", _log);

        public bool HasLogged(string text) => _log.Any(l => l.Contains(text, StringComparison.Ordinal));

        public bool HasCrashed => !_killed && _process.HasExited;

        public void Kill(bool withWorkers)
        {
            _killed = true;
            _process.Kill(entireProcessTree: withWorkers);
        }

        public void Dispose()
        {
            try { _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already gone */ }
            _process.Dispose();
        }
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
