using Microsoft.Data.Sqlite;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>Uses a real SQLite database in memory.</summary>
public sealed class DatabaseTaskTests : IAsyncLifetime
{
    private readonly SqliteConnection _keepAlive;
    private readonly EngineFixture _fixture;

    public DatabaseTaskTests()
    {
        // It exists as long as one connection is open.
        var connectionString = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(connectionString);
        _keepAlive.Open();
        _fixture = new EngineFixture(engine => engine.AddDatabaseTasks().AddDatabase("shop", _ => new SqliteConnection(connectionString)));
        _fixture.Engine.Start();
        Sql("CREATE TABLE orders (id INTEGER PRIMARY KEY, name TEXT, price TEXT, day TEXT, paid INTEGER)");
        Sql("INSERT INTO orders VALUES (1, 'tea', '1.50', '2026-01-02', 1), (2, NULL, NULL, NULL, 0)");
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        await _keepAlive.DisposeAsync();
    }

    // --- query

    [Fact]
    public async Task Query_gives_typed_columns()
    {
        var table = await Run<Table>("database.query", new DatabaseQueryInput(
            "SHOP",
            "SELECT id, name, price, day, paid FROM orders ORDER BY id",
            Columns: [new Column("price", ColumnType.Decimal), new Column("DAY", ColumnType.Date), new Column("paid", ColumnType.Boolean)]));

        Assert.Equal(
            [ColumnType.Integer, ColumnType.Text, ColumnType.Decimal, ColumnType.Date, ColumnType.Boolean], table.Columns.Select(c => c.Type));
        Assert.Equal([1L, "tea", 1.50m, new DateOnly(2026, 1, 2), true], table.Rows[0]);
        Assert.Equal([2L, null, null, null, false], table.Rows[1]);
    }

    [Fact]
    public async Task Parameters_are_values_and_never_sql()
    {
        const string attack = "x'; DROP TABLE orders; --";
        Sql($"INSERT INTO orders (id, name) VALUES (3, '{attack.Replace("'", "''")}')");

        var table = await Run<Table>("database.query", new DatabaseQueryInput(
            "shop", "SELECT id FROM orders WHERE name = @name AND id > @id", new Dictionary<string, object?> { ["name"] = attack, ["@id"] = 0 }));

        Assert.Equal(3L, Assert.Single(table.Rows)[0]);
        Assert.Equal(3L, Count());
    }

    [Fact]
    public async Task Null_parameters_work()
    {
        var table = await Run<Table>("database.query", new DatabaseQueryInput(
            "shop", "SELECT @x IS NULL AS a", new Dictionary<string, object?> { ["x"] = null }));

        Assert.Equal(1L, table[0, "a"]);
    }

    [Fact]
    public async Task Query_mistakes_are_explained()
    {
        Assert.Contains("registered ones are: shop", (await Error("database.query", new DatabaseQueryInput("nope", "SELECT 1"))).Message);
        Assert.Contains("no column 'x'", (await Error(
            "database.query", new DatabaseQueryInput("shop", "SELECT id FROM orders", Columns: [new Column("x")]))).Message);
        Assert.Contains("row 1 of the result, column 'name'", (await Error(
            "database.query", new DatabaseQueryInput("shop", "SELECT name FROM orders WHERE id = 1", Columns: [new Column("name", ColumnType.Integer)]))).Message);
        Assert.Contains("can't hold", (await Error("database.query", new DatabaseQueryInput("shop", "SELECT x'00' AS a"))).Message);
        Assert.IsType<SqliteException>(await Error("database.query", new DatabaseQueryInput("shop", "SELEC 1")));
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(1, "more than 1 rows")]
    [InlineData(0, "at least 1")]
    public async Task Too_many_rows_fail(int maxRows, string? message)
    {
        var result = await _fixture.RunAsync("database.query", new DatabaseQueryInput("shop", "SELECT id FROM orders", MaxRows: maxRows));

        Assert.Equal(message is null, result.Error is null);
        Assert.Contains(message ?? "", result.Error?.Message ?? "");
    }

    [Fact]
    public async Task Lists_become_parameters()
    {
        Sql("INSERT INTO orders (id, name) VALUES (3, 'it''s @names'), (4, 'x')");

        // The name in the text and in the comment isn't the parameter, and neither is a longer one.
        var table = await Run<Table>("database.query", new DatabaseQueryInput(
            "shop",
            "SELECT id, '@names' AS \"@names\" FROM orders /* @names */ WHERE name IN (@NAMES) OR id IN (@ids, @names2) -- @names\nORDER BY id",
            new Dictionary<string, object?>
            {
                ["names"] = new[] { "it's @names", "tea", "tea" },
                ["names2"] = 99,
                ["@ids"] = TaskRunner.NewTable("id:Integer", [4]),
            }));

        Assert.Equal([1L, 3L, 4L], table.Rows.Select(r => r[0]));
        Assert.Equal("@names", table[0, "@names"]);
    }

    [Fact]
    public async Task Lists_do_not_clash_with_other_parameters()
    {
        var table = await Run<Table>("database.query", new DatabaseQueryInput(
            "shop", "SELECT id FROM orders WHERE id IN (@id) AND id <> @id_0", new Dictionary<string, object?> { ["id"] = new[] { 1, 2 }, ["id_0"] = 1 }));

        Assert.Equal(2L, Assert.Single(table.Rows)[0]);
    }

    [Theory]
    [InlineData("[@ids]")]
    [InlineData("`@ids`")]
    [InlineData("\"@ids\"")]
    public async Task A_list_leaves_quoted_names_alone(string name)
    {
        Sql("CREATE TABLE quoted (id INTEGER, [@ids] TEXT, [@ids_0] TEXT)");
        Sql("INSERT INTO quoted VALUES (1, 'right', 'wrong')");

        var table = await Run<Table>("database.query", new DatabaseQueryInput(
            "shop", $"SELECT {name} FROM quoted WHERE id IN (@ids)", new Dictionary<string, object?> { ["ids"] = new[] { 1 } }));

        Assert.Equal("right", Assert.Single(table.Rows)[0]);
    }

    [Fact]
    public async Task List_mistakes_are_explained()
    {
        async Task<string> Message(object value, string sql = "SELECT id FROM orders WHERE id NOT IN (@ids)") => (await Error(
            "database.query", new DatabaseQueryInput("shop", sql, new Dictionary<string, object?> { ["ids"] = value }))).Message;

        Assert.Contains("is empty", await Message(Array.Empty<int>()));
        Assert.Contains("has an empty value", await Message(new int?[] { 1, null }));
        Assert.Contains("2 columns", await Message(TaskRunner.NewTable("a b", ["1", "2"])));
        Assert.Contains("doesn't use the list 'ids'", await Message(new[] { 1 }, "SELECT '@ids', 1 AS a"));
    }

    [Fact]
    public async Task Lists_work_in_json()
    {
        var definition = PipelineJson.Parse("""
            { "name": "some", "output": "done", "steps": [
              { "id": "done", "task": "database.execute", "input": { "value": {
                  "database": "shop", "sql": "UPDATE orders SET paid = 7 WHERE id IN (@ids)", "parameters": { "ids": [1, 2, 3] } } } } ] }
            """);

        var run = _fixture.Engine.Submit(_fixture.Engine.CreatePipeline(definition));

        Assert.Equal(2L, (await run.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<long>());
        Assert.Equal(2L, Scalar("SELECT count(*) FROM orders WHERE paid = 7"));
    }

    // --- execute

    [Fact]
    public async Task Execute_tells_how_many_rows_changed()
    {
        Assert.Equal(1L, await Run<long>("database.execute", new DatabaseExecuteInput(
            "shop", "UPDATE orders SET name = @name WHERE id = @id", new Dictionary<string, object?> { ["name"] = "milk", ["id"] = 2 })));
        Assert.Equal("milk", Scalar("SELECT name FROM orders WHERE id = 2"));
        Assert.Equal(0L, await Run<long>("database.execute", new DatabaseExecuteInput("shop", "DELETE FROM orders WHERE id = 99")));
        Assert.IsType<SqliteException>(await Error("database.execute", new DatabaseExecuteInput("shop", "DELETE FROM nothing")));
    }

    // --- write

    [Fact]
    public async Task Written_rows_can_be_read_back()
    {
        Column[] columns = [.. Enum.GetValues<ColumnType>().Select(t => new Column($"{t} \"x\"", t))];
        Sql($"CREATE TABLE \"odd \"\"name\"\"\" ({string.Join(", ", columns.Select(c => $"\"{c.Name.Replace("\"", "\"\"")}\" {(c.Type is ColumnType.Integer or ColumnType.Boolean ? "INTEGER" : c.Type == ColumnType.Double ? "REAL" : "TEXT")}"))})");
        var table = new Table(
            columns,
            [
                ["it's", long.MinValue, 1.50m, 0.1, true, new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5).AddTicks(1)],
                [null, null, null, null, null, null, null],
            ]);

        var written = await Run<DatabaseWriteResult>("database.write", new DatabaseWriteInput("shop", table, "odd \"name\""));
        var copy = await Run<Table>("database.query", new DatabaseQueryInput("shop", "SELECT * FROM \"odd \"\"name\"\"\"", Columns: columns));

        Assert.Equal(new DatabaseWriteResult(2, 0, 0), written);
        Assert.Equal(table.Columns, copy.Columns);
        Assert.Equal(table.Rows, copy.Rows);
    }

    [Theory]
    [InlineData(DatabaseWriteMode.Update, 0, 1, 1, "coffee,NULL")]
    [InlineData(DatabaseWriteMode.Upsert, 1, 1, 0, "coffee,NULL,milk")]
    public async Task Existing_rows_are_changed(DatabaseWriteMode mode, int inserted, int updated, int notFound, string names)
    {
        var rows = TaskRunner.NewTable("id:Integer name", [1, "coffee"], [9, "milk"]);

        var result = await Run<DatabaseWriteResult>("database.write", new DatabaseWriteInput("shop", rows, "orders", mode, ["id"]));

        Assert.Equal(new DatabaseWriteResult(inserted, updated, notFound), result);
        Assert.Equal(names, Scalar("SELECT group_concat(coalesce(name, 'NULL')) FROM (SELECT name FROM orders ORDER BY id)"));

        // Columns that weren't mentioned keep their values.
        Assert.Equal("1.50", Scalar("SELECT price FROM orders WHERE id = 1"));
    }

    [Fact]
    public async Task Only_missing_rows_are_inserted()
    {
        // The last one repeats a new key.
        var rows = TaskRunner.NewTable("id:Integer name", [1, "coffee"], [9, "milk"], [9, "juice"]);

        var result = await Run<DatabaseWriteResult>(
            "database.write", new DatabaseWriteInput("shop", rows, "orders", DatabaseWriteMode.InsertMissing, ["id"]));

        Assert.Equal(new DatabaseWriteResult(1, 0, 0, 2), result);
        Assert.Equal("tea,milk", Scalar("SELECT group_concat(name) FROM (SELECT name FROM orders WHERE id IN (1, 9) ORDER BY id)"));
    }

    [Fact]
    public async Task Upsert_of_a_repeated_key_keeps_the_last_row()
    {
        // More than fits in one batch. The database sees "K5" and "k5" as the same key.
        Sql("CREATE TABLE codes (code TEXT PRIMARY KEY COLLATE NOCASE, n INTEGER)");
        var rows = TaskRunner.NewTable(
            "code n:Integer",
            [.. Enumerable.Range(0, 1200).Select(i => new object?[] { $"k{i}", i }), ["K1199", -1], ["k5", -2], ["K1199", -3]]);

        var result = await Run<DatabaseWriteResult>(
            "database.write", new DatabaseWriteInput("shop", rows, "codes", DatabaseWriteMode.Upsert, ["code"]));

        Assert.Equal(new DatabaseWriteResult(1200, 3, 0), result);
        Assert.Equal("-2,-3", Scalar("SELECT group_concat(n) FROM (SELECT n FROM codes WHERE code IN ('k5', 'k1199') ORDER BY n DESC)"));
    }

    [Fact]
    public async Task Upsert_works_with_only_keys()
    {
        var rows = TaskRunner.NewTable("id:Integer", [1], [9]);

        Assert.Equal(
            new DatabaseWriteResult(1, 1, 0),
            await Run<DatabaseWriteResult>("database.write", new DatabaseWriteInput("shop", rows, "orders", DatabaseWriteMode.Upsert, ["id"])));
        Assert.Contains("every column is a key", (await Error(
            "database.write", new DatabaseWriteInput("shop", rows, "orders", DatabaseWriteMode.Update, ["id"]))).Message);
    }

    [Fact]
    public async Task Failed_write_changes_nothing()
    {
        // The third row breaks the primary key.
        var error = await Error("database.write", new DatabaseWriteInput("shop", TaskRunner.NewTable("id:Integer", [7], [8], [1]), "orders"));

        Assert.IsType<SqliteException>(error);
        Assert.Equal(2L, Count());
        Assert.Contains(_fixture.Log.Entries, e => e.Message.StartsWith("Row 3 couldn't be written", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Key_that_matches_several_rows_changes_nothing()
    {
        Sql("INSERT INTO orders (id, name) VALUES (3, 'tea')");
        var rows = TaskRunner.NewTable("name paid:Integer", ["tea", 5]);

        var error = await Error("database.write", new DatabaseWriteInput("shop", rows, "orders", DatabaseWriteMode.Update, ["name"]));

        Assert.Contains("matches 2 rows", error.Message);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM orders WHERE paid = 5"));
    }

    [Fact]
    public async Task Write_mistakes_are_explained()
    {
        var rows = TaskRunner.NewTable("id:Integer name", [null, "x"]);

        Assert.Contains("Did you mean Update, Upsert or InsertMissing", (await Error("database.write", new DatabaseWriteInput("shop", rows, "orders", Keys: ["id"]))).Message);
        Assert.Contains("at least one key", (await Error("database.write", new DatabaseWriteInput("shop", rows, "orders", DatabaseWriteMode.Upsert))).Message);
        Assert.Contains("Row 1 has no value in key column 'id'", (await Error(
            "database.write", new DatabaseWriteInput("shop", rows, "orders", DatabaseWriteMode.Upsert, ["id"]))).Message);
    }

    // --- delete

    [Fact]
    public async Task Delete_removes_exactly_the_given_rows()
    {
        Sql("DELETE FROM orders");
        Sql("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 3000) INSERT INTO orders (id, name) SELECT i, 'n' || (i % 2) FROM n");

        // Enough for several batches, with a repeat and a row that isn't there.
        var rows = TaskRunner.NewTable("id:Integer name", [.. Enumerable.Range(1, 2500).Append(1).Append(9999).Select(i => new object?[] { i, "n1" })]);

        Assert.Equal(1250L, await Run<long>("database.delete", new DatabaseDeleteInput("shop", rows, "orders", ["id", "name"])));
        Assert.Equal(1750L, Count());
        Assert.Equal(0L, await Run<long>("database.delete", new DatabaseDeleteInput("shop", TaskRunner.NewTable("id:Integer"), "orders", ["id"])));
        Assert.Equal(1750L, Count());
    }

    [Fact]
    public async Task Too_many_deletes_delete_nothing()
    {
        var rows = TaskRunner.NewTable("id:Integer", [1], [2], [3]);

        Assert.Contains("more than 1 rows", (await Error("database.delete", new DatabaseDeleteInput("shop", rows, "orders", ["id"], MaxRows: 1))).Message);
        Assert.Equal(2L, Count());
        Assert.Equal(2L, await Run<long>("database.delete", new DatabaseDeleteInput("shop", rows, "orders", ["id"], MaxRows: 2)));
    }

    [Fact]
    public async Task Delete_without_a_key_deletes_nothing()
    {
        Assert.Contains("at least one key", (await Error("database.delete", new DatabaseDeleteInput("shop", TaskRunner.NewTable("id", ["1"]), "orders", []))).Message);
        Assert.Contains("no value", (await Error(
            "database.delete", new DatabaseDeleteInput("shop", TaskRunner.NewTable("id:Integer", [1], [null]), "orders", ["id"]))).Message);
        Assert.Equal(2L, Count());
    }

    // --- connections and types

    [Fact]
    public void Names_are_quoted_for_each_database()
    {
        Assert.Equal("\"a\"\"b\"", DatabaseSyntax.Standard.Quote("a\"b"));
        Assert.Equal("[sales].[a]]b]", DatabaseSyntax.SqlServer.Quote("sales", "a]b"));
        Assert.Equal("`a``b`", DatabaseSyntax.MySql.Quote(null, "a`b"));
    }

    [Fact]
    public void Same_name_cannot_be_used_twice() =>
        Assert.Throws<ArgumentException>(() => new EngineFixture(engine => engine
            .AddDatabase("a", _ => new SqliteConnection()).AddDatabase("A", _ => new SqliteConnection())));

    [Fact]
    public void Types_of_other_databases_are_understood()
    {
        Assert.Equal(ColumnType.Date, DatabaseValues.GetType("a", typeof(DateTime), "date"));
        Assert.Equal(ColumnType.DateTime, DatabaseValues.GetType("a", typeof(DateTime), "Date", dateHasTime: true));
        Assert.Equal(ColumnType.DateTime, DatabaseValues.GetType("a", typeof(DateTimeOffset), "x"));
        Assert.Equal(new DateTime(2026, 1, 2), DatabaseSyntax.Oracle.ToParameter(new DateOnly(2026, 1, 2)));
        Assert.Equal(1, DatabaseSyntax.Oracle.ToParameter(true));
        Assert.Equal(true, DatabaseSyntax.Standard.ToParameter(true));
        var parameter = new Microsoft.Data.Sqlite.SqliteParameter();
        DatabaseSyntax.SqlServer.SetValue(parameter, new DateTime(2026, 1, 2));
        Assert.Equal(System.Data.DbType.DateTime2, parameter.DbType);
        Assert.Equal(true, DatabaseValues.ToCell((short)1, ColumnType.Boolean));
        Assert.Throws<FormatException>(() => DatabaseValues.ToCell(2, ColumnType.Boolean));
        Assert.Equal(ColumnType.Text, DatabaseValues.GetType("a", typeof(Guid), "x"));
        Assert.Equal(new DateOnly(2026, 1, 2), DatabaseValues.ToCell(new DateTime(2026, 1, 2), ColumnType.Date));
        Assert.Equal(
            new DateTime(2026, 1, 2, 1, 0, 0, DateTimeKind.Utc),
            DatabaseValues.ToCell(new DateTimeOffset(2026, 1, 2, 3, 0, 0, TimeSpan.FromHours(2)), ColumnType.DateTime));
        Assert.Equal("01:02:03", DatabaseValues.ToCell(new TimeOnly(1, 2, 3), ColumnType.Text));
        Assert.Equal("01:02:03", DatabaseValues.ToCell(new TimeSpan(1, 2, 3), ColumnType.Text));
        Assert.Throws<FormatException>(() => DatabaseValues.ToCell(ulong.MaxValue, ColumnType.Integer));
    }

    [Fact]
    public async Task Json_pipeline_can_pass_parameters()
    {
        var definition = PipelineJson.Parse("""
            { "name": "since", "output": "rows", "steps": [
              { "id": "rows", "task": "database.query", "input": { "fields": {
                  "database": { "value": "shop" },
                  "sql": { "value": "SELECT id FROM orders WHERE id > @since" },
                  "parameters": { "from": "$input" } } } } ] }
            """);

        var run = _fixture.Engine.Submit(
            _fixture.Engine.CreatePipeline(definition), new Dictionary<string, object?> { ["since"] = 1 });

        Assert.Equal(2L, (await run.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<Table>()[0, "id"]);
    }

    private async Task<T> Run<T>(string type, object input) => (await _fixture.RunAsync(type, input)).GetOutput<T>();

    private async Task<Exception> Error(string type, object input) => (await _fixture.RunAsync(type, input)).Error!;

    private object? Scalar(string sql)
    {
        using var command = _keepAlive.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private void Sql(string sql) => Scalar(sql);

    private long Count() => (long)Scalar("SELECT count(*) FROM orders")!;
}
