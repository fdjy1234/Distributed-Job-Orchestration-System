using Dapper;
using SkiJobControl.Core.Models;

namespace SkiJobControl.Core.Repositories;

/// <summary>Events in the <c>system_events</c> table.</summary>
public sealed class OracleSystemEventStore(string connectionString) : ISystemEventStore
{
    public Task AppendAsync(IReadOnlyList<SystemEventRecord> events, CancellationToken ct = default) =>
        OracleSupport.InTransactionAsync(connectionString, ct, async (connection, transaction) =>
        {
            foreach (var e in events)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO system_events (event_level, message, event_time) VALUES (:eventLevel, :message, :eventTime)",
                    new { eventLevel = e.Level, message = JobRetryPolicy.TruncateError(e.Message), eventTime = new TimestampParameter(e.TimestampUtc) },
                    transaction, cancellationToken: ct));
            }
            return events.Count;
        });

    public async Task<IReadOnlyList<SystemEventRecord>> ListAsync(int take, CancellationToken ct = default)
    {
        using var connection = await OracleSupport.OpenAsync(connectionString, ct);
        return (await connection.QueryAsync<SystemEventRecord>(new CommandDefinition(@"
            SELECT event_level AS ""Level"", message AS Message, event_time AS TimestampUtc FROM system_events
            ORDER BY event_time DESC, event_id DESC FETCH FIRST :maxRows ROWS ONLY", new { maxRows = take }, cancellationToken: ct))).ToList();
    }

    public async Task<int> DeleteAsync(DateTime beforeUtc, int limit, CancellationToken ct = default)
    {
        using var connection = await OracleSupport.OpenAsync(connectionString, ct);
        return await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM system_events WHERE event_time < :before AND ROWNUM <= :maxRows",
            new { before = beforeUtc, maxRows = limit }, cancellationToken: ct));
    }
}
