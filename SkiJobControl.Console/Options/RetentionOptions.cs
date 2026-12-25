using System.ComponentModel.DataAnnotations;

namespace SkiJobControl.Console.Options;

/// <summary>
/// Bound from the <c>Retention</c> configuration section. Deleting is opt-in: 0 keeps jobs forever.
/// Once a job is deleted its JobId can be used again, so keep jobs longer than callers may resubmit an id.
/// </summary>
public sealed class RetentionOptions
{
    public const string SectionName = "Retention";

    /// <summary>Days to keep Succeeded jobs after they finished.</summary>
    [Range(0, 3650)]
    public int SucceededDays { get; set; }

    /// <summary>Days to keep Failed jobs after they failed; until then they can be retried.</summary>
    [Range(0, 3650)]
    public int FailedDays { get; set; }
}
