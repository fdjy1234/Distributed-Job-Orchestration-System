using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using SkiJobControl.Console.Options;
using SkiJobControl.Console.Services;

namespace SkiJobControl.Console.Auth;

public static class ApiKeyDefaults
{
    public const string Scheme = "ApiKey";
    public const string HeaderName = "X-Api-Key";
    public const string QueryName = "access_token"; // used by the SignalR JavaScript client
    public const string HubPathPrefix = "/hubs";

    /// <summary>Constant-time comparison to avoid leaking the key length/prefix through timing.</summary>
    public static bool Matches(string? presented, string expected)
    {
        if (string.IsNullOrEmpty(presented)) return false;
        var a = Encoding.UTF8.GetBytes(presented);
        var b = Encoding.UTF8.GetBytes(expected);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}

public sealed class ApiKeyAuthenticationOptions : AuthenticationSchemeOptions;

/// <summary>Authenticates REST and SignalR requests with an API key.</summary>
public sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeyAuthenticationOptions>
{
    private readonly SecurityOptions _security;
    private readonly AuditLogger _audit;

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<ApiKeyAuthenticationOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IOptions<SecurityOptions> security,
        AuditLogger audit)
        : base(options, logger, encoder)
    {
        _security = security.Value;
        _audit = audit;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!_security.IsEnabled)
        {
            return Task.FromResult(AuthenticateResult.Success(CreateTicket(ApiKeyIdentity.Anonymous)));
        }

        string? presented = Request.Headers[ApiKeyDefaults.HeaderName].FirstOrDefault();
        if (presented is null && Request.Headers.Authorization.FirstOrDefault() is { } auth)
        {
            // Bearer is what the SignalR JavaScript client sends when it negotiates a connection.
            var scheme = new[] { "ApiKey ", "Bearer " }.FirstOrDefault(s => auth.StartsWith(s, StringComparison.OrdinalIgnoreCase));
            if (scheme is not null) presented = auth[scheme.Length..].Trim();
        }
        presented ??= AllowsQueryToken(Request) ? Request.Query[ApiKeyDefaults.QueryName].FirstOrDefault() : null;

        if (presented is null) return Task.FromResult(AuthenticateResult.NoResult());

        if (ApiKeyIdentity.Find(_security, presented) is { } identity)
        {
            return Task.FromResult(AuthenticateResult.Success(CreateTicket(identity)));
        }

        Logger.LogWarning("Invalid API key from {RemoteIp} for {Path}", Context.Connection.RemoteIpAddress, Request.Path);
        return Task.FromResult(AuthenticateResult.Fail("Invalid API key"));
    }

    /// <summary>
    /// Browsers cannot set headers on WebSocket/SSE requests, so SignalR sends the key as <c>access_token</c>.
    /// Only accept it there: query strings end up in proxy and access logs.
    /// </summary>
    private static bool AllowsQueryToken(HttpRequest request) =>
        request.Path.StartsWithSegments(ApiKeyDefaults.HubPathPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>A valid key without the needed role.</summary>
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        _audit.Record("access.denied", Request.Path.ToUriComponent(), "forbidden", Request.Method);
        return base.HandleForbiddenAsync(properties);
    }

    private AuthenticationTicket CreateTicket(ApiKeyIdentity caller)
    {
        var claims = caller.Roles.Select(r => new Claim(ClaimTypes.Role, r.ToString())).Prepend(new Claim(ClaimTypes.Name, caller.Name));
        return new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name);
    }
}
