using System.Data;
using Dapper;
using Oracle.ManagedDataAccess.Client;

namespace SkiJobControl.Core.Repositories;

/// <summary>What the Oracle repositories have in common.</summary>
internal static class OracleSupport
{
    static OracleSupport() => SqlMapper.AddTypeHandler(new UtcDateTimeHandler());

    public static async Task<OracleConnection> OpenAsync(string connectionString, CancellationToken ct)
    {
        var connection = new OracleConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Commits when <paramref name="body"/> returns and rolls back when it throws.</summary>
    public static async Task<T> InTransactionAsync<T>(string connectionString, CancellationToken ct, Func<OracleConnection, OracleTransaction, Task<T>> body)
    {
        using var connection = await OpenAsync(connectionString, ct);
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            var result = await body(connection, transaction);
            await transaction.CommitAsync(ct);
            return result;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>TIMESTAMP columns have no time zone; ours always hold UTC, and clients must be told.</summary>
    private sealed class UtcDateTimeHandler : SqlMapper.TypeHandler<DateTime>
    {
        public override DateTime Parse(object value) => DateTime.SpecifyKind(Convert.ToDateTime(value), DateTimeKind.Utc);
        public override void SetValue(IDbDataParameter parameter, DateTime value) => parameter.Value = value;
    }
}

/// <summary>Dapper binds strings as VARCHAR2, which the driver limits to 32767 characters; the API accepts larger payloads.</summary>
internal sealed class ClobParameter(string value) : SqlMapper.ICustomQueryParameter
{
    public void AddParameter(IDbCommand command, string name) =>
        command.Parameters.Add(new OracleParameter(name, OracleDbType.Clob) { Value = value });
}

/// <summary>Dapper binds DateTime as DATE, which has no fractions of a second.</summary>
internal sealed class TimestampParameter(DateTime value) : SqlMapper.ICustomQueryParameter
{
    public void AddParameter(IDbCommand command, string name) =>
        command.Parameters.Add(new OracleParameter(name, OracleDbType.TimeStamp) { Value = value });
}
