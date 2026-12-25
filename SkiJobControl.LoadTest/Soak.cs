using System.Diagnostics;
using SkiJobControl.Core.Models;

namespace SkiJobControl.LoadTest;

/// <summary>A steady load, every 20th job failing once and once more on its retry.</summary>
public static class Soak
{
    private const int FailEvery = 20;

    private sealed record Sample(double Minutes, double Console, double Host, double Worker, int ConsoleThreads, int HostThreads);

    public static async Task<int> RunAsync(JobStore store, int minutes, int hosts, int pool, int workMs, int rate)
    {
        // By default the runtime may let hundreds of MB of garbage pile up before it collects any, which looks just like a leak.
        // Collecting every 4 MB leaves only what is really in use; production processes will therefore be larger than shown here.
        using var system = await RunningSystem.StartAsync(store, hosts, pool, new() { ["DOTNET_GCgen0size"] = "400000" }); // hexadecimal
        var workers = (await system.WorkerIdsAsync()).Select(Process.GetProcessById).ToList();
        var samples = new List<Sample>();
        var time = Stopwatch.StartNew();
        var nextSample = TimeSpan.Zero;
        var queued = 0;
        Console.WriteLine($"{"min",5} {"queued",7}   MB: {"Console",7} {"Host",6} {"Worker",6}   threads: Console Host");
        while (time.Elapsed < TimeSpan.FromMinutes(minutes))
        {
            await system.EnqueueAsync($"S_{queued}", workMs, fail: queued % FailEvery == 0);
            queued++;
            if (time.Elapsed >= nextSample)
            {
                var s = Take(time.Elapsed.TotalMinutes, system, workers);
                samples.Add(s);
                if (samples.Count % 10 == 1) Print(s, queued);
                nextSample += TimeSpan.FromSeconds(Math.Clamp(minutes, 1, 10));
            }
            var due = TimeSpan.FromSeconds((double)queued / rate) - time.Elapsed;
            if (due > TimeSpan.Zero) await Task.Delay(due);
        }
        Print(Take(time.Elapsed.TotalMinutes, system, workers), queued);
        await store.WaitUntilDoneAsync(TimeSpan.FromSeconds(90)); // retries wait a few seconds

        // The first part is warm-up: caches, connection pools and the JIT fill up.
        var steady = samples.Where(s => s.Minutes >= minutes / 3.0).ToList();
        if (minutes >= 10) Console.WriteLine($"Growth in the last two thirds, MB per hour: Console {PerHour(steady, s => s.Console):+0.0;-0.0}, " +
            $"Host {PerHour(steady, s => s.Host):+0.0;-0.0}, Worker {PerHour(steady, s => s.Worker):+0.0;-0.0}");

        var jobs = (await store.LoadFinishedAsync()).ToDictionary(j => j.JobId);
        var wrong = Enumerable.Range(0, queued).Where(i => !(jobs.TryGetValue($"S_{i}", out var j)
            && (i % FailEvery == 0 ? j is { Status: JobStatus.Failed, Executions: 2 } : j is { Status: JobStatus.Succeeded, Executions: 1 }))).ToList();
        var restarted = system.Hosts.Count(h => h.HasExited) + workers.Count(w => w.HasExited);
        Console.WriteLine($"{queued} jobs queued, {wrong.Count} not run exactly as expected; {restarted} process(es) died");
        foreach (var i in wrong.Take(10)) Console.WriteLine($"  S_{i}: {(jobs.TryGetValue($"S_{i}", out var j) ? $"{j.Status}, {j.Executions} execution(s), first started {j.StartedUtc:HH:mm:ss.fff}" : "never started")}");
        if (wrong.Count > 0) store.KeepLogs();
        return wrong.Count == 0 && restarted == 0 ? 0 : 1;
    }

    private static Sample Take(double minutes, RunningSystem system, List<Process> workers)
    {
        foreach (var p in workers.Concat(system.Hosts).Append(system.Console)) p.Refresh();
        static double Mb(Process p) => p.HasExited ? 0 : p.WorkingSet64 / 1048576.0;
        return new Sample(minutes, Mb(system.Console), system.Hosts.Average(Mb), workers.Average(Mb), system.Console.Threads.Count, system.Hosts[0].Threads.Count);
    }

    private static void Print(Sample s, int queued) =>
        Console.WriteLine($"{s.Minutes,5:0.0} {queued,7}       {s.Console,7:0.0} {s.Host,6:0.0} {s.Worker,6:0.0}            {s.ConsoleThreads,7} {s.HostThreads,4}");

    /// <summary>Slope of the least-squares line.</summary>
    private static double PerHour(List<Sample> samples, Func<Sample, double> value)
    {
        if (samples.Count < 2) return 0;
        var (x, y) = (samples.Average(s => s.Minutes), samples.Average(value));
        return 60 * samples.Sum(s => (s.Minutes - x) * (value(s) - y)) / samples.Sum(s => (s.Minutes - x) * (s.Minutes - x));
    }
}
