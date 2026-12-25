using System.Threading.Channels;
using SkiJobControl.Core.Models;
using SkiJobControl.Core.Repositories;

namespace SkiJobControl.Console.Services;

/// <summary>
/// Stores system events in the background: whoever writes one, e.g. a node's gRPC session, must not wait for the store.
/// While the store is unreachable the newest <see cref="Capacity"/> events are kept.
/// </summary>
public sealed class SystemEventWriter(ISystemEventStore store, TimeProvider time, ILogger<SystemEventWriter> logger) : BackgroundService
{
    public const int Capacity = 1000;
    private const int BatchSize = 100;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly Channel<SystemEventRecord> _queue = Channel.CreateBounded<SystemEventRecord>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public void Enqueue(SystemEventRecord e) => _queue.Writer.TryWrite(e);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var batch = new List<SystemEventRecord>();
        try
        {
            while (batch.Count > 0 || await _queue.Reader.WaitToReadAsync(stoppingToken))
            {
                Fill(batch);
                try
                {
                    await store.AppendAsync(batch, stoppingToken);
                    batch.Clear();
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not store {Count} system event(s); trying again in {Delay}", batch.Count, RetryDelay);
                    await Task.Delay(RetryDelay, time, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) { }

        // Stopping: one attempt to store what is left.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            while (Fill(batch) > 0)
            {
                await store.AppendAsync(batch, limit.Token);
                batch.Clear();
            }
        }
        catch (Exception ex) { logger.LogWarning(ex, "Some system events were not stored"); }
    }

    private int Fill(List<SystemEventRecord> batch)
    {
        while (batch.Count < BatchSize && _queue.Reader.TryRead(out var e)) batch.Add(e);
        return batch.Count;
    }
}
