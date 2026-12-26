using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>What can be checked without a server. The rest is in UltimateTaskEngine.ServerTests.</summary>
public sealed class MongoTaskTests
{
    [Fact]
    public void Every_type_survives_the_trip()
    {
        object?[] cells = ["it's", 9007199254740993L, 1234.5678m, 0.1, true, new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5, 6, DateTimeKind.Utc), null];
        ColumnType[] types = [.. Enum.GetValues<ColumnType>(), ColumnType.Text];

        var back = cells.Select((c, i) => MongoValues.ToCell(MongoValues.ToBson(c), types[i], null));

        Assert.Equal(cells, back);
        Assert.Equal(BsonType.Decimal128, MongoValues.ToBson(1m).BsonType);
        Assert.Equal(BsonType.Int64, MongoValues.ToBson(1L).BsonType);
    }

    [Fact]
    public void Nothing_is_lost_quietly()
    {
        var tick = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1);

        Assert.Contains("fractions of a millisecond", Assert.Throws<FormatException>(() => MongoValues.ToBson(tick)).Message);
        Assert.Throws<FormatException>(() => MongoValues.ToCell(new BsonDocument("a", 1), ColumnType.Integer, null));
        Assert.Throws<FormatException>(() => MongoValues.ToCell(new BsonDecimal128(Decimal128.MaxValue), ColumnType.Decimal, null));
        Assert.Throws<FormatException>(() => MongoValues.ToCell(new BsonTimestamp(1), ColumnType.Text, null));
        Assert.Throws<FormatException>(() => MongoValues.ToCell(new BsonDouble(1.5), ColumnType.Integer, null));
    }

    [Fact]
    public void Special_values_become_text()
    {
        var id = ObjectId.GenerateNewId();
        var guid = Guid.NewGuid();

        Assert.Equal(id.ToString(), MongoValues.ToCell(id, ColumnType.Text, null));
        Assert.Equal(guid.ToString(), MongoValues.ToCell(new BsonBinaryData(guid, GuidRepresentation.Standard), ColumnType.Text, null));
        Assert.Equal("""{ "a" : [1, "x"] }""", MongoValues.ToCell(new BsonDocument("a", new BsonArray { 1, "x" }), ColumnType.Text, null));
        Assert.Equal(new DateOnly(2026, 1, 2), MongoValues.ToCell("02/01/2026", ColumnType.Date, "dd/MM/yyyy"));
        Assert.Equal(id, MongoValues.ToBson(id.ToString(), isObjectId: true));
        Assert.Throws<FormatException>(() => MongoValues.ToBson("nope", isObjectId: true));
    }

    [Fact]
    public void Parameters_are_put_in_by_structure()
    {
        var id = ObjectId.GenerateNewId();
        var filter = MongoValues.ParseDocument(
            """{"name": {"$param": "name"}, "_id": {"$param": "id", "type": "objectId"}, "n": {"$in": [{"$param": "n"}, null]}}""", "filter");

        var bound = MongoValues.Bind(
            filter, new Dictionary<string, object?> { ["name"] = "x\"}, \"$where\": \"1", ["id"] = id.ToString(), ["n"] = 5 }, "filter");

        Assert.Equal(new BsonDocument { ["name"] = "x\"}, \"$where\": \"1", ["_id"] = id, ["n"] = new BsonDocument("$in", new BsonArray { 5L, BsonNull.Value }) }, bound);
    }

    [Theory]
    [InlineData("""{"a": {"$param": "missing"}}""", "has no value")]
    [InlineData("""{"a": 1}""", "isn't used")]
    [InlineData("""{"a": {"$param": "p", "type": "date"}}""", "is written")]
    [InlineData("""{"a": {"$param": 1}}""", "is written")]
    public void Parameter_mistakes_are_explained(string filter, string message)
    {
        var error = Assert.Throws<ArgumentException>(() => MongoValues.Bind(
            MongoValues.ParseDocument(filter, "filter"), new Dictionary<string, object?> { ["p"] = 1 }, "filter"));

        Assert.Contains(message, error.Message);
    }

    [Theory]
    [InlineData("""{"$where": "sleep(1000)"}""")]
    [InlineData("""{"$and": [{"a": 1}, {"$expr": {"$function": {"body": "x", "args": [], "lang": "js"}}}]}""")]
    [InlineData("""[{"$match": {}}, {"$out": "copy"}]""")]
    [InlineData("""[{"$merge": {"into": "copy"}}]""")]
    [InlineData("""[{"$group": {"_id": 1, "x": {"$accumulator": {}}}}]""")]
    public void Server_code_and_writing_stages_are_refused(string json)
    {
        BsonValue value = json.StartsWith('[') ? new BsonArray(MongoValues.ParseDocuments(json, "pipeline")) : MongoValues.ParseDocument(json, "filter");

        Assert.Contains("isn't allowed", Assert.Throws<ArgumentException>(() => MongoValues.CheckAllowed(value, "query")).Message);
        MongoValues.CheckAllowed(MongoValues.ParseDocument("""{"where": 1, "a": {"$gt": 1}}""", "filter"), "filter");
    }

    [Fact]
    public void Rows_become_nested_documents()
    {
        string[][] paths = [["_id"], ["customer", "name"], ["customer", "city"], ["total"]];

        var document = MongoValues.ToDocument(paths, [false, false, false, false], [null, "Ann", null, 1.5m]);

        Assert.Equal(BsonDocument.Parse("""{"customer": {"name": "Ann", "city": null}, "total": NumberDecimal("1.5")}"""), document);
        Assert.Contains("clashes", Assert.Throws<ArgumentException>(() =>
            MongoValues.ToDocument([["a"], ["a", "b"]], [false, false], [1L, 2L])).Message);
        Assert.Throws<ArgumentException>(() => MongoValues.SplitPath("a.$set"));
        Assert.Throws<ArgumentException>(() => MongoValues.SplitPath("a..b"));
    }

    [Fact]
    public void Only_the_fields_read_are_fetched()
    {
        Assert.Equal(
            BsonDocument.Parse("""{"a": 1, "c.d": 1, "_id": 0}"""),
            MongoValues.Projection([["a"], ["a", "b"], ["c", "d"], ["a"]]));
        Assert.Equal(BsonDocument.Parse("""{"_id": 1}"""), MongoValues.Projection([["_id"]]));
    }

    [Fact]
    public void Fields_are_read_by_path_and_misspellings_are_reported()
    {
        var fields = new MongoFields([new("name", "customer.name"), new("total", Type: ColumnType.Decimal), new("misspelled")]);
        var logger = new ListLogger();

        object?[][] rows =
        [
            fields.Read(BsonDocument.Parse("""{"customer": {"name": "Ann"}, "total": 1.5}"""), 1),
            fields.Read(BsonDocument.Parse("""{"customer": "not a document", "total": null}"""), 2),
        ];
        fields.WarnIfNeverFound(logger, rows.Length);
        var error = Assert.Throws<InvalidDataException>(() => fields.Read(BsonDocument.Parse("""{"total": "x"}"""), 3));

        Assert.Equal([["Ann", 1.5m, null], [null, null, null]], rows);
        Assert.Equal(["None of the 2 documents has the field misspelled"], logger.Messages);
        Assert.StartsWith("In document 3, field 'total'", error.Message);
        Assert.Contains("Nothing is guessed", Assert.Throws<ArgumentException>(() => new MongoFields([])).Message);
    }

    [Fact]
    public async Task Mistakes_are_found_before_the_server_is_asked()
    {
        // Nothing listens on port 1, so a task that got as far as the server would fail differently.
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddUltimateTaskEngine(engine => engine.AddMongoDbTasks().AddMongoDatabase(
                "db", _ => new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=200&connectTimeoutMS=200"), "test"))
            .BuildServiceProvider();
        var engine = provider.GetRequiredService<TaskEngine>();
        engine.Start();
        var rows = TaskRunner.NewTable("id:Integer a", [1, "x"], [null, "y"]);
        JsonField[] fields = [new("a")];

        async Task<string> Error(string type, object input) =>
            (await engine.Submit(type, input).Completion.WaitAsync(TimeSpan.FromSeconds(30))).Error!.Message;

        Assert.Contains("no MongoDB database 'other'", await Error("mongodb.find", new MongoFindInput("other", "c", fields)));
        Assert.Contains("isn't allowed", await Error("mongodb.find", new MongoFindInput("db", "c", fields, """{"$where": "1"}""")));
        Assert.Contains("isn't used", await Error("mongodb.find", new MongoFindInput("db", "c", fields, Parameters: new Dictionary<string, object?> { ["x"] = 1 })));
        Assert.Contains("$out", await Error("mongodb.aggregate", new MongoAggregateInput("db", "c", """[{"$out": "x"}]""", fields)));
        Assert.Contains("doesn't use keys", await Error("mongodb.write", new MongoWriteInput("db", "c", rows, Keys: ["id"])));
        Assert.Contains("Row 2 has no value in key column 'id'", await Error("mongodb.write", new MongoWriteInput("db", "c", rows, DatabaseWriteMode.Upsert, ["id"])));
        Assert.Contains("Row 2 has no value", await Error("mongodb.delete", new MongoDeleteInput("db", "c", rows, ["id"])));
        Assert.Contains("can't hold ObjectIds", await Error("mongodb.delete", new MongoDeleteInput("db", "c", rows, ["a"], ["id"])));
        Assert.Contains("every column is a key", await Error(
            "mongodb.write", new MongoWriteInput("db", "c", TaskRunner.NewTable("id:Integer", [1]), DatabaseWriteMode.Update, ["id"])));
    }

    [Fact]
    public void Names_are_checked_when_registering()
    {
        var services = new ServiceCollection();
        services.AddUltimateTaskEngine(engine =>
        {
            engine.AddMongoDatabase("db", _ => null!, "test");
            Assert.Throws<ArgumentException>(() => engine.AddMongoDatabase("DB", _ => null!, "test"));
            Assert.Throws<ArgumentException>(() => engine.AddMongoDatabase("other", _ => null!, " "));
        });
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
