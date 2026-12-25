using System.Reflection;

namespace SkiJobControl.Core;

/// <summary>The version all programs of one build share: set by the release workflow, <c>0.0.0-dev</c> otherwise.</summary>
public static class AppVersion
{
    private const int CommitLength = 7;

    public static string Current { get; } =
        Shorten(typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>The SDK appends the full commit id, e.g. <c>1.2.3+0123456789...</c>.</summary>
    public static string Shorten(string? informationalVersion)
    {
        if (string.IsNullOrEmpty(informationalVersion)) return "unknown";
        var commit = informationalVersion.IndexOf('+') + 1;
        return commit > 0 && informationalVersion.Length > commit + CommitLength
            ? informationalVersion[..(commit + CommitLength)]
            : informationalVersion;
    }
}
