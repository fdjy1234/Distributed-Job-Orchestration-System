namespace SkiJobControl.Core.Models;

/// <summary>A stored entry of the operators' event log.</summary>
public sealed class SystemEventRecord
{
    /// <summary>info, warn or error.</summary>
    public string Level { get; set; } = "";
    public string Message { get; set; } = "";
    public DateTime TimestampUtc { get; set; }
}
