using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="MongoFindTask"/>.</summary>
/// <param name="Database">The name under which the application registered the database.</param>
/// <param name="Collection">The collection to read.</param>
/// <param name="Fields">The fields to read, and their column types. Only these are fetched.</param>
/// <param name="Filter">
/// Which documents, in MongoDB's query language, as JSON. Put values in with <c>{"$param": "name"}</c>, or
/// <c>{"$param": "name", "type": "objectId"}</c> for an ObjectId. Leave out for all documents.
/// </param>
/// <param name="Parameters">The values for the filter. Every one must be used.</param>
/// <param name="Sort">The order, such as <c>{"total": -1}</c>.</param>
/// <param name="Limit">The most documents to read.</param>
/// <param name="TimeoutSeconds">How long the server may take.</param>
public sealed record MongoFindInput(
    string Database,
    string Collection,
    IReadOnlyList<JsonField> Fields,
    object? Filter = null,
    IReadOnlyDictionary<string, object?>? Parameters = null,
    object? Sort = null,
    int? Limit = null,
    int? TimeoutSeconds = null);

/// <summary>Reads documents from a collection as a table. Code that runs on the server, such as $where, isn't allowed.</summary>
[TaskType("mongodb.find")]
public sealed class MongoFindTask(MongoDatabases databases) : ITask<MongoFindInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(MongoFindInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var fields = new MongoFields(input.Fields);
        var filter = input.Filter is null ? new BsonDocument() : MongoValues.ParseDocument(input.Filter, "filter");
        var sort = input.Sort is null ? null : MongoValues.ParseDocument(input.Sort, "sort");
        MongoValues.CheckAllowed(filter, "filter");
        filter = MongoValues.Bind(filter, input.Parameters, "filter");
        if (input.Limit is < 0)
        {
            throw new ArgumentException("The limit can't be negative.");
        }

        var collection = databases.Get(input.Database).GetCollection<BsonDocument>(input.Collection);
        var find = collection
            .Find(new BsonDocumentFilterDefinition<BsonDocument>(filter), new FindOptions { MaxTime = MongoTasks.Time(input.TimeoutSeconds) })
            .Project(new BsonDocumentProjectionDefinition<BsonDocument, BsonDocument>(MongoValues.Projection(fields.Paths)));
        find = sort is null ? find : find.Sort(new BsonDocumentSortDefinition<BsonDocument>(sort));
        find = input.Limit is { } limit ? find.Limit(limit) : find;

        using var cursor = await find.ToCursorAsync(cancellationToken);
        var rows = await MongoTasks.ReadAsync(cursor, fields, cancellationToken);
        fields.WarnIfNeverFound(context.Logger, rows.Count);
        context.Logger.LogInformation("Read {Rows} documents from {Collection} in database {Database}", rows.Count, input.Collection, input.Database);
        return new Table(fields.Columns, rows);
    }
}

/// <summary>Input for <see cref="MongoAggregateTask"/>.</summary>
/// <param name="Database">The name under which the application registered the database.</param>
/// <param name="Collection">The collection to start from.</param>
/// <param name="Pipeline">The stages, as a JSON list. Values go in with <c>{"$param": "name"}</c>, as in a filter.</param>
/// <param name="Fields">The fields of the results to read, and their column types.</param>
/// <param name="Parameters">The values for the stages. Every one must be used.</param>
/// <param name="TimeoutSeconds">How long the server may take.</param>
public sealed record MongoAggregateInput(
    string Database,
    string Collection,
    object Pipeline,
    IReadOnlyList<JsonField> Fields,
    IReadOnlyDictionary<string, object?>? Parameters = null,
    int? TimeoutSeconds = null);

/// <summary>
/// Runs an aggregation pipeline, for grouping and joining, and returns its results as a table. Stages that write
/// ($out, $merge) and code that runs on the server aren't allowed.
/// </summary>
[TaskType("mongodb.aggregate")]
public sealed class MongoAggregateTask(MongoDatabases databases) : ITask<MongoAggregateInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(MongoAggregateInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var fields = new MongoFields(input.Fields);
        var stages = new BsonArray(MongoValues.ParseDocuments(input.Pipeline, "pipeline"));
        MongoValues.CheckAllowed(stages, "pipeline");
        stages = MongoValues.Bind(stages, input.Parameters, "pipeline");

        var collection = databases.Get(input.Database).GetCollection<BsonDocument>(input.Collection);
        using var cursor = await collection.AggregateAsync(
            PipelineDefinition<BsonDocument, BsonDocument>.Create(stages.Select(s => s.AsBsonDocument)),
            new AggregateOptions { MaxTime = MongoTasks.Time(input.TimeoutSeconds) },
            cancellationToken);
        var rows = await MongoTasks.ReadAsync(cursor, fields, cancellationToken);
        fields.WarnIfNeverFound(context.Logger, rows.Count);
        context.Logger.LogInformation("Read {Rows} results from {Collection} in database {Database}", rows.Count, input.Collection, input.Database);
        return new Table(fields.Columns, rows);
    }
}

/// <summary>Input for <see cref="MongoWriteTask"/>.</summary>
/// <param name="Database">The name under which the application registered the database.</param>
/// <param name="Collection">The collection to write to.</param>
/// <param name="Rows">The rows, one document each. A column named like <c>customer.name</c> is a field in a nested document.</param>
/// <param name="Mode">What to do with each row.</param>
/// <param name="Keys">The columns that identify a document, for every mode except insert.</param>
/// <param name="ObjectIds">Text columns whose values are ObjectIds, such as <c>_id</c>.</param>
public sealed record MongoWriteInput(
    string Database,
    string Collection,
    Table Rows,
    DatabaseWriteMode Mode = DatabaseWriteMode.Insert,
    IReadOnlyList<string>? Keys = null,
    IReadOnlyList<string>? ObjectIds = null);

/// <summary>
/// Writes a table to a collection. Either all rows are written or none, so it needs a server that can do transactions
/// (a replica set or a sharded cluster). A key that matches more than one document is an error.
/// </summary>
[TaskType("mongodb.write")]
public sealed class MongoWriteTask(MongoDatabases databases) : ITask<MongoWriteInput, DatabaseWriteResult>
{
    private const int InsertBatch = 1000;

    /// <inheritdoc/>
    public async Task<DatabaseWriteResult> ExecuteAsync(MongoWriteInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Rows;
        var (paths, objectIds) = MongoTasks.CheckColumns(table, input.ObjectIds);
        var keys = CheckKeys(input);
        var others = Enumerable.Range(0, paths.Length).Except(keys).ToArray();
        var database = databases.Get(input.Database);
        var collection = database.GetCollection<BsonDocument>(input.Collection);
        using var session = await MongoTasks.StartTransactionAsync(database, cancellationToken);

        long inserted = 0, updated = 0, notFound = 0, skipped = 0;
        if (input.Mode == DatabaseWriteMode.Insert)
        {
            for (var start = 0; start < table.Rows.Count; start += InsertBatch)
            {
                var batch = table.Rows.Skip(start).Take(InsertBatch).ToList();
                var documents = batch.Select((row, i) => MongoTasks.Row(() => MongoValues.ToDocument(paths, objectIds, row), start + i, table)).ToList();
                try
                {
                    await collection.InsertManyAsync(session, documents, new InsertManyOptions { IsOrdered = true }, cancellationToken);
                }
                catch (MongoBulkWriteException<BsonDocument> exception) when (exception.WriteErrors.Count > 0)
                {
                    Failed(start + exception.WriteErrors[0].Index);
                    throw;
                }

                inserted += documents.Count;
            }
        }
        else
        {
            // This one only counts when a document is added.
            var change = input.Mode == DatabaseWriteMode.InsertMissing ? "$setOnInsert" : "$set";
            for (var i = 0; i < table.Rows.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = table.Rows[i];
                var (filter, update) = MongoTasks.Row(() => (Fields(keys, row), new BsonDocument(change, Fields(others.Length > 0 ? others : keys, row))), i, table);
                UpdateResult result;
                try
                {
                    result = await collection.UpdateManyAsync(
                        session,
                        new BsonDocumentFilterDefinition<BsonDocument>(filter),
                        new BsonDocumentUpdateDefinition<BsonDocument>(update),
                        new UpdateOptions { IsUpsert = input.Mode is DatabaseWriteMode.Upsert or DatabaseWriteMode.InsertMissing },
                        cancellationToken);
                }
                catch (MongoException)
                {
                    Failed(i);
                    throw;
                }

                if (input.Mode == DatabaseWriteMode.InsertMissing && result.UpsertedId is null)
                {
                    skipped++;
                    continue;
                }

                if (result.MatchedCount > 1)
                {
                    throw new InvalidDataException(
                        $"Row {i + 1} matches {result.MatchedCount} documents in '{input.Collection}', so the keys don't identify one document. Nothing was written.");
                }

                if (result.UpsertedId is not null)
                {
                    inserted++;
                }
                else if (result.MatchedCount == 1)
                {
                    updated++;
                }
                else
                {
                    notFound++;
                }
            }
        }

        // Not cancelable: otherwise nobody would know whether it happened.
        await session.CommitTransactionAsync(CancellationToken.None);
        context.Logger.LogInformation(
            "Wrote to {Collection} in database {Database}: {Inserted} inserted, {Updated} updated, {NotFound} not found, {Skipped} skipped",
            input.Collection, input.Database, inserted, updated, notFound, skipped);
        return new DatabaseWriteResult(inserted, updated, notFound, skipped);

        BsonDocument Fields(int[] columns, IReadOnlyList<object?> row) =>
            new(columns.Select(c => new BsonElement(string.Join('.', paths[c]), MongoValues.ToBson(row[c], objectIds[c]))));

        // Logged rather than wrapped, so that retry rules still see MongoDB's own exception.
        void Failed(int row) =>
            context.Logger.LogError("Row {Row} couldn't be written to {Collection}. Nothing was written", row + 1, input.Collection);
    }

    private static int[] CheckKeys(MongoWriteInput input)
    {
        if (!Enum.IsDefined(input.Mode))
        {
            throw new ArgumentException($"Unknown write mode {input.Mode}.");
        }

        if (input.Mode == DatabaseWriteMode.Insert)
        {
            return input.Keys is null or { Count: 0 }
                ? []
                : throw new ArgumentException("An insert doesn't use keys. Did you mean Update, Upsert or InsertMissing?");
        }

        var keys = MongoTasks.CheckKeys(input.Rows, input.Keys);
        return input.Mode == DatabaseWriteMode.Update && keys.Length == input.Rows.Columns.Count
            ? throw new ArgumentException("There's nothing to update, because every column is a key.")
            : keys;
    }
}

/// <summary>Input for <see cref="MongoDeleteTask"/>.</summary>
/// <param name="Database">The name under which the application registered the database.</param>
/// <param name="Collection">The collection to delete from.</param>
/// <param name="Rows">The documents to delete. Only the key columns matter.</param>
/// <param name="Keys">The columns that identify the documents.</param>
/// <param name="ObjectIds">Text columns whose values are ObjectIds, such as <c>_id</c>.</param>
public sealed record MongoDeleteInput(
    string Database, string Collection, Table Rows, IReadOnlyList<string> Keys, IReadOnlyList<string>? ObjectIds = null);

/// <summary>
/// Deletes every document with the same keys as a row of a table, and returns how many. Either all are deleted or
/// none, so it needs a server that can do transactions.
/// </summary>
[TaskType("mongodb.delete")]
public sealed class MongoDeleteTask(MongoDatabases databases) : ITask<MongoDeleteInput, long>
{
    private const int Batch = 500;

    /// <inheritdoc/>
    public async Task<long> ExecuteAsync(MongoDeleteInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var (paths, objectIds) = MongoTasks.CheckColumns(input.Rows, input.ObjectIds);
        var keys = MongoTasks.CheckKeys(input.Rows, input.Keys);
        var filters = input.Rows.Rows
            .Select((row, i) => MongoTasks.Row(
                () => new BsonDocument(keys.Select(k => new BsonElement(string.Join('.', paths[k]), MongoValues.ToBson(row[k], objectIds[k])))),
                i,
                input.Rows))
            .Distinct()
            .ToList();
        var database = databases.Get(input.Database);
        var collection = database.GetCollection<BsonDocument>(input.Collection);
        using var session = await MongoTasks.StartTransactionAsync(database, cancellationToken);

        long deleted = 0;
        foreach (var batch in filters.Chunk(Batch))
        {
            var result = await collection.DeleteManyAsync(
                session, new BsonDocumentFilterDefinition<BsonDocument>(new BsonDocument("$or", new BsonArray(batch))), cancellationToken: cancellationToken);
            deleted += result.DeletedCount;
        }

        await session.CommitTransactionAsync(CancellationToken.None);
        context.Logger.LogInformation(
            "Deleted {Rows} documents from {Collection} in database {Database}", deleted, input.Collection, input.Database);
        return deleted;
    }
}

/// <summary>What the MongoDB tasks share.</summary>
internal static class MongoTasks
{
    public static TimeSpan? Time(int? seconds) => seconds switch
    {
        null => null,
        > 0 => TimeSpan.FromSeconds(seconds.Value),
        _ => throw new ArgumentException("The time limit must be more than 0 seconds."),
    };

    public static async Task<List<IReadOnlyList<object?>>> ReadAsync(
        IAsyncCursor<BsonDocument> cursor, MongoFields fields, CancellationToken cancellationToken)
    {
        var rows = new List<IReadOnlyList<object?>>();
        while (await cursor.MoveNextAsync(cancellationToken))
        {
            foreach (var document in cursor.Current)
            {
                rows.Add(fields.Read(document, rows.Count + 1));
            }
        }

        return rows;
    }

    /// <summary>Starts a transaction, after checking that the server can do them at all.</summary>
    public static async Task<IClientSessionHandle> StartTransactionAsync(IMongoDatabase database, CancellationToken cancellationToken)
    {
        var hello = await database.Client.GetDatabase("admin")
            .RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: cancellationToken);
        if (!hello.Contains("setName") && hello.GetValue("msg", BsonNull.Value) != "isdbgrid")
        {
            throw new NotSupportedException(
                "This MongoDB server is a single standalone server, which can't do transactions, so writes couldn't be all or nothing. " +
                "Run it as a replica set; even one server can be one.");
        }

        var session = await database.Client.StartSessionAsync(cancellationToken: cancellationToken);
        session.StartTransaction();
        return session;
    }

    public static (string[][] Paths, bool[] ObjectIds) CheckColumns(Table table, IReadOnlyList<string>? objectIds)
    {
        if (table.Columns.Count == 0)
        {
            throw new ArgumentException("The table has no columns.");
        }

        var ids = new bool[table.Columns.Count];
        foreach (var name in objectIds ?? [])
        {
            var index = table.IndexOf(name);
            ids[index] = table.Columns[index].Type == ColumnType.Text
                ? true
                : throw new ArgumentException($"Column '{name}' holds {table.Columns[index].Type}, so it can't hold ObjectIds.");
        }

        return ([.. table.Columns.Select(c => MongoValues.SplitPath(c.Name))], ids);
    }

    /// <summary>Finds the key columns. A null key would match documents without the field, so it's an error.</summary>
    public static int[] CheckKeys(Table table, IReadOnlyList<string>? names)
    {
        if (names is null or { Count: 0 })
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

    public static T Row<T>(Func<T> convert, int row, Table table)
    {
        try
        {
            return convert();
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException($"Row {row + 1} can't be sent to MongoDB: {exception.Message}", exception);
        }
    }
}
