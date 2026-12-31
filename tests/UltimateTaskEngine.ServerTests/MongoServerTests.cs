using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.ServerTests;

/// <summary>Runs only if the environment variable has a MongoDB connection string.</summary>
public sealed class MongoFactAttribute : FactAttribute
{
    public MongoFactAttribute(string variable = MongoServerTests.Variable) =>
        Skip = Environment.GetEnvironmentVariable(variable) is null ? $"Set {variable}, or run eng/test-servers.ps1." : null;
}

/// <summary>The MongoDB tasks against a real server. Each test uses its own collection.</summary>
public sealed class MongoServerTests : IAsyncLifetime
{
    public const string Variable = "UTE_TEST_MONGODB";
    private const string Standalone = "UTE_TEST_MONGODBSTANDALONE";

    private readonly string _collection = $"orders {Guid.NewGuid():N}";
    private ServiceProvider _provider = null!;
    private IMongoCollection<BsonDocument> _documents = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Null if the test was skipped.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (_provider is not null)
        {
            await _documents.Database.DropCollectionAsync(_collection);
            await _provider.DisposeAsync();
        }
    }

    [MongoFact]
    public async Task Every_type_comes_back_unchanged()
    {
        await StartAsync();
        var table = new Table(
            [.. Enum.GetValues<ColumnType>().Select(t => new Column($"{t}", t)), new Column("nested.deeper.text")],
            [
                ["it's Grüße 日本", 9007199254740993L, 1234.5678m, 0.1, true, new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5, 6, DateTimeKind.Utc), "x"],
                [null, null, null, null, null, null, null, null],
                ["x", -1L, -0.0001m, -1.5E+100, false, new DateOnly(1999, 12, 31), new DateTime(1999, 12, 31), "y"],
            ]);

        Assert.Equal(new DatabaseWriteResult(3, 0, 0), await Run<DatabaseWriteResult>("mongodb.write", new MongoWriteInput("db", _collection, table)));
        var copy = await Run<Table>("mongodb.find", new MongoFindInput(
            "db", _collection, [.. table.Columns.Select(c => new JsonField(c.Name, Type: c.Type))], Sort: """{"Integer": 1}"""));

        Assert.Equal([table.Rows[1], table.Rows[2], table.Rows[0]], copy.Rows);
        var stored = await _documents.Find(new BsonDocument("Text", "x")).SingleAsync();
        Assert.Equal(BsonType.Int64, stored["Integer"].BsonType);
        Assert.Equal(BsonType.Decimal128, stored["Decimal"].BsonType);
        Assert.Equal("y", stored["nested"]["deeper"]["text"].AsString);
    }

    [MongoFact]
    public async Task Updates_change_the_right_documents()
    {
        await StartAsync();
        var columns = "id:Integer a:Integer b:Integer";
        await Write(Rows(columns, [1, 10, 100], [2, 20, 200], [100, 1, 1]));

        var upsert = await Write(Rows(columns, [1, 2, 100], [3, 30, 300]), DatabaseWriteMode.Upsert, "id");
        var update = await Write(Rows("b:Integer id:Integer", [222, 2], [0, 9]), DatabaseWriteMode.Update, "id");
        var onlyKeys = await Write(Rows("id:Integer", [1], [4]), DatabaseWriteMode.Upsert, "id");

        var missing = await Write(Rows(columns, [1, 9, 9], [5, 50, 500], [5, 9, 9]), DatabaseWriteMode.InsertMissing, "id");

        Assert.Equal(new DatabaseWriteResult(1, 1, 0), upsert);
        Assert.Equal(new DatabaseWriteResult(0, 1, 1), update);
        Assert.Equal(new DatabaseWriteResult(1, 1, 0), onlyKeys);
        Assert.Equal(new DatabaseWriteResult(1, 0, 0, 2), missing);
        Assert.Equal(["1,2,100", "2,20,222", "3,30,300", "4,,", "5,50,500", "100,1,1"], await ReadAsync("id a b"));
    }

    [MongoFact]
    public async Task Failed_writes_change_nothing()
    {
        await StartAsync();
        foreach (var field in new[] { "id", "b" })
        {
            await _documents.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument(field, 1), new CreateIndexOptions { Unique = true }));
        }

        await Write(Rows("id:Integer a:Integer b:Integer", [1, 5, 0], [2, 5, 1]));

        // The third row has an id that's taken, after two rows were inserted.
        var duplicate = await RunAsync("mongodb.write", new MongoWriteInput(
            "db", _collection, Rows("id:Integer a:Integer b:Integer", [7, 0, 10], [8, 0, 11], [1, 0, 12])));
        var ambiguous = await RunAsync("mongodb.write", new MongoWriteInput(
            "db", _collection, Rows("a:Integer c:Integer", [5, 9]), DatabaseWriteMode.Update, ["a"]));

        // The first row changes a document, the second one would add a document with a b that's taken.
        var halfway = await RunAsync("mongodb.write", new MongoWriteInput(
            "db", _collection, Rows("id:Integer b:Integer", [1, 7], [3, 1]), DatabaseWriteMode.Upsert, ["id"]));

        Assert.IsType<MongoBulkWriteException<BsonDocument>>(duplicate.Error);
        Assert.Contains("matches 2 documents", ambiguous.Error!.Message);
        Assert.IsAssignableFrom<MongoException>(halfway.Error);
        Assert.Equal(["1,5,0", "2,5,1"], await ReadAsync("id a b"));
    }

    [MongoFact]
    public async Task Queries_use_parameters_sort_limit_and_ObjectIds()
    {
        await StartAsync();
        var ids = Enumerable.Range(0, 5).Select(_ => ObjectId.GenerateNewId()).ToArray();
        await _documents.InsertManyAsync(ids.Select((id, i) => new BsonDocument
        {
            ["_id"] = id, ["n"] = i, ["day"] = new DateTime(2026, 1, 1 + i, 0, 0, 0, DateTimeKind.Utc), ["customer"] = new BsonDocument("name", $"c{i % 2}"),
        }));
        JsonField[] fields = [new("_id"), new("n", Type: ColumnType.Integer), new("who", "customer.name")];

        var found = await Run<Table>("mongodb.find", new MongoFindInput(
            "db", _collection, fields,
            """{"n": {"$gte": {"$param": "min"}}, "day": {"$lt": {"$param": "before"}}, "customer.name": {"$param": "who"}}""",
            new Dictionary<string, object?> { ["min"] = 1, ["before"] = new DateOnly(2026, 1, 5), ["who"] = "c0" },
            """{"n": -1}""", 1));
        var byId = await Run<Table>("mongodb.find", new MongoFindInput(
            "db", _collection, fields, """{"_id": {"$param": "id", "type": "objectId"}}""", new Dictionary<string, object?> { ["id"] = ids[3].ToString() }));
        var grouped = await Run<Table>("mongodb.aggregate", new MongoAggregateInput(
            "db", _collection,
            """[{"$match": {"n": {"$lt": {"$param": "max"}}}}, {"$group": {"_id": "$customer.name", "total": {"$sum": "$n"}}}, {"$sort": {"_id": 1}}]""",
            [new("who", "_id"), new("total", Type: ColumnType.Integer)],
            new Dictionary<string, object?> { ["max"] = 4 }));

        Assert.Equal([[ids[2].ToString(), 2L, "c0"]], found.Rows);
        Assert.Equal(3L, Assert.Single(byId.Rows)[1]);
        Assert.Equal([["c0", 2L], ["c1", 4L]], grouped.Rows);
    }

    [MongoFact]
    public async Task Many_documents_can_be_deleted_by_ObjectId()
    {
        await StartAsync();
        var ids = Enumerable.Range(0, 1500).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        await Write(new Table([new("_id"), new("n", ColumnType.Integer)], ids.Select((id, i) => new object?[] { id, i })), objectIds: ["_id"]);

        var deleted = await Run<long>("mongodb.delete", new MongoDeleteInput(
            "db", _collection, new Table([new("_id")], ids.Take(1400).Select(id => new object?[] { id })), ["_id"], ["_id"]));

        Assert.Equal(1400L, deleted);
        Assert.Equal(BsonType.ObjectId, (await _documents.Find(FilterDefinition<BsonDocument>.Empty).FirstAsync())["_id"].BsonType);
        Assert.Equal(100L, await _documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    [MongoFact(Standalone)]
    public async Task A_server_without_transactions_is_refused()
    {
        await StartAsync(Standalone);

        var error = (await RunAsync("mongodb.write", new MongoWriteInput("db", _collection, Rows("id:Integer", [1])))).Error;

        Assert.Contains("can't do transactions", error!.Message);
        Assert.Equal(0L, await _documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    private static Table Rows(string columns, params object?[][] rows) => new(
        columns.Split(' ').Select(c => c.Split(':')).Select(c => new Column(c[0], c.Length > 1 ? Enum.Parse<ColumnType>(c[1]) : ColumnType.Text)),
        rows);

    private async Task StartAsync(string variable = Variable)
    {
        var client = new MongoClient(Environment.GetEnvironmentVariable(variable));
        _documents = client.GetDatabase("test").GetCollection<BsonDocument>(_collection);
        await WaitUntilWritableAsync(client);
        _provider = new ServiceCollection()
            .AddLogging()
            .AddUltimateTaskEngine(engine => engine.AddMongoDbTasks().AddMongoDatabase("db", _ => client, "test"))
            .BuildServiceProvider();
        _provider.GetRequiredService<TaskEngine>().Start();
    }

    // A new replica set takes a moment to choose its primary.
    private static async Task WaitUntilWritableAsync(IMongoClient client)
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            try
            {
                var hello = await client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1));
                if (hello.GetValue("isWritablePrimary", false).ToBoolean())
                {
                    return;
                }
            }
            catch (MongoException) when (DateTime.UtcNow < deadline)
            {
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("MongoDB didn't become writable.");
            }

            await Task.Delay(500);
        }
    }

    private Task<DatabaseWriteResult> Write(
        Table rows, DatabaseWriteMode mode = DatabaseWriteMode.Insert, string? key = null, IReadOnlyList<string>? objectIds = null) =>
        Run<DatabaseWriteResult>("mongodb.write", new MongoWriteInput("db", _collection, rows, mode, key is null ? null : [key], objectIds));

    private async Task<string[]> ReadAsync(string columns) =>
    [
        .. (await Run<Table>("mongodb.find", new MongoFindInput(
            "db", _collection, [.. Rows(columns).Columns.Select(c => new JsonField(c.Name, Type: ColumnType.Integer))], Sort: """{"id": 1}""")))
            .Rows.Select(r => string.Join(',', r)),
    ];

    private async Task<T> Run<T>(string type, object input) => (await RunAsync(type, input)).GetOutput<T>();

    private Task<TaskRunResult> RunAsync(string type, object input) =>
        _provider.GetRequiredService<TaskEngine>().Submit(type, input).Completion.WaitAsync(TimeSpan.FromMinutes(2));
}
