using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using UltimateTaskEngine.Tasks;
using Xunit.Abstractions;

namespace UltimateTaskEngine.ServerTests;

/// <summary>The same tests for every server. Each test makes its own table and drops it again.</summary>
public sealed class ServerTests(ITestOutputHelper output) : IAsyncLifetime
{
    // A name that only works if it's quoted.
    private readonly string _table = $"Order s{Guid.NewGuid():N}"[..20];
    private Server _server = null!;
    private ServiceProvider _provider = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Null if the test was skipped.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (_provider is not null)
        {
            await SqlAsync($"DROP TABLE {Name(_table)}");
            await _provider.DisposeAsync();
        }
    }

    [Theory]
    [On(nameof(Server.SqlServer)), On(nameof(Server.Postgres)), On(nameof(Server.MySql)), On(nameof(Server.Oracle))]
    public async Task Every_type_comes_back_unchanged(Server server)
    {
        Column[] columns = [.. Enum.GetValues<ColumnType>().Select(t => new Column($"{t} x", t))];
        await StartAsync(server, columns);
        var table = new Table(
            columns,
            [
                ["it's Grüße 日本", 9007199254740993L, 1234.5m, 0.1, true, new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5).AddMicroseconds(6)],
                [null, null, null, null, null, null, null],
                ["x", -1L, -0.0001m, -1.5E+100, false, new DateOnly(1999, 12, 31), new DateTime(1999, 12, 31)],
            ]);

        Assert.Equal(new DatabaseWriteResult(3, 0, 0), await Run<DatabaseWriteResult>("database.write", new DatabaseWriteInput("db", table, _table)));

        var copy = await Run<Table>("database.query", new DatabaseQueryInput("db", $"SELECT * FROM {Name(_table)}", Columns: columns));
        Assert.Equal(table.Columns, copy.Columns);
        // One row at a time, so that a failure shows the whole row.
        Assert.All(Sorted(table).Zip(Sorted(copy)), pair => Assert.Equal(pair.First, pair.Second));

        // Without being told the types, the query must at least work, also when there are no rows.
        await Run<Table>("database.query", new DatabaseQueryInput("db", $"SELECT * FROM {Name(_table)}"));
        await Run<Table>("database.query", new DatabaseQueryInput("db", $"SELECT * FROM {Name(_table)} WHERE 1 = 0"));
    }

    [Theory]
    [On(nameof(Server.SqlServer)), On(nameof(Server.Postgres)), On(nameof(Server.MySql)), On(nameof(Server.Oracle))]
    public async Task Values_go_to_the_right_columns(Server server)
    {
        // The key comes first, but last in the UPDATE. All columns have the same type, so a mix-up wouldn't be an error.
        Column[] columns = [new("id", ColumnType.Integer), new("a", ColumnType.Integer), new("b", ColumnType.Integer)];
        await StartAsync(server, columns);
        await WriteAsync(new Table(columns, [[1, 10, 100], [2, 20, 200], [100, 1, 1]]));

        var upsert = await WriteAsync(new Table(columns, [[1, 2, 100], [3, 30, 300]]), DatabaseWriteMode.Upsert, "id");
        var update = await WriteAsync(new Table([columns[2], columns[0]], [[222, 2], [0, 9]]), DatabaseWriteMode.Update, "id");
        var onlyKeys = await WriteAsync(new Table([columns[0]], [[1], [4]]), DatabaseWriteMode.Upsert, "id");
        var unchanged = await WriteAsync(new Table([columns[0], columns[1]], [[1, 2]]), DatabaseWriteMode.Upsert, "id");

        Assert.Equal(new DatabaseWriteResult(1, 1, 0), upsert);
        Assert.Equal(new DatabaseWriteResult(0, 1, 1), update);
        Assert.Equal(new DatabaseWriteResult(1, 1, 0), onlyKeys);
        Assert.Equal(new DatabaseWriteResult(0, 1, 0), unchanged);
        Assert.Equal(["1,2,100", "2,20,222", "3,30,300", "4,,", "100,1,1"], await ReadAsync(columns));
    }

    [Theory]
    [On(nameof(Server.SqlServer)), On(nameof(Server.Postgres)), On(nameof(Server.MySql)), On(nameof(Server.Oracle))]
    public async Task Parameters_are_matched_by_name(Server server)
    {
        Column[] columns = [new("id", ColumnType.Integer), new("a", ColumnType.Integer), new("day", ColumnType.Date), new("ok", ColumnType.Boolean)];
        await StartAsync(server, columns);
        var day = new DateOnly(2026, 1, 2);
        await WriteAsync(new Table(columns, [[1, 5, day, true], [5, 1, day, true]]));
        var (p, id, a) = (server.Syntax.ParameterPrefix, server.Syntax.Quote("id"), server.Syntax.Quote("a"));

        // Given in another order than the query uses them, and one is used twice.
        var found = await Run<Table>("database.query", new DatabaseQueryInput(
            "db",
            $"SELECT {id} FROM {Name(_table)} WHERE {id} = {p}first AND {a} = {p}second AND {id} < {p}second AND {Name("day")} = {p}onday AND {Name("ok")} = {p}isok",
            new Dictionary<string, object?> { ["isok"] = true, ["second"] = 5, ["onday"] = day, ["first"] = 1 },
            [new Column("id", ColumnType.Integer)]));

        Assert.Equal(1L, Assert.Single(found.Rows)[0]);
    }

    [Theory]
    [On(nameof(Server.SqlServer)), On(nameof(Server.Postgres)), On(nameof(Server.MySql)), On(nameof(Server.Oracle))]
    public async Task Failed_writes_change_nothing(Server server)
    {
        Column[] columns = [new("id", ColumnType.Integer), new("a", ColumnType.Integer), new("b", ColumnType.Integer)];
        await StartAsync(server, columns);
        await SqlAsync($"CREATE UNIQUE INDEX {Name($"{_table}i")} ON {Name(_table)} ({Name("id")})");
        await WriteAsync(new Table(columns, [[1, 5, 0], [2, 5, 0]]));

        var duplicate = await RunAsync("database.write", new DatabaseWriteInput("db", new Table(columns, [[7, 0, 0], [8, 0, 0], [1, 0, 0]]), _table));
        var ambiguous = await RunAsync("database.write", new DatabaseWriteInput(
            "db", new Table([columns[1], columns[2]], [[5, 9]]), _table, DatabaseWriteMode.Update, ["a"]));

        Assert.IsAssignableFrom<DbException>(duplicate.Error);
        Assert.Contains("matches 2 rows", ambiguous.Error!.Message);
        Assert.Equal(["1,5,0", "2,5,0"], await ReadAsync(columns));
    }

    [Theory]
    [On(nameof(Server.SqlServer)), On(nameof(Server.Postgres)), On(nameof(Server.MySql)), On(nameof(Server.Oracle))]
    public async Task Many_rows_can_be_deleted(Server server)
    {
        Column[] columns = [new("id", ColumnType.Integer), new("day", ColumnType.Date)];
        await StartAsync(server, columns);
        var day = new DateOnly(2026, 1, 2);
        await WriteAsync(new Table(columns, Enumerable.Range(1, 1500).Select(i => new object?[] { i, i % 2 == 0 ? day : day.AddDays(1) })));

        var deleted = await Run<long>("database.delete", new DatabaseDeleteInput(
            "db", new Table(columns, Enumerable.Range(1, 1400).Select(i => new object?[] { i, day })), _table, ["id", "day"]));

        Assert.Equal(700L, deleted);
        Assert.Equal(800, (await ReadAsync(columns)).Length);
    }

    [Theory]
    [On(nameof(Server.SqlServer)), On(nameof(Server.Postgres)), On(nameof(Server.MySql)), On(nameof(Server.Oracle))]
    public async Task Every_type_can_be_upserted(Server server)
    {
        Column[] columns = [new("id", ColumnType.Integer), .. Enum.GetValues<ColumnType>().Select(t => new Column($"{t} x", t))];
        await StartAsync(server, columns);
        object?[] full = ["it's; Grüße", 5L, 1234.5m, 0.1, true, new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5).AddMicroseconds(6)];
        object?[] empty = new object?[full.Length];

        // The nulls come first, because a type can't be told from them. 2 is new and comes twice.
        var first = await WriteAsync(new Table(columns, [[1, .. empty], [2, .. empty], [3, .. full], [2, .. full]]), DatabaseWriteMode.Upsert, "id");
        var second = await WriteAsync(new Table(columns, [[4, .. empty], [1, .. full], [3, .. empty], [4, .. full], [4, .. empty]]), DatabaseWriteMode.Upsert, "id");
        var missing = await WriteAsync(new Table(columns, [[1, .. empty], [5, .. empty], [6, .. full], [5, .. full]]), DatabaseWriteMode.InsertMissing, "id");

        Assert.Equal(new DatabaseWriteResult(3, 1, 0), first);
        Assert.Equal(new DatabaseWriteResult(1, 4, 0), second);
        Assert.Equal(new DatabaseWriteResult(2, 0, 0, 2), missing);
        var copy = await Run<Table>("database.query", new DatabaseQueryInput("db", $"SELECT * FROM {Name(_table)}", Columns: columns));
        Assert.Equal(
            Sorted(new Table(columns, [[1, .. full], [2, .. full], [3, .. empty], [4, .. empty], [5, .. empty], [6, .. full]])), Sorted(copy));
    }

    [Theory]
    [On(nameof(Server.SqlServer)), On(nameof(Server.Postgres)), On(nameof(Server.MySql)), On(nameof(Server.Oracle))]
    public async Task Statements_lists_and_limits_work(Server server)
    {
        Column[] columns = [new("id", ColumnType.Integer), new("a", ColumnType.Integer), new("b", ColumnType.Integer)];
        await StartAsync(server, columns);
        await WriteAsync(new Table(columns, Enumerable.Range(1, 3000).Select(i => new object?[] { i, 0, 0 })));
        var ids = new Dictionary<string, object?> { ["ids"] = new[] { 1, 3, 9999 }, ["a"] = 7 };
        var p = server.Syntax.ParameterPrefix;

        var changed = await Run<long>("database.execute", new DatabaseExecuteInput(
            "db", $"UPDATE {Name(_table)} SET {Name("a")} = {p}a WHERE {Name("id")} IN ({p}ids)", ids));
        var tooMany = await RunAsync("database.query", new DatabaseQueryInput("db", $"SELECT * FROM {Name(_table)}", MaxRows: 10));
        var notDeleted = await RunAsync("database.delete", new DatabaseDeleteInput(
            "db", new Table([columns[1]], [[0]]), _table, ["a"], MaxRows: 100));

        Assert.Equal(2L, changed);
        Assert.Contains("more than 10 rows", tooMany.Error!.Message);
        Assert.Contains("more than 100 rows", notDeleted.Error!.Message);
        var rows = await ReadAsync(columns);
        Assert.Equal(3000, rows.Length);
        Assert.Equal(["1,7,0", "2,0,0", "3,7,0"], rows[..3]);
    }

    [Theory]
    [On(nameof(Server.SqlServer)), On(nameof(Server.Postgres)), On(nameof(Server.MySql)), On(nameof(Server.Oracle))]
    public async Task Many_rows_are_written_quickly(Server server)
    {
        const int count = 20_000;
        Column[] columns = [new("id", ColumnType.Integer), new("a"), new("b", ColumnType.Decimal)];
        await StartAsync(server, columns);
        await SqlAsync($"CREATE UNIQUE INDEX {Name($"{_table}i")} ON {Name(_table)} ({Name("id")})");
        Table Rows(int first) => new(columns, Enumerable.Range(first, count).Select(i => new object?[] { i, $"Name {i}", i / 100m }));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await WriteAsync(Rows(0));
        var insert = clock.Elapsed;
        clock.Restart();
        var result = await WriteAsync(Rows(count / 2), DatabaseWriteMode.Upsert, "id");
        var upsert = clock.Elapsed;

        output.WriteLine($"{server}: {count} rows inserted in {insert.TotalSeconds:0.0} s and upserted in {upsert.TotalSeconds:0.0} s");
        Assert.Equal(new DatabaseWriteResult(count / 2, count / 2, 0), result);

        // Far more than it needs, so that a slow computer doesn't matter, but one row at a time over a network would fail.
        Assert.InRange(insert + upsert, TimeSpan.Zero, TimeSpan.FromSeconds(60));
    }

    [Theory]
    [On(nameof(Server.Oracle))]
    public async Task Oracle_dates_keep_their_time(Server server)
    {
        await StartAsync(server, [new("id", ColumnType.Integer)]);

        var table = await Run<Table>("database.query", new DatabaseQueryInput(
            "db", "SELECT TO_DATE('2026-01-02 03:04:05', 'YYYY-MM-DD HH24:MI:SS') AS \"d\" FROM dual"));

        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), Assert.Single(table.Rows)[0]);
    }

    // In SQLite, brackets are quotes and a list in them is left alone. Here they're part of the SQL.
    [Theory]
    [On(nameof(Server.Postgres))]
    public async Task Postgres_arrays_take_a_list(Server server)
    {
        Column[] columns = [new("id", ColumnType.Integer)];
        await StartAsync(server, columns);
        await WriteAsync(new Table(columns, [[1], [2], [3]]));

        var table = await Run<Table>("database.query", new DatabaseQueryInput(
            "db",
            $"SELECT {Name("id")} FROM {Name(_table)} WHERE {Name("id")} = ANY(ARRAY[@ids]) ORDER BY {Name("id")}",
            new Dictionary<string, object?> { ["ids"] = new[] { 1, 3 } }));

        Assert.Equal([1L, 3L], table.Rows.Select(r => Convert.ToInt64(r[0], CultureInfo.InvariantCulture)));
    }

    private static string[] Sorted(Table table) =>
        [.. table.Rows.Select(r => string.Join('|', r.Select(c => c is null ? "NULL" : $"{c.GetType().Name} {Format(c)}"))).Order(StringComparer.Ordinal)];

    // Databases fill decimals up with zeros, which doesn't change their value.
    private static string Format(object cell) => cell switch
    {
        decimal number => number.ToString("0.############", CultureInfo.InvariantCulture),
        DateTime time => time.ToString("O"),
        IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
        _ => cell.ToString()!,
    };

    private async Task StartAsync(Server server, Column[] columns)
    {
        await server.WaitUntilReadyAsync();
        _server = server;
        await SqlAsync($"CREATE TABLE {Name(_table)} ({string.Join(", ", columns.Select(c => $"{Name(c.Name)} {server.Types[(int)c.Type]}"))})");
        _provider = new ServiceCollection()
            .AddLogging()
            .AddUltimateTaskEngine(engine => engine.AddDatabaseTasks().AddDatabase("db", _ => server.Connect(), server.Syntax))
            .BuildServiceProvider();
        _provider.GetRequiredService<TaskEngine>().Start();
    }

    private string Name(string name) => _server.Syntax.Quote(name);

    private async Task SqlAsync(string sql)
    {
        await using var connection = _server.Connect();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private Task<DatabaseWriteResult> WriteAsync(Table rows, DatabaseWriteMode mode = DatabaseWriteMode.Insert, params string[] keys) =>
        Run<DatabaseWriteResult>("database.write", new DatabaseWriteInput("db", rows, _table, mode, keys));

    private async Task<string[]> ReadAsync(Column[] columns) =>
    [
        .. (await Run<Table>("database.query", new DatabaseQueryInput(
            "db", $"SELECT * FROM {Name(_table)} ORDER BY {Name("id")}", Columns: columns))).Rows.Select(r => string.Join(',', r)),
    ];

    private async Task<T> Run<T>(string type, object input) => (await RunAsync(type, input)).GetOutput<T>();

    private Task<TaskRunResult> RunAsync(string type, object input) =>
        _provider.GetRequiredService<TaskEngine>().Submit(type, input).Completion.WaitAsync(TimeSpan.FromMinutes(2));
}
