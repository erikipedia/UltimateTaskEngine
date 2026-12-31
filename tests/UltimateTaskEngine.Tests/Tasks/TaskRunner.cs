using System.Globalization;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>Runs standard tasks through a real engine.</summary>
public abstract class TaskRunner : IAsyncLifetime
{
    private readonly EngineFixture _fixture = new(engine => engine.AddTableTasks().AddFileTasks(files => files.AllowAnyFolder = true));

    internal EngineFixture Fixture => _fixture;

    public Task InitializeAsync()
    {
        _fixture.Engine.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    internal static Table NewTable(string columns, params object?[][] rows) => new(
        columns.Split(' ').Select(c => c.Split(':')).Select(c => new Column(c[0], c.Length > 1 ? Enum.Parse<ColumnType>(c[1]) : ColumnType.Text)),
        rows);

    protected async Task<T> Run<T>(string taskType, object input) => (await _fixture.RunAsync(taskType, input)).GetOutput<T>();

    /// <summary>Runs a task that makes a table, and returns the table as lines of CSV.</summary>
    protected async Task<string[]> RunToLines(string taskType, object input) => Lines(await Run<Table>(taskType, input));

    protected async Task<Exception> RunToError(string taskType, object input)
    {
        var result = await _fixture.RunAsync(taskType, input);
        Assert.Equal(TaskRunState.Failed, result.State);
        return result.Error!;
    }

    internal static string[] Lines(Table table) =>
    [
        string.Join(',', table.Columns.Select(c => c.Name)),
        .. table.Rows.Select(r => string.Join(',', r.Select(c => c is null ? "NULL" : Cell(c)))),
    ];

    private static string Cell(object value) => value switch
    {
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime time => time.ToString("O", CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!,
    };
}
