using SkiJobControl.Console.Options;

namespace SkiJobControl.Console.Auth;

/// <summary>What the holder of an API key may do.</summary>
public enum ApiKeyRole
{
    /// <summary>Read nodes and jobs (REST GET, SignalR).</summary>
    Viewer,
    /// <summary>Everything a Viewer may, plus queue jobs and control nodes.</summary>
    Operator,
    /// <summary>Connect a Host over gRPC; no access to REST or SignalR.</summary>
    Host
}

/// <summary>Who a request comes from. <see cref="Name"/> is recorded in the audit log.</summary>
public sealed record ApiKeyIdentity(string Name, IReadOnlyList<ApiKeyRole> Roles)
{
    private static readonly ApiKeyRole[] All = Enum.GetValues<ApiKeyRole>();

    /// <summary>Used while authentication is disabled.</summary>
    public static readonly ApiKeyIdentity Anonymous = new("anonymous-dev", All);

    /// <summary>The holder of the shared <see cref="SecurityOptions.ApiKey"/>.</summary>
    public static readonly ApiKeyIdentity Shared = new(SecurityOptions.SharedKeyName, All);

    public static ApiKeyIdentity? Find(SecurityOptions security, string? presented)
    {
        ApiKeyIdentity? found = null;
        // No early exit: the response time must not tell which key was close.
        if (!string.IsNullOrWhiteSpace(security.ApiKey) && ApiKeyDefaults.Matches(presented, security.ApiKey)) found = Shared;
        foreach (var key in security.Keys)
        {
            if (ApiKeyDefaults.Matches(presented, key.Key)) found = new ApiKeyIdentity(key.Name, [key.ParsedRole!.Value]);
        }
        return found;
    }
}

/// <summary>Authorization policies. A plain <c>[Authorize]</c> means <see cref="View"/>; anything that changes state needs <see cref="Operate"/>.</summary>
public static class Policies
{
    public const string View = "View";
    public const string Operate = "Operate";
}
