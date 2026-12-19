using System.Security.Claims;

namespace SkiJobControl.Console.Services;

/// <summary>
/// Structured audit trail of operator actions (who, from where, what, on which target, outcome).
/// Uses a dedicated logger category so it can be routed to a separate sink.
/// </summary>
public sealed partial class AuditLogger
{
    public const string Category = "SkiJobControl.Audit";

    private readonly ILogger _logger;
    private readonly IHttpContextAccessor _http;

    public AuditLogger(ILoggerFactory loggerFactory, IHttpContextAccessor http)
    {
        _logger = loggerFactory.CreateLogger(Category);
        _http = http;
    }

    public void Record(string action, string target, string outcome, string? detail = null)
    {
        var ctx = _http.HttpContext;
        var user = ctx?.User.FindFirstValue(ClaimTypes.Name) ?? "unknown";
        var ip = ctx?.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        Log(_logger, action, target, outcome, user, ip, detail ?? "");
    }

    [LoggerMessage(EventId = 9000, Level = LogLevel.Information,
        Message = "AUDIT {Action} target={Target} outcome={Outcome} user={User} ip={RemoteIp} {Detail}")]
    private static partial void Log(ILogger logger, string action, string target, string outcome, string user, string remoteIp, string detail);
}
