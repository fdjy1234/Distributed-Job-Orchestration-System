namespace SkiJobControl.Core.Repositories;

public enum JobRepositoryProvider
{
    File,
    Oracle
}

/// <summary>Bound from the <c>Repository</c> configuration section (Host) or environment variables (Worker).</summary>
public sealed class JobRepositoryOptions
{
    public const string SectionName = "Repository";

    public const string ProviderEnvVar = "SKIJOB_REPOSITORY_PROVIDER";
    public const string ConnectionStringEnvVar = "SKIJOB_REPOSITORY_CONNECTION";

    public JobRepositoryProvider Provider { get; set; } = JobRepositoryProvider.File;

    /// <summary>File path for <see cref="JobRepositoryProvider.File"/>.</summary>
    public string? JobsFilePath { get; set; }

    /// <summary>Connection string for <see cref="JobRepositoryProvider.Oracle"/>.</summary>
    public string? ConnectionString { get; set; }
}

public static class JobRepositoryFactory
{
    public static IJobRepository Create(JobRepositoryOptions options) => options.Provider switch
    {
        JobRepositoryProvider.File => new FileJobRepository(options.JobsFilePath),
        JobRepositoryProvider.Oracle => new OracleJobRepository(options.ConnectionString
            ?? throw new InvalidOperationException("Repository:ConnectionString is required for the Oracle provider.")),
        _ => throw new ArgumentOutOfRangeException(nameof(options), options.Provider, "Unknown repository provider")
    };

    /// <summary>Schedules live in the same store as the jobs; for the File provider in a file next to the jobs file.</summary>
    public static IScheduleRepository CreateSchedules(JobRepositoryOptions options, IJobRepository jobs) => jobs is FileJobRepository file
        ? new FileScheduleRepository(Path.ChangeExtension(file.FilePath, ".schedules.json"))
        : new OracleScheduleRepository(options.ConnectionString!);

    /// <summary>Like <see cref="CreateSchedules"/>.</summary>
    public static ISystemEventStore CreateEvents(JobRepositoryOptions options, IJobRepository jobs) => jobs is FileJobRepository file
        ? new FileSystemEventStore(Path.ChangeExtension(file.FilePath, ".events.json"))
        : new OracleSystemEventStore(options.ConnectionString!);

    /// <summary>Used by the Worker process; the Host passes its own settings down through environment variables.</summary>
    public static IJobRepository CreateFromEnvironment()
    {
        var provider = Enum.TryParse<JobRepositoryProvider>(Environment.GetEnvironmentVariable(JobRepositoryOptions.ProviderEnvVar), ignoreCase: true, out var p)
            ? p
            : JobRepositoryProvider.File;
        return Create(new JobRepositoryOptions
        {
            Provider = provider,
            JobsFilePath = Environment.GetEnvironmentVariable(FileJobRepository.JobsFileEnvVar),
            ConnectionString = Environment.GetEnvironmentVariable(JobRepositoryOptions.ConnectionStringEnvVar)
        });
    }

    /// <summary>Environment variables a Host must give its Worker children so they use the same store.</summary>
    public static IReadOnlyDictionary<string, string> ToEnvironment(JobRepositoryOptions options, IJobRepository repository)
    {
        var env = new Dictionary<string, string> { [JobRepositoryOptions.ProviderEnvVar] = options.Provider.ToString() };
        switch (repository)
        {
            case FileJobRepository file:
                env[FileJobRepository.JobsFileEnvVar] = file.FilePath;
                break;
            case OracleJobRepository when options.ConnectionString is not null:
                env[JobRepositoryOptions.ConnectionStringEnvVar] = options.ConnectionString;
                break;
        }
        return env;
    }
}

