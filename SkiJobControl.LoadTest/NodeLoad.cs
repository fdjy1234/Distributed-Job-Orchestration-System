using System.Collections.Concurrent;
using System.Diagnostics;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.SignalR.Client;
using SkiJobControl.Protos;

namespace SkiJobControl.LoadTest;

/// <summary>Many Hosts at once are simulated: only their connection and their status every 2 seconds, like a real Host.</summary>
public static class NodeLoad
{
    private const int Workers = 4;

    private sealed record StatusUpdate(string NodeId);

    public static async Task<int> RunAsync(JobStore store, int[] counts, int browsers, int seconds)
    {
        Console.WriteLine($"{"Nodes",5} {"CPU %",6} {"RAM MB",7}   status -> browser");
        var lost = false;
        foreach (var count in counts)
        {
            using var system = await RunningSystem.StartAsync(store, 0, 0);
            var sent = new ConcurrentDictionary<string, long>();
            var delays = new ConcurrentBag<double>();
            var measuring = false;
            var connections = new List<HubConnection>();
            for (var i = 0; i < browsers; i++)
            {
                var hub = new HubConnectionBuilder()
                    .WithUrl(system.Url + "hubs/node", o => o.AccessTokenProvider = () => Task.FromResult<string?>(RunningSystem.ApiKey)).Build();
                hub.On<StatusUpdate>("UpdateNodeStatus", s =>
                {
                    if (Volatile.Read(ref measuring) && sent.TryGetValue(s.NodeId, out var at)) delays.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                });
                await hub.StartAsync();
                await hub.InvokeAsync("SubscribeToAll");
                connections.Add(hub);
            }

            using var stop = new CancellationTokenSource();
            var failures = 0;
            var nodes = Enumerable.Range(1, count).Select(i => Task.Run(async () =>
            {
                try { await SimulateHostAsync(system.GrpcUrl, $"node-{i}", sent, stop.Token); }
                catch (Exception) when (stop.IsCancellationRequested) { }
                catch (Exception) { Interlocked.Increment(ref failures); }
            })).ToList();
            await Task.Delay(6000); // connected and past the start-up peak

            system.Console.Refresh();
            var (cpu, time) = (system.Console.TotalProcessorTime, Stopwatch.StartNew());
            Volatile.Write(ref measuring, true);
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            Volatile.Write(ref measuring, false);
            system.Console.Refresh();
            var load = (system.Console.TotalProcessorTime - cpu) / time.Elapsed * 100; // 100 = one CPU
            var expected = count * browsers * time.Elapsed.TotalSeconds / 2;
            var received = delays.Count / expected;
            lost |= failures > 0 || received < 0.9;
            Console.WriteLine($"{count,5} {load,6:0} {system.Console.WorkingSet64 >> 20,7}   {Percentiles.Of(delays)}, {received:P0} arrived{(failures > 0 ? $", {failures} node(s) lost their connection" : "")}");

            stop.Cancel();
            await Task.WhenAll(nodes);
            foreach (var hub in connections) await hub.DisposeAsync();
        }
        return lost ? 1 : 0;
    }

    private static async Task SimulateHostAsync(string url, string nodeId, ConcurrentDictionary<string, long> sent, CancellationToken ct)
    {
        await Task.Delay(Random.Shared.Next(2000), ct); // real Hosts do not report in step
        using var channel = GrpcChannel.ForAddress(url);
        using var call = new JobControlService.JobControlServiceClient(channel).OpenSession(new Metadata { { "x-api-key", RunningSystem.ApiKey } }, cancellationToken: ct);
        var status = new NodeStatus { NodeId = nodeId, HostName = nodeId, Version = "load", PoolSize = Workers, CpuUsage = 10, RamUsageMb = 300, ActiveWorkers = Workers };
        for (var i = 0; i < Workers; i++) status.Workers.Add(new WorkerInfo { ProcessId = 1000 + i, Status = "Running" });
        while (true)
        {
            foreach (var worker in status.Workers) (worker.JobId, worker.Progress) = ($"JOB_{Random.Shared.Next()}", Random.Shared.Next(100));
            sent[nodeId] = Stopwatch.GetTimestamp();
            await call.RequestStream.WriteAsync(status, ct);
            await Task.Delay(2000, ct);
        }
    }
}
