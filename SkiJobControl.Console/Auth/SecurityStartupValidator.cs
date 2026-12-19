using SkiJobControl.Console.Options;

namespace SkiJobControl.Console.Auth;

/// <summary>Fail-fast checks so an insecure configuration cannot silently reach production.</summary>
public static class SecurityStartupValidator
{
    /// <summary>Returns a description of the problem, or <c>null</c> when the configuration is acceptable.</summary>
    public static string? Validate(SecurityOptions security, bool isDevelopment)
    {
        if (isDevelopment) return null;

        if (!security.IsEnabled)
        {
            return security.AllowAnonymous
                ? null
                : "Security:ApiKey must be configured outside Development (or set Security:AllowAnonymous=true when an upstream proxy authenticates requests).";
        }

        return security.ApiKey!.Length < SecurityOptions.MinApiKeyLength
            ? $"Security:ApiKey must be at least {SecurityOptions.MinApiKeyLength} characters."
            : null;
    }
}
