using System.Collections.Concurrent;
using System.Diagnostics;

namespace SkiJobControl.Tests;

/// <summary>A real Host running as its own process.</summary>
internal sealed class HostProcess : IDisposable
{
    // The Host's own output (same configuration and framework): the copy next to the tests lacks assemblies
    // that the test project takes from the ASP.NET Core shared framework.
    private static readonly string HostDll = Path.Combine(
        AppContext.BaseDirectory.Replace($"{Path.DirectorySeparatorChar}SkiJobControl.Tests{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
            $"{Path.DirectorySeparatorChar}SkiJobControl.Host{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal),
        "SkiJobControl.Host.dll");

    private readonly Process _process;
    private bool _killed;
    private readonly ConcurrentQueue<string> _log = new();

    /// <param name="workingDirectory">Without an appsettings.json, so only <paramref name="settings"/> apply.</param>
    public HostProcess(string workingDirectory, Dictionary<string, string> settings)
    {
        var start = new ProcessStartInfo("dotnet", $"\"{HostDll}\"")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var (key, value) in settings) start.Environment[key] = value;
        _process = new Process { StartInfo = start };
        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) _log.Enqueue(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) _log.Enqueue(e.Data); };
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public string Log => string.Join("\n", _log);

    public bool HasLogged(string text) => _log.Any(l => l.Contains(text, StringComparison.Ordinal));

    public bool HasCrashed => !_killed && _process.HasExited;

    public void Kill(bool withWorkers)
    {
        _killed = true;
        _process.Kill(entireProcessTree: withWorkers);
    }

    public void Dispose()
    {
        try { _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* already gone */ }
        _process.Dispose();
    }
}
