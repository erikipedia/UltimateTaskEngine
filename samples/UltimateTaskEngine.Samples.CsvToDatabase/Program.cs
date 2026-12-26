using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UltimateTaskEngine;
using UltimateTaskEngine.Tasks;

// The files are next to the program.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);
const string Database = "Data Source=shop.db";
await using (var connection = new SqliteConnection(Database))
{
    await connection.OpenAsync();
    var create = connection.CreateCommand();
    create.CommandText = "CREATE TABLE IF NOT EXISTS orders (id INTEGER PRIMARY KEY, customer TEXT, ordered TEXT, status TEXT, total TEXT)";
    await create.ExecuteNonQueryAsync();
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddUltimateTaskEngine(engine => engine
    .AddFileTasks("data")
    .AddTableTasks()
    .AddDatabaseTasks()
    .AddDatabase("shop", _ => new SqliteConnection(Database)));
using var host = builder.Build();

var engine = host.Services.GetRequiredService<TaskEngine>();
engine.Start();
var pipeline = engine.CreatePipeline(PipelineJson.Parse(await File.ReadAllTextAsync("import-orders.json")));
var result = await engine.Submit(pipeline, "data/orders.csv").Completion;
await engine.StopAsync();
if (!result.Succeeded)
{
    Console.Error.WriteLine(result.Error);
    return 1;
}

var written = result.GetOutput<DatabaseWriteResult>();
Console.WriteLine($"{written.Inserted} orders added, {written.Updated} updated.");
return 0;
