using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace SkiJobControl.LoadTest;

/// <summary>One Console and some Hosts, each a process of its own. Their logs go to files in the store's folder.</summary>
public sealed class RunningSystem : IDisposable
{
    public const string ApiKey = "load-test-key-0123456789";

    private readonly List<Process> _processes = [];
    private readonly Dictionary<string, string> _environment;
    private readonly HttpClient _http;
    private readonly int _grpcPort = FreePort();

    private RunningSystem(JobStore store, int hosts, int pool, Dictionary<string, string> environment)
    {
        _environment = environment;
        var httpPort = FreePort();
        _http = new HttpClient { BaseAddress = new Uri($"http://localhost:{httpPort}"), DefaultRequestHeaders = { { "X-Api-Key", ApiKey } } };
        Console = Start(store, "Console", "console", new()
        {
            ["Security__ApiKey"] = ApiKey, ["Security__RateLimitPerMinute"] = "0",
            ["ASPNETCORE_CONTENTROOT"] = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Dll("Console"))!, "../../..")), // has the web files
            ["Console__HttpPort"] = httpPort.ToString(), ["Console__GrpcPort"] = _grpcPort.ToString()
        });
        Hosts = Enumerable.Range(1, hosts).Select(i => Start(store, "Host", $"host-{i}", new()
        {
            ["Host__NodeId"] = $"load-{i}", ["Host__ApiKey"] = ApiKey, ["Host__ConsoleUrl"] = GrpcUrl, ["Host__MinPoolSize"] = pool.ToString(),
            ["Host__WorkerPath"] = "dotnet", ["Host__WorkerArguments"] = $"\"{Dll("Worker")}\""
        })).ToList();
    }

    public Process Console { get; }
    public IReadOnlyList<Process> Hosts { get; }
    public string Url => _http.BaseAddress!.ToString();
    public string GrpcUrl => $"http://localhost:{_grpcPort}";

    /// <summary>Returns when every Worker of every Host is ready.</summary>
    public static async Task<RunningSystem> StartAsync(JobStore store, int hosts, int pool, Dictionary<string, string>? environment = null)
    {
        var system = new RunningSystem(store, hosts, pool, environment ?? []);
        var end = DateTime.UtcNow.AddSeconds(60);
        while (!await system.IsReadyAsync(hosts, pool))
        {
            if (DateTime.UtcNow > end || system._processes.Any(p => p.HasExited))
            {
                var log = string.Join("\n", Directory.GetFiles(store.Folder, "*.log").SelectMany(f => ReadShared(f).TakeLast(15).Prepend($"--- {Path.GetFileName(f)}")));
                system.Dispose();
                throw new InvalidOperationException("The system did not start:\n" + log);
            }
            await Task.Delay(250);
        }
        System.Console.Error.WriteLine($"Console at {system.Url} (key {ApiKey})");
        return system;
    }

    private async Task<bool> IsReadyAsync(int hosts, int pool)
    {
        try
        {
            var nodes = await _http.GetFromJsonAsync<JsonElement>("api/control/nodes");
            return nodes.GetArrayLength() == hosts && nodes.EnumerateArray().All(n =>
                n.GetProperty("workers").EnumerateArray().Count(w => w.GetProperty("status").GetString() != "Starting") == pool);
        }
        catch (HttpRequestException) { return false; }
    }

    public async Task<IReadOnlyList<int>> WorkerIdsAsync() => (await _http.GetFromJsonAsync<JsonElement>("api/control/nodes")).EnumerateArray()
        .SelectMany(n => n.GetProperty("workers").EnumerateArray().Select(w => w.GetProperty("processId").GetInt32())).ToList();

    public async Task EnqueueAsync(string jobId, int workMs, bool fail = false)
    {
        var response = await _http.PostAsJsonAsync("api/jobs", new { jobId, jobType = "simulation", payload = JobStore.Payload(workMs, fail), maxRetries = 1 });
        response.EnsureSuccessStatusCode();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // The projects' own output, built with the same configuration and framework as this one.
    private static string Dll(string project)
    {
        var folder = AppContext.BaseDirectory.Replace("SkiJobControl.LoadTest", $"SkiJobControl.{project}", StringComparison.Ordinal);
        var dll = Path.Combine(folder, $"SkiJobControl.{project}.dll");
        return File.Exists(dll) ? dll : throw new FileNotFoundException($"{dll} not found. Build the whole solution first.");
    }

    private Process Start(JobStore store, string project, string name, Dictionary<string, string> settings)
    {
        // A folder without an appsettings.json, so that only these settings apply.
        var start = new ProcessStartInfo("dotnet", $"\"{Dll(project)}\"")
        {
            WorkingDirectory = store.Folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var (key, value) in settings.Concat(store.Settings).Concat(_environment)) start.Environment[key] = value;

        var process = Process.Start(start)!;
        _processes.Add(process);
        var log = TextWriter.Synchronized(new StreamWriter(new FileStream(Path.Combine(store.Folder, name + ".log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true });
        process.OutputDataReceived += (_, e) => log.WriteLine(e.Data);
        process.ErrorDataReceived += (_, e) => log.WriteLine(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static List<string> ReadShared(string file)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return [.. reader.ReadToEnd().Split('\n')];
    }

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already gone */ }
            process.WaitForExit();
            process.Dispose();
        }
        _http.Dispose();
    }
}

public static class Percentiles
{
    public static string Of(IEnumerable<double> milliseconds)
    {
        var sorted = milliseconds.Order().ToList();
        if (sorted.Count == 0) return "nothing measured";
        double At(double p) => sorted[(int)Math.Ceiling(p * sorted.Count) - 1];
        return $"p50 {At(0.5):0} ms, p95 {At(0.95):0} ms, max {sorted[^1]:0} ms ({sorted.Count})";
    }
}
