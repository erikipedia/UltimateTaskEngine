using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>Runs examples exactly as they are in the guide, behind a step or input that gives them their tables.</summary>
public class GuideExampleTests : IAsyncLifetime
{
    private readonly EngineFixture _fixture = new(engine => engine.AddTableTasks().AddGeoTasks());

    public Task InitializeAsync()
    {
        _fixture.Engine.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task Values_from_texts()
    {
        var messages = TaskRunner.NewTable("id text", ["a", "Order Id: 00123\nOrder date: 12/31/2026\nTotal: $1,234.50\nCustomer: Ann"]);

        Assert.Equal(
            ["id,orderId,ordered,total,customer", "a,00123,2026-12-31,1234.50,Ann"],
            TaskRunner.Lines(await RunAsync<Table>("tables.md", "requests", ("messages", messages))));
    }

    [Fact]
    public async Task Choices_for_values_from_texts()
    {
        // The choices and the pattern that the guide writes out in its text.
        var pipeline = _fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            { "name": "example", "steps": [{ "id": "a", "task": "table.extract-text", "input": { "fields": {
                "table": { "from": "$input.first" }, "column": { "value": "text" }, "unreadable": { "value": "null" },
                "values": { "value": [
                  { "name": "day", "find": "Day: {date}", "which": "last" },
                  { "name": "customer", "find": "Customer:\n{text}", "which": "fail" },
                  { "name": "ref", "pattern": "ref ([A-Z]{2}-\\d+)" }] } } } }], "output": "a" }
            """));
        var texts = TaskRunner.NewTable("text", ["Day: 2026-01-05\nDay: 31 February\nCustomer:\nAnn\nRef AB-12"]);

        var result = await _fixture.Engine.Submit(pipeline, new Tables(texts, texts)).Completion;

        Assert.Equal(["day,customer,ref", "NULL,Ann,AB-12"], TaskRunner.Lines(result.GetOutput<Table>()));
    }

    [Fact]
    public async Task Nearest_place()
    {
        var customers = TaskRunner.NewTable("name latitude:Double longitude:Double", ["Ann", 50.0, 5.0], ["Bob", 10.0, 5.0]);
        var shops = TaskRunner.NewTable("name lat:Double lon:Double", ["far", 51.0, 5.0], ["near", 50.1, 5.0]);

        var result = await RunAsync<Table>("geo.md", "nearest", ("customers", customers), ("shops", shops));

        Assert.Equal(["near", null], result.Rows.Select(r => r[3]));
    }

    [Fact]
    public async Task Converted_coordinates()
    {
        var customers = TaskRunner.NewTable("name latitude:Double longitude:Double", ["Ann", 52.0, -2.0]);

        var result = await RunAsync<Table>("geo.md", "onGrid", ("customers", customers));

        Assert.Equal(["name", "latitude", "longitude", "easting", "northing"], result.Columns.Select(c => c.Name));
        Assert.Equal(400_000, (double)result.Rows[0][3]!, 200.0);
    }

    [Fact]
    public async Task Map()
    {
        var shops = TaskRunner.NewTable("city latitude:Double longitude:Double", ["North", 52.0, -2.0]);

        Assert.Contains("<name>North</name>", await RunAsync<string>("geo.md", "map", ("shops", shops)), StringComparison.Ordinal);
    }

    /// <summary>Runs the step with that id. The tables it takes from other steps come from the pipeline's input instead.</summary>
    private async Task<T> RunAsync<T>(string page, string step, (string Name, Table Table) first, (string Name, Table Table)? second = null)
    {
        var text = (await File.ReadAllTextAsync(Path.Combine(FindRoot(AppContext.BaseDirectory), "guide", page))).ReplaceLineEndings("\n");
        var start = text.IndexOf($"{{ \"id\": \"{step}\"", StringComparison.Ordinal);
        var json = text[start..text.IndexOf("\n```", start, StringComparison.Ordinal)]
            .Replace($"\"from\": \"{first.Name}\"", "\"from\": \"$input.first\"", StringComparison.Ordinal);
        if (second is { } other)
        {
            json = json.Replace($"\"from\": \"{other.Name}\"", "\"from\": \"$input.second\"", StringComparison.Ordinal);
        }

        var pipeline = _fixture.Engine.CreatePipeline(PipelineJson.Parse($$"""{ "name": "example", "steps": [{{json}}], "output": "{{step}}" }"""));
        var result = await _fixture.Engine.Submit(pipeline, new Tables(first.Table, second?.Table ?? first.Table)).Completion;
        return result.GetOutput<T>();
    }

    private static string FindRoot(string folder) =>
        File.Exists(Path.Combine(folder, "UltimateTaskEngine.slnx")) ? folder : FindRoot(Path.GetDirectoryName(folder)!);

    private sealed record Tables(Table First, Table Second);
}
