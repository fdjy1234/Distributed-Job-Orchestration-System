using System.Diagnostics;
using SkiJobControl.LoadTest;

const string Usage = """
    Measures what this machine can do with real Console, Host and Worker processes. Build the solution first (-c Release).

      throughput [--hosts 1,2,4] [--pool 4] [--work-ms 0] [--backlog 20000] [--seconds 20]
          Finished jobs per second while there is always more to do.
      latency    [--hosts 2] [--pool 4] [--work-ms 0] [--jobs 50] [--backlog 0]
          Time from queuing a single job on an idle system until it starts and until it has finished.
      nodes      [--count 50,200,500] [--browsers 3] [--seconds 20]
          Load of the Console with simulated Hosts, and how long a status takes to reach a browser.
      soak       [--minutes 30] [--hosts 2] [--pool 4] [--work-ms 200] [--rate 5]
          Memory over time, and whether every job ran exactly once.

    Jobs are kept in a temporary file, or in the Oracle database named by SKIJOB_LOAD_ORACLE. That must be a test
    database without any jobs: they would be run, and all jobs are deleted afterwards.
    """;

if (args.Length == 0 || args.Length % 2 == 0)
{
    Console.WriteLine(Usage);
    return 1;
}

var options = new Dictionary<string, string>();
for (var i = 1; i < args.Length; i += 2) options[args[i].TrimStart('-')] = args[i + 1];
string Take(string name, string fallback) => options.Remove(name, out var value) ? value : fallback;
int Int(string name, int fallback) => int.Parse(Take(name, fallback.ToString()));
int[] List(string name, string fallback) => Take(name, fallback).Split(',').Select(int.Parse).ToArray();
void NoOthers()
{
    if (options.Count > 0) throw new ArgumentException($"Unknown option: --{options.Keys.First()}");
}

await using var store = await JobStore.OpenAsync(Environment.GetEnvironmentVariable("SKIJOB_LOAD_ORACLE"));
Console.WriteLine($"{store.Name} store, {Environment.ProcessorCount} CPUs, {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 30} GB RAM, {Environment.OSVersion}");

switch (args[0])
{
    case "throughput":
    {
        var (hosts, pool, workMs, backlog, seconds) = (List("hosts", "1,2,4"), Int("pool", 4), Int("work-ms", 0), Int("backlog", 20000), Int("seconds", 20));
        NoOthers();
        Console.WriteLine($"{"Hosts",5} {"Workers",7} {"jobs/s",8} {"backlog",8}");
        foreach (var count in hosts)
        {
            await store.ClearAsync();
            await store.SeedAsync(backlog, workMs);
            using var system = await RunningSystem.StartAsync(store, count, pool);
            await Task.Delay(3000); // the first jobs of a process are slow

            var (before, time) = (await store.Jobs.GetQueueStatsAsync(), Stopwatch.StartNew());
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            var after = await store.Jobs.GetQueueStatsAsync();
            var rate = (after.Succeeded - before.Succeeded) / time.Elapsed.TotalSeconds;
            Console.WriteLine($"{count,5} {count * pool,7} {rate,8:0.0} {before.Pending,8}{(after.Pending == 0 ? "  ran out of jobs: use a larger --backlog" : "")}");
        }
        return 0;
    }
    case "latency":
    {
        var (hosts, pool, workMs, jobs, backlog) = (Int("hosts", 2), Int("pool", 4), Int("work-ms", 0), Int("jobs", 50), Int("backlog", 0));
        NoOthers();
        await store.SeedAsync(backlog, 0, finished: true);
        using var system = await RunningSystem.StartAsync(store, hosts, pool);
        await system.EnqueueAsync("WARMUP", workMs);
        await Task.Delay(4000);
        var queued = new Dictionary<string, DateTime>();
        for (var i = 0; i < jobs; i++)
        {
            queued[$"L_{i}"] = DateTime.UtcNow;
            await system.EnqueueAsync($"L_{i}", workMs);
            await Task.Delay(300 + Random.Shared.Next(400));
        }
        await store.WaitUntilDoneAsync(TimeSpan.FromSeconds(60));
        var all = (await store.LoadFinishedAsync()).Where(j => queued.ContainsKey(j.JobId)).ToList();
        Console.WriteLine("queued -> started:  " + Percentiles.Of(all.Select(j => (j.StartedUtc - queued[j.JobId]).TotalMilliseconds)));
        Console.WriteLine("queued -> finished: " + Percentiles.Of(all.Select(j => (j.FinishedUtc - queued[j.JobId]).TotalMilliseconds)));
        return all.Count == jobs ? 0 : 1;
    }
    case "nodes":
    {
        var (counts, browsers, seconds) = (List("count", "50,200,500"), Int("browsers", 3), Int("seconds", 20));
        NoOthers();
        return await NodeLoad.RunAsync(store, counts, browsers, seconds);
    }
    case "soak":
    {
        var (minutes, hosts, pool, workMs, rate) = (Int("minutes", 30), Int("hosts", 2), Int("pool", 4), Int("work-ms", 200), Int("rate", 5));
        NoOthers();
        return await Soak.RunAsync(store, minutes, hosts, pool, workMs, rate);
    }
    default:
        Console.WriteLine(Usage);
        return 1;
}
