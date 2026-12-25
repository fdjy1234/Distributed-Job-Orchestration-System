using SkiJobControl.Console.Options;
using SkiJobControl.Console.Services;

namespace SkiJobControl.Console.Auth;

/// <summary>Fail-fast checks so an insecure configuration cannot silently reach production.</summary>
public static class SecurityStartupValidator
{
    /// <summary>Returns a description of the problem, or <c>null</c> when the configuration is acceptable.</summary>
    public static string? Validate(SecurityOptions security, bool isDevelopment)
    {
        if (ValidateKeys(security) is { } problem) return problem;
        if (isDevelopment) return null;

        if (!security.IsEnabled)
        {
            return security.AllowAnonymous
                ? null
                : "Security:ApiKey or Security:Keys must be configured outside Development (or set Security:AllowAnonymous=true when an upstream proxy authenticates requests).";
        }

        if (!string.IsNullOrWhiteSpace(security.ApiKey) && security.ApiKey.Length < SecurityOptions.MinApiKeyLength)
        {
            return $"Security:ApiKey must be at least {SecurityOptions.MinApiKeyLength} characters.";
        }

        return security.Keys.FirstOrDefault(k => k.Key.Length < SecurityOptions.MinApiKeyLength) is { } tooShort
            ? $"Security:Keys: the key of '{tooShort.Name}' must be at least {SecurityOptions.MinApiKeyLength} characters."
            : null;
    }

    /// <summary>Mistakes that would lock somebody out, or leave it unclear who did something. Messages never contain a key.</summary>
    private static string? ValidateKeys(SecurityOptions security)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(security.ApiKey))
        {
            names.Add(SecurityOptions.SharedKeyName);
            keys.Add(security.ApiKey);
        }

        for (var i = 0; i < security.Keys.Count; i++)
        {
            var entry = security.Keys[i];
            var at = $"Security:Keys:{i}";
            if (!Identifiers.IsValid(entry.Name)) return $"{at}:Name: {Identifiers.ErrorMessage}";
            if (string.IsNullOrWhiteSpace(entry.Key)) return $"{at}:Key ('{entry.Name}') is missing.";
            if (entry.Role is not { } role || !Enum.IsDefined(role)) return $"{at}:Role ('{entry.Name}') must be Viewer, Operator or Host.";
            if (!names.Add(entry.Name)) return $"{at}:Name '{entry.Name}' is already used (the shared Security:ApiKey is named '{SecurityOptions.SharedKeyName}').";
            if (!keys.Add(entry.Key)) return $"{at}:Key ('{entry.Name}') is already used by another entry or by Security:ApiKey.";
        }
        return null;
    }
}
