using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using SkiJobControl.Console.Options;
using SkiJobControl.Console.Services;

namespace SkiJobControl.Console.Auth;

/// <summary>
/// The API keys in use. Follows <c>appsettings*.json</c> while the Console runs: a key that is removed, or gets another name or role,
/// also ends the connections opened with it. A file with a mistake changes nothing, so a typo can neither lock everybody out nor let everybody in.
/// Other <c>Security</c> settings still need a restart.
/// </summary>
public sealed class ApiKeys : IDisposable
{
    private sealed record Connection(string? Key, ApiKeyIdentity Identity, Action End);

    private readonly IConfiguration _configuration;
    private readonly bool _isDevelopment;
    private readonly ISystemEventLog _events;
    private readonly ILogger<ApiKeys> _logger;
    private readonly ConcurrentDictionary<object, Connection> _connections = new();
    private readonly Lock _applying = new();
    private readonly IDisposable _subscription;
    private volatile SecurityOptions _current;

    /// <exception cref="InvalidOperationException">The configuration is not acceptable; the Console must not start.</exception>
    public ApiKeys(IConfiguration configuration, IHostEnvironment environment, ISystemEventLog events, ILogger<ApiKeys> logger)
    {
        _configuration = configuration;
        _isDevelopment = environment.IsDevelopment();
        _events = events;
        _logger = logger;
        _current = Read();
        if (SecurityStartupValidator.Validate(_current, _isDevelopment) is { } problem) throw new InvalidOperationException(problem);

        // A file that is not valid JSON is not announced as a change, so without this nobody would hear about it.
        foreach (var file in (configuration as IConfigurationRoot)?.Providers.OfType<FileConfigurationProvider>() ?? [])
            file.Source.OnLoadException = context => Refuse($"{Path.GetFileName(context.Provider.Source.Path)} cannot be read{Line(context.Exception)}.");
        _subscription = ChangeToken.OnChange(configuration.GetReloadToken, Apply);
    }

    public bool IsEnabled => _current.IsEnabled;

    /// <summary>Whose key this is, or null if it is none. Everybody is <see cref="ApiKeyIdentity.Anonymous"/> while authentication is off.</summary>
    public ApiKeyIdentity? Identify(string? presented)
    {
        var current = _current;
        return current.IsEnabled ? ApiKeyIdentity.Find(current, presented) : ApiKeyIdentity.Anonymous;
    }

    /// <summary>Calls <paramref name="end"/> once the key no longer stands for <paramref name="identity"/>. Dispose when the connection ends.</summary>
    public IDisposable EndWhenRevoked(string? key, ApiKeyIdentity identity, Action end)
    {
        var registration = new Registration(_connections);
        var connection = new Connection(key, identity, end);
        _connections[registration] = connection;
        if (IsRevoked(connection)) end(); // changed since it was authenticated
        return registration;
    }

    private sealed class Registration(ConcurrentDictionary<object, Connection> connections) : IDisposable
    {
        public void Dispose() => connections.TryRemove(this, out _);
    }

    private bool IsRevoked(Connection connection) =>
        Identify(connection.Key) is not { } now || now.Name != connection.Identity.Name || !now.Roles.SequenceEqual(connection.Identity.Roles);

    private SecurityOptions Read() => _configuration.GetSection(SecurityOptions.SectionName).Get<SecurityOptions>() ?? new SecurityOptions();

    private void Apply()
    {
        lock (_applying)
        {
            SecurityOptions next;
            try { next = Read(); }
            catch (InvalidOperationException ex) // a value of the wrong type
            {
                Refuse(ex.Message);
                return;
            }
            if (_current.IsEnabled && !next.IsEnabled)
            {
                Refuse("no key is configured. Authentication can only be turned off by a restart.");
                return;
            }
            if (SecurityStartupValidator.Validate(next, _isDevelopment) is { } problem)
            {
                Refuse(problem);
                return;
            }
            if (Describe(_current, next) is not { } changes) return; // something else in the file
            _current = next;
            _logger.LogInformation("API keys changed: {Changes}", changes);
            Tell(SystemEventLevel.Info, $"API keys changed: {changes}");
        }

        foreach (var connection in _connections.Values.Where(IsRevoked))
        {
            try { connection.End(); }
            catch (Exception ex) { _logger.LogError(ex, "Cannot end a connection of '{Name}', whose key was changed", connection.Identity.Name); }
        }
    }

    private void Refuse(string problem)
    {
        _logger.LogError("API keys were not changed, the previous ones stay in use: {Problem}", problem);
        Tell(SystemEventLevel.Error, $"API keys were not changed, the previous ones stay in use: {problem}");
    }

    private void Tell(SystemEventLevel level, string message) => _ = _events.WriteAsync(level, message); // reports its own failures

    /// <summary>The names, never the keys; null if nothing changed.</summary>
    private static string? Describe(SecurityOptions before, SecurityOptions after)
    {
        var (old, now) = (ByName(before), ByName(after));
        var parts = new[]
        {
            ("added", now.Keys.Except(old.Keys)),
            ("removed", old.Keys.Except(now.Keys)),
            ("changed", now.Keys.Where(name => old.TryGetValue(name, out var was) && was != now[name])),
        }.Select(p => (p.Item1, Names: string.Join(", ", p.Item2))).Where(p => p.Names.Length > 0).Select(p => $"{p.Item1} {p.Names}").ToList();
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static Dictionary<string, (string Key, ApiKeyRole? Role)> ByName(SecurityOptions security)
    {
        var keys = security.Keys.ToDictionary(k => k.Name, k => (k.Key, k.ParsedRole));
        if (!string.IsNullOrWhiteSpace(security.ApiKey)) keys[SecurityOptions.SharedKeyName] = (security.ApiKey, null);
        return keys;
    }

    /// <summary>Only where the mistake is: the parser's message can quote the text there, which may be a key.</summary>
    private static string Line(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is JsonException { LineNumber: { } line }) return $" (line {line + 1})";
        return "";
    }

    public void Dispose() => _subscription.Dispose();
}
