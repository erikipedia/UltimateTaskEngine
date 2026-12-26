using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>A statement that is run once for each row.</summary>
/// <param name="Sql">Makes the SQL from the names of its parameters.</param>
/// <param name="Order">
/// The column that each parameter gets its value from, in the order in which the SQL uses them, because some database
/// libraries go by position and not by name.
/// </param>
internal sealed record RowStatement(Func<string[], string> Sql, int[] Order);

/// <summary>
/// Runs a statement for many rows in one round trip, and tells how many database rows each one changed. How that's
/// done depends on the database's library. Without a way, it sends one row at a time.
/// </summary>
internal sealed class RowSender(
    DbConnection connection, DbTransaction transaction, DatabaseSyntax syntax, Table table, string target, ILogger logger) : IAsyncDisposable
{
    private const int MaxRows = 500;

    // Servers limit the size of what they're sent.
    private const int MaxCharacters = 1_000_000;

    // Longer texts than this need Oracle's large types, which can't be sent as arrays.
    private const int MaxOracleArrayText = 4000;

    // Only used to make parameters, which a batch can't always do.
    private readonly DbCommand _maker = connection.CreateCommand();
    private readonly Dictionary<RowStatement, DbCommand> _single = [];

    /// <summary>Divides the table's rows into batches of row numbers, starting with 0.</summary>
    public IEnumerable<int[]> GetBatches()
    {
        var batch = new List<int>();
        var characters = 0L;
        for (var i = 0; i < table.Rows.Count; i++)
        {
            var size = table.Rows[i].Sum(cell => cell is string text ? (long)text.Length : 0);
            if (batch.Count == MaxRows || (batch.Count > 0 && characters + size > MaxCharacters))
            {
                yield return [.. batch];
                batch.Clear();
                characters = 0;
            }

            batch.Add(i);
            characters += size;
        }

        if (batch.Count > 0)
        {
            yield return [.. batch];
        }
    }

    /// <summary>Runs the statement for these rows, in order.</summary>
    /// <returns>How many database rows each one changed.</returns>
    public async Task<long[]> RunAsync(RowStatement statement, int[] rows, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (syntax.IsMySql)
        {
            return Check(await RunJoinedAsync(statement, rows, cancellationToken), rows);
        }

        if (connection.CanCreateBatch)
        {
            return Check(await RunBatchAsync(statement, rows, cancellationToken), rows);
        }

        if (syntax.IsOracle && rows.Length > 1
            && _maker.GetType().GetProperty("ArrayBindCount") is { } count
            && _maker.GetType().GetProperty("ArrayBindRowsAffected") is { } affected
            && !rows.Any(r => table.Rows[r].Any(cell => cell is string { Length: > MaxOracleArrayText })))
        {
            return Check(await RunArraysAsync(statement, rows, count, affected, cancellationToken), rows);
        }

        return Check(await RunSingleAsync(statement, rows, cancellationToken), rows);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var command in _single.Values)
        {
            await command.DisposeAsync();
        }

        await _maker.DisposeAsync();
    }

    private static long[] Check(long[] counts, int[] rows) => counts.Length == rows.Length
        ? counts
        : throw new InvalidOperationException(
            $"The database answered for {counts.Length} of {rows.Length} rows, so it isn't known what was written. Nothing was kept.");

    private string[] Names(int count, int first = 0) =>
        [.. Enumerable.Range(first, count).Select(i => string.Create(CultureInfo.InvariantCulture, $"{syntax.ParameterPrefix}p{i}"))];

    private DbParameter NewParameter(string name, object? value)
    {
        var parameter = _maker.CreateParameter();
        parameter.ParameterName = name;
        syntax.SetValue(parameter, value);
        return parameter;
    }

    // The usual way in .NET, for SQL Server, PostgreSQL and others.
    private async Task<long[]> RunBatchAsync(RowStatement statement, int[] rows, CancellationToken cancellationToken)
    {
        await using var batch = connection.CreateBatch();
        batch.Transaction = transaction;
        var names = Names(statement.Order.Length);
        var sql = statement.Sql(names);
        foreach (var row in rows)
        {
            var command = batch.CreateBatchCommand();
            command.CommandText = sql;
            for (var i = 0; i < names.Length; i++)
            {
                command.Parameters.Add(NewParameter(names[i], table.Rows[row][statement.Order[i]]));
            }

            batch.BatchCommands.Add(command);
        }

        try
        {
            await batch.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (DbException exception)
        {
            var failed = exception.BatchCommand is { } command ? batch.BatchCommands.IndexOf(command) : -1;
            Failed(failed < 0 ? rows : [rows[failed]]);
            throw;
        }

        return [.. batch.BatchCommands.Select(c => (long)c.RecordsAffected)];
    }

    // MySQL's library can do batches, but doesn't tell the count of each command. The server does.
    private async Task<long[]> RunJoinedAsync(RowStatement statement, int[] rows, CancellationToken cancellationToken)
    {
        await using var command = DatabaseValues.CreateCommand(connection, "", transaction);
        var sql = new StringBuilder();
        foreach (var row in rows)
        {
            var names = Names(statement.Order.Length, command.Parameters.Count);
            sql.Append(statement.Sql(names)).Append("; SELECT ROW_COUNT();\n");
            for (var i = 0; i < names.Length; i++)
            {
                command.Parameters.Add(NewParameter(names[i], table.Rows[row][statement.Order[i]]));
            }
        }

        command.CommandText = sql.ToString();
        var counts = new List<long>(rows.Length);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            do
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    counts.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
                }
            }
            while (await reader.NextResultAsync(cancellationToken));
        }
        catch (DbException)
        {
            Failed(rows);
            throw;
        }

        return [.. counts];
    }

    // Oracle takes a list of values for each parameter. .NET has no common way for that.
    private async Task<long[]> RunArraysAsync(
        RowStatement statement, int[] rows, PropertyInfo count, PropertyInfo affected, CancellationToken cancellationToken)
    {
        var names = Names(statement.Order.Length);
        await using var command = DatabaseValues.CreateCommand(connection, statement.Sql(names), transaction);
        count.SetValue(command, rows.Length);
        for (var i = 0; i < names.Length; i++)
        {
            var column = statement.Order[i];
            var parameter = command.CreateParameter();
            parameter.ParameterName = names[i];

            // It can't tell the type from a list.
            parameter.DbType = table.Columns[column].Type switch
            {
                ColumnType.Integer => DbType.Int64,
                ColumnType.Decimal => DbType.Decimal,
                ColumnType.Double => DbType.Double,
                ColumnType.Boolean => DbType.Int32,
                ColumnType.Date => DbType.Date,
                ColumnType.DateTime => DbType.DateTime,
                _ => DbType.String,
            };
            parameter.Value = rows.Select(r => syntax.ToParameter(table.Rows[r][column])).ToArray();
            command.Parameters.Add(parameter);
        }

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (DbException)
        {
            Failed(rows);
            throw;
        }

        return (long[]?)affected.GetValue(command) ?? [];
    }

    private async Task<long[]> RunSingleAsync(RowStatement statement, int[] rows, CancellationToken cancellationToken)
    {
        if (!_single.TryGetValue(statement, out var command))
        {
            var names = Names(statement.Order.Length);
            command = _single[statement] = DatabaseValues.CreateCommand(connection, statement.Sql(names), transaction);
            foreach (var name in names)
            {
                DatabaseValues.AddParameter(command, syntax, name);
            }
        }

        var counts = new long[rows.Length];
        for (var r = 0; r < rows.Length; r++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var i = 0; i < statement.Order.Length; i++)
            {
                syntax.SetValue(command.Parameters[i], table.Rows[rows[r]][statement.Order[i]]);
            }

            try
            {
                counts[r] = await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (DbException)
            {
                Failed([rows[r]]);
                throw;
            }
        }

        return counts;
    }

    // Logged rather than wrapped, so that retry rules still see the database's own exception.
    private void Failed(int[] rows)
    {
        if (rows.Length == 1)
        {
            logger.LogError("Row {Row} couldn't be written to {Table}. Nothing was written", rows[0] + 1, target);
        }
        else
        {
            logger.LogError(
                "One of the rows {First} to {Last} couldn't be written to {Table}. Nothing was written", rows[0] + 1, rows[^1] + 1, target);
        }
    }
}
