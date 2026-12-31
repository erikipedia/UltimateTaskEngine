using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="DatabaseQueryTask"/>.</summary>
/// <param name="Database">The name under which the application registered the database.</param>
/// <param name="Sql">The query, in the database's own SQL.</param>
/// <param name="Parameters">
/// Values for the parameters in the query. Use these, and never put values into the SQL itself. A list, or a table with
/// one column, is for <c>IN (@ids)</c>.
/// </param>
/// <param name="Columns">
/// Types for columns where the database's own type isn't the right one, for example dates in SQLite, which stores
/// them as text. Other columns keep the database's type.
/// </param>
/// <param name="TimeoutSeconds">How long the database may take. Leave out for the database library's default.</param>
/// <param name="MaxRows">Fails if the query gives more rows than this, because the whole result is held in memory.</param>
public sealed record DatabaseQueryInput(
    string Database,
    string Sql,
    IReadOnlyDictionary<string, object?>? Parameters = null,
    IReadOnlyList<Column>? Columns = null,
    int? TimeoutSeconds = null,
    int? MaxRows = null);

/// <summary>Runs a query and returns its first result as a table.</summary>
[TaskType("database.query")]
public sealed class DatabaseQueryTask(DatabaseConnections databases) : ITask<DatabaseQueryInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(DatabaseQueryInput input, TaskContext context, CancellationToken cancellationToken)
    {
        DatabaseValues.CheckLimit(input.MaxRows);
        var (connection, syntax) = await databases.OpenAsync(input.Database, cancellationToken);
        await using var closing = connection;
        await using var command = DatabaseValues.CreateCommand(connection, input.Sql);
        command.CommandTimeout = input.TimeoutSeconds ?? command.CommandTimeout;
        ListParameters.Add(command, syntax, input.Parameters);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = GetColumns(reader, input.Columns ?? [], syntax);
        var rows = new List<IReadOnlyList<object?>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count == input.MaxRows)
            {
                // Closing it would otherwise read all the rest first.
                command.Cancel();
                try
                {
                    // Disposed here to catch the error. A second time does nothing.
                    // ReSharper disable once DisposeOnUsingVariable
                    await reader.DisposeAsync();
                }
                catch (DbException)
                {
                    // Some libraries report the cancellation here.
                }

                throw new InvalidDataException(
                    $"The query gives more than {input.MaxRows} rows, which is the limit. Narrow it down, or raise maxRows.");
            }

            var row = new object?[columns.Length];
            for (var i = 0; i < row.Length; i++)
            {
                try
                {
                    row[i] = DatabaseValues.ToCell(reader.GetValue(i), columns[i].Type);
                }
                catch (FormatException exception)
                {
                    throw new InvalidDataException(
                        $"In row {rows.Count + 1} of the result, column '{columns[i].Name}': {exception.Message}", exception);
                }
            }

            rows.Add(row);
        }

        context.Logger.LogInformation("Read {Rows} rows from database {Database}", rows.Count, input.Database);
        return Table.FromChecked(columns, rows);
    }

    private static Column[] GetColumns(DbDataReader reader, IReadOnlyList<Column> stated, DatabaseSyntax syntax)
    {
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        if (stated.FirstOrDefault(s => !names.Contains(s.Name, StringComparer.OrdinalIgnoreCase)) is { } unknown)
        {
            throw new ArgumentException(
                $"The result has no column '{unknown.Name}'. Its columns are: {string.Join(", ", names.Select(n => $"'{n}'"))}.");
        }

        return
        [
            .. names.Select((name, i) => new Column(
                name,
                stated.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Type
                    ?? DatabaseValues.GetType(name, reader.GetFieldType(i), reader.GetDataTypeName(i), syntax.IsOracle))),
        ];
    }
}

/// <summary>Input for <see cref="DatabaseExecuteTask"/>.</summary>
/// <param name="Database">The name under which the application registered the database.</param>
/// <param name="Sql">The statement, in the database's own SQL.</param>
/// <param name="Parameters">Values for the parameters in the SQL, as in <see cref="DatabaseQueryInput"/>.</param>
/// <param name="TimeoutSeconds">How long the database may take. Leave out for the database library's default.</param>
public sealed record DatabaseExecuteInput(
    string Database,
    string Sql,
    IReadOnlyDictionary<string, object?>? Parameters = null,
    int? TimeoutSeconds = null);

/// <summary>
/// Runs a statement that gives no rows, such as an UPDATE or a stored procedure, and returns how many rows it changed, or
/// -1 if the database doesn't say.
/// </summary>
/// <remarks>It has no transaction of its own, so if several statements must all happen or none, the SQL has to start one.</remarks>
[TaskType("database.execute")]
public sealed class DatabaseExecuteTask(DatabaseConnections databases) : ITask<DatabaseExecuteInput, long>
{
    /// <inheritdoc/>
    public async Task<long> ExecuteAsync(DatabaseExecuteInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var (connection, syntax) = await databases.OpenAsync(input.Database, cancellationToken);
        await using var closing = connection;
        await using var command = DatabaseValues.CreateCommand(connection, input.Sql);
        command.CommandTimeout = input.TimeoutSeconds ?? command.CommandTimeout;
        ListParameters.Add(command, syntax, input.Parameters);
        long changed = await command.ExecuteNonQueryAsync(cancellationToken);
        if (changed < 0)
        {
            context.Logger.LogInformation("Ran a statement in database {Database}", input.Database);
            return -1;
        }

        context.Logger.LogInformation("Changed {Rows} rows in database {Database}", changed, input.Database);
        return changed;
    }
}

/// <summary>What to do with each row.</summary>
public enum DatabaseWriteMode
{
    /// <summary>Add it. Not safe to retry unless the database refuses duplicates.</summary>
    Insert,

    /// <summary>Change the row with the same key. Rows that aren't in the database are counted, not added.</summary>
    Update,

    /// <summary>Change the row with the same key, or add it if there is none.</summary>
    Upsert,

    /// <summary>Add it if there is no row with the same key, and otherwise leave the existing row alone.</summary>
    InsertMissing,
}

/// <summary>Input for <see cref="DatabaseWriteTask"/>.</summary>
/// <param name="Database">The name under which the application registered the database.</param>
/// <param name="Rows">The rows. Their columns must be named like those in the database.</param>
/// <param name="TableName">The database table to write to.</param>
/// <param name="Mode">What to do with each row.</param>
/// <param name="Keys">The columns that identify a row, for every mode except insert.</param>
/// <param name="Schema">The table's schema, if it's not the default one.</param>
public sealed record DatabaseWriteInput(
    string Database,
    Table Rows,
    string TableName,
    DatabaseWriteMode Mode = DatabaseWriteMode.Insert,
    IReadOnlyList<string>? Keys = null,
    string? Schema = null);

/// <summary>What was written.</summary>
/// <param name="Inserted">How many rows were added.</param>
/// <param name="Updated">How many rows were changed, or already had these values.</param>
/// <param name="NotFound">How many rows of an update aren't in the database.</param>
/// <param name="Skipped">How many rows were left out because their key was there already, with <see cref="DatabaseWriteMode.InsertMissing"/>.</param>
public sealed record DatabaseWriteResult(long Inserted, long Updated, long NotFound, long Skipped = 0);

/// <summary>
/// Writes a table to a database, many rows at a time. Either all rows are written or none. An update whose key matches
/// more than one row in the database is an error.
/// </summary>
[TaskType("database.write")]
public sealed class DatabaseWriteTask(DatabaseConnections databases) : ITask<DatabaseWriteInput, DatabaseWriteResult>
{
    /// <inheritdoc/>
    public async Task<DatabaseWriteResult> ExecuteAsync(
        DatabaseWriteInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var columns = input.Rows.Columns;
        var keys = CheckKeys(input);
        var (connection, syntax) = await databases.OpenAsync(input.Database, cancellationToken);
        await using var closing = connection;

        // Without a commit, closing it undoes everything.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var target = syntax.Quote(input.Schema, input.TableName);
        var names = columns.Select(c => syntax.Quote(c.Name)).ToArray();
        var others = Enumerable.Range(0, columns.Count).Except(keys).ToArray();
        int[] all = [.. Enumerable.Range(0, columns.Count)];
        var list = string.Join(", ", names);

        var insert = new RowStatement(p => $"INSERT INTO {target} ({list}) VALUES ({string.Join(", ", p)})", all);

        // If there are only keys, setting one to itself still tells whether the row exists.
        var update = new RowStatement(
            p => $"UPDATE {target} SET {(others.Length > 0 ? Assign(others, p, 0, ", ") : $"{names[keys[0]]} = {names[keys[0]]}")} "
                + $"WHERE {Assign(keys, p, others.Length, " AND ")}",
            [.. others, .. keys]);

        // The database compares the keys, because it may see two as equal that .NET doesn't, for example "a" and "A".
        var from = syntax.IsOracle || syntax.IsMySql ? " FROM DUAL" : "";
        var insertMissing = new RowStatement(
            p => $"INSERT INTO {target} ({list}) SELECT {string.Join(", ", p.Take(all.Length))}{from} "
                + $"WHERE NOT EXISTS (SELECT 1 FROM {target} WHERE {Assign(keys, p, all.Length, " AND ")})",
            [.. all, .. keys]);

        long inserted = 0, updated = 0, notFound = 0, skipped = 0;
        await using var sender = new RowSender(connection, transaction, syntax, input.Rows, input.TableName, context.Logger);
        foreach (var batch in sender.GetBatches())
        {
            switch (input.Mode)
            {
                case DatabaseWriteMode.Insert:
                    await sender.RunAsync(insert, batch, cancellationToken);
                    inserted += batch.Length;
                    break;
                case DatabaseWriteMode.InsertMissing:
                    var existing = await RunAsync(insertMissing, batch);
                    inserted += batch.Length - existing.Length;
                    skipped += existing.Length;
                    break;
                case DatabaseWriteMode.Update:
                    var unknown = await RunAsync(update, batch);
                    updated += batch.Length - unknown.Length;
                    notFound += unknown.Length;
                    break;
                default:
                    var missing = await RunAsync(update, batch);
                    var repeated = await RunAsync(insertMissing, missing);
                    inserted += missing.Length - repeated.Length;

                    // Those have the same key as a row that was added just now.
                    if (await RunAsync(update, repeated) is [var lost, ..])
                    {
                        throw new InvalidDataException(
                            $"Row {lost + 1} could be neither changed nor added in '{input.TableName}'. Nothing was written.");
                    }

                    updated += batch.Length - missing.Length + repeated.Length;
                    break;
            }
        }

        // Not cancelable: otherwise nobody would know whether it happened.
        await transaction.CommitAsync(CancellationToken.None);
        context.Logger.LogInformation(
            "Wrote to {Table} in database {Database}: {Inserted} inserted, {Updated} updated, {NotFound} not found, {Skipped} skipped",
            input.TableName, input.Database, inserted, updated, notFound, skipped);
        return new DatabaseWriteResult(inserted, updated, notFound, skipped);

        string Assign(int[] which, string[] parameters, int first, string separator) =>
            string.Join(separator, which.Select((column, i) => $"{names[column]} = {parameters[first + i]}"));

        // Returns the rows that changed nothing.
        async Task<int[]> RunAsync(RowStatement statement, int[] rows)
        {
            if (rows.Length == 0)
            {
                return [];
            }

            var counts = await sender.RunAsync(statement, rows, cancellationToken);
            for (var i = 0; i < rows.Length; i++)
            {
                if (counts[i] > 1)
                {
                    throw new InvalidDataException(
                        $"Row {rows[i] + 1} matches {counts[i]} rows in '{input.TableName}', so the keys don't identify one row. Nothing was written.");
                }

                if (counts[i] < 0)
                {
                    throw new InvalidOperationException(
                        $"The database doesn't tell how many rows it changed, which {input.Mode} needs. Is NOCOUNT on? Nothing was written.");
                }
            }

            return [.. rows.Where((_, i) => counts[i] == 0)];
        }
    }

    private static int[] CheckKeys(DatabaseWriteInput input)
    {
        if (!Enum.IsDefined(input.Mode))
        {
            throw new ArgumentException($"Unknown write mode {input.Mode}.");
        }

        if (input.Rows.Columns.Count == 0)
        {
            throw new ArgumentException("The table to write has no columns.");
        }

        if (input.Mode == DatabaseWriteMode.Insert)
        {
            return input.Keys is null or { Count: 0 }
                ? []
                : throw new ArgumentException("An insert doesn't use keys. Did you mean Update, Upsert or InsertMissing?");
        }

        var keys = DatabaseValues.CheckKeys(input.Rows, input.Keys ?? []);
        return input.Mode == DatabaseWriteMode.Update && keys.Length == input.Rows.Columns.Count
            ? throw new ArgumentException("There's nothing to update, because every column is a key.")
            : keys;
    }
}

/// <summary>Input for <see cref="DatabaseDeleteTask"/>.</summary>
/// <param name="Database">The name under which the application registered the database.</param>
/// <param name="Rows">The rows to delete. Only the key columns matter.</param>
/// <param name="TableName">The database table to delete from.</param>
/// <param name="Keys">The columns that identify the rows.</param>
/// <param name="Schema">The table's schema, if it's not the default one.</param>
/// <param name="MaxRows">Fails and deletes nothing if more rows than this would be deleted.</param>
public sealed record DatabaseDeleteInput(
    string Database, Table Rows, string TableName, IReadOnlyList<string> Keys, string? Schema = null, int? MaxRows = null);

/// <summary>Deletes every row with the same keys as a row of a table, and returns how many. Either all are deleted or none.</summary>
[TaskType("database.delete")]
public sealed class DatabaseDeleteTask(DatabaseConnections databases) : ITask<DatabaseDeleteInput, long>
{
    // Databases limit the parameters per command. The lowest common limit is SQLite's old one, 999.
    private const int MaxParameters = 900;

    /// <inheritdoc/>
    public async Task<long> ExecuteAsync(DatabaseDeleteInput input, TaskContext context, CancellationToken cancellationToken)
    {
        DatabaseValues.CheckLimit(input.MaxRows);
        var keys = DatabaseValues.CheckKeys(input.Rows, input.Keys);
        var (connection, syntax) = await databases.OpenAsync(input.Database, cancellationToken);
        await using var closing = connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var names = keys.Select(k => syntax.Quote(input.Rows.Columns[k].Name)).ToArray();
        var wanted = input.Rows.Rows
            .Select(row => keys.Select(k => row[k]).ToArray())
            .Distinct(new CellsComparer(ignoreCase: false));

        long deleted = 0;
        foreach (var batch in wanted.Chunk(Math.Max(1, MaxParameters / keys.Length)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var command = DatabaseValues.CreateCommand(connection, "", transaction);
            var conditions = batch.Select(key => string.Join(" AND ", key.Select((value, i) =>
            {
                var parameter = DatabaseValues.AddParameter(command, syntax, $"p{command.Parameters.Count}");
                syntax.SetValue(parameter, value);
                return $"{names[i]} = {parameter.ParameterName}";
            })));
            command.CommandText =
                $"DELETE FROM {syntax.Quote(input.Schema, input.TableName)} WHERE ({string.Join(") OR (", conditions)})";
            deleted += await command.ExecuteNonQueryAsync(cancellationToken);
            if (deleted > input.MaxRows)
            {
                throw new InvalidDataException(
                    $"This would delete more than {input.MaxRows} rows from '{input.TableName}', which is the limit. Nothing was deleted.");
            }
        }

        await transaction.CommitAsync(CancellationToken.None);
        context.Logger.LogInformation(
            "Deleted {Rows} rows from {Table} in database {Database}", deleted, input.TableName, input.Database);
        return deleted;
    }
}

/// <summary>What the database tasks share.</summary>
internal static class DatabaseValues
{
    public static DbCommand CreateCommand(DbConnection connection, string sql, DbTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;

        // Oracle's library matches parameters by position unless it's told not to, and .NET has no common setting for it.
        command.GetType().GetProperty("BindByName", typeof(bool))?.SetValue(command, true);
        return command;
    }

    public static DbParameter AddParameter(DbCommand command, DatabaseSyntax syntax, string name)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name.StartsWith(syntax.ParameterPrefix, StringComparison.Ordinal) ? name : syntax.ParameterPrefix + name;
        command.Parameters.Add(parameter);
        return parameter;
    }

    public static void CheckLimit(int? maxRows)
    {
        if (maxRows < 1)
        {
            throw new ArgumentException("maxRows must be at least 1. Leave it out for no limit.");
        }
    }

    /// <summary>Finds the key columns. A null key would match nothing, so it's an error.</summary>
    public static int[] CheckKeys(Table table, IReadOnlyList<string> names)
    {
        if (names.Count == 0)
        {
            throw new ArgumentException("This needs at least one key column.");
        }

        var keys = names.Select(table.IndexOf).Distinct().ToArray();
        for (var i = 0; i < table.Rows.Count; i++)
        {
            if (Array.FindIndex(keys, k => table.Rows[i][k] is null) is var missing and >= 0)
            {
                throw new InvalidDataException($"Row {i + 1} has no value in key column '{table.Columns[keys[missing]].Name}'.");
            }
        }

        return keys;
    }

    public static ColumnType GetType(string column, Type type, string databaseType, bool dateHasTime = false)
    {
        if (type == typeof(DateOnly)
            || (type == typeof(DateTime) && !dateHasTime && databaseType.Equals("date", StringComparison.OrdinalIgnoreCase)))
        {
            return ColumnType.Date;
        }

        return Type.GetTypeCode(type) switch
        {
            TypeCode.String or TypeCode.Char => ColumnType.Text,
            TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16
                or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 => ColumnType.Integer,
            TypeCode.Decimal => ColumnType.Decimal,
            TypeCode.Single or TypeCode.Double => ColumnType.Double,
            TypeCode.Boolean => ColumnType.Boolean,
            TypeCode.DateTime => ColumnType.DateTime,
            _ when type == typeof(DateTimeOffset) => ColumnType.DateTime,
            _ when type == typeof(Guid) || type == typeof(TimeSpan) || type == typeof(TimeOnly) => ColumnType.Text,
            _ => throw new ArgumentException(
                $"Column '{column}' has the database type {databaseType}, which a table can't hold. Convert it in the query, or leave it out."),
        };
    }

    public static object? ToCell(object value, ColumnType type) => value switch
    {
        DBNull => null,

        // Databases without a boolean type use 0 and 1.
        sbyte or byte or short or int or long or decimal when type == ColumnType.Boolean
            && Convert.ToDecimal(value, CultureInfo.InvariantCulture) is var flag and (0 or 1) => flag == 1,
        DateTimeOffset time => Cell.ChangeType(time.UtcDateTime, type),
        ulong number => Cell.ChangeType((decimal)number, type),
        Guid or char => Cell.ChangeType(value.ToString(), type),
        TimeSpan time => Cell.ChangeType(time.ToString("c", CultureInfo.InvariantCulture), type),
        TimeOnly time => Cell.ChangeType(time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture), type),
        byte[] => throw new FormatException("Binary data can't be used in a table."),
        _ => Cell.ChangeType(value, type),
    };
}
