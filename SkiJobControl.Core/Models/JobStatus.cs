namespace SkiJobControl.Core.Models;

/// <summary>
/// Persisted job states. Numeric values are stable because they are stored in the
/// jobs table / JSON file and must stay compatible with existing data.
/// </summary>
public enum JobStatus
{
    Pending = 0,
    Processing = 1,
    Succeeded = 2,
    Failed = 9
}

public static class JobStatusExtensions
{
    public static bool IsTerminal(this JobStatus status) => status is JobStatus.Succeeded or JobStatus.Failed;
}
