# UltimateTaskEngine

A library for .NET 10 that runs data work inside your own application: read files, databases and web services, work on the rows, and write the results somewhere else. It needs no server and no account.

You put small, typed tasks together into a pipeline, in JSON or C#. The whole pipeline is checked before anything runs, so a misspelled step or a wrong type is an error at the start and not halfway through. Time limits, retries, schedules, watched folders and a history are included.

> **Status:** a preview, on [NuGet](https://www.nuget.org/packages/UltimateTaskEngine.Tasks). It's tested on Windows and Linux, but names and settings can still change before version 1.0.

## Is it for you?

**A good fit:** imports, exports, reports and synchronizing between systems, up to about a million rows at a time, in a .NET application or Windows service that runs on one server.

**Choose something else if you need:**

- **Work that goes on after a crash where it stopped.** Runs that are waiting in a queue can survive, but not the steps of one that's going. See [what survives](#what-survives-a-crash).
- **More data than fits in memory.** A table is held as a whole. See [how much data](#how-much-data).
- **Several servers that share the work and take over from each other.** There's one engine. [Agents](guide/agents.md) on other computers can do tasks for it, but if it stops, everything stops.
- **A screen to build or watch pipelines.** There's only a read-only status API.

## Quick start

This reads orders from a CSV file, keeps the paid ones and writes them to a SQLite database. Run it from a copy of this repository, with the [.NET 10 SDK](https://dotnet.microsoft.com/download):

```
git clone https://github.com/erikipedia/UltimateTaskEngine.git
cd UltimateTaskEngine
dotnet run --project samples/UltimateTaskEngine.Samples.CsvToDatabase
```

It says `3 orders added, 0 updated.` Run it again and it says `0 orders added, 3 updated.`, because rows that are already there are updated instead of added twice.

The pipeline is [`import-orders.json`](samples/UltimateTaskEngine.Samples.CsvToDatabase/import-orders.json):

```json
{
  "name": "import-orders",
  "steps": [
    { "id": "file", "task": "file.read-text", "input": { "fields": {
        "path": { "from": "$input" } } } },
    { "id": "orders", "task": "table.from-csv", "input": { "fields": {
        "text": { "from": "file" },
        "columns": { "value": [
          { "name": "id", "type": "integer" },
          { "name": "ordered", "type": "date" },
          { "name": "total", "type": "decimal" }] } } } },
    { "id": "paid", "task": "table.filter", "input": { "fields": {
        "table": { "from": "orders" },
        "formula": { "value": "status = 'paid'" } } } },
    { "id": "save", "task": "database.write", "input": { "fields": {
        "database": { "value": "shop" },
        "rows": { "from": "paid" },
        "tableName": { "value": "orders" },
        "mode": { "value": "upsert" },
        "keys": { "value": ["id"] } } } }
  ],
  "output": "save"
}
```

And this is the whole [program](samples/UltimateTaskEngine.Samples.CsvToDatabase/Program.cs):

```csharp
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UltimateTaskEngine;
using UltimateTaskEngine.Tasks;

// The files are next to the program.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);
const string database = "Data Source=shop.db";
await using (var connection = new SqliteConnection(database))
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
    .AddDatabase("shop", _ => new SqliteConnection(database)));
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
```

### In a project of your own

```
dotnet new console
dotnet add package UltimateTaskEngine.Tasks --prerelease
dotnet add package Microsoft.Data.Sqlite
dotnet add package Microsoft.Extensions.Hosting
```

Copy the program, the pipeline and the `data` folder from the sample, and let the build put the files next to the program:

```xml
<ItemGroup>
  <None Update="import-orders.json;data/orders.csv" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

## What survives a crash

- **Runs are in memory.** If the application crashes, no pipeline goes on where it was.
- **The hosting package keeps track in a file.** Queued runs that were waiting go after the next start. Runs that were cut off are marked in the history, and queued ones can start again if you allow it. A file that was being handled is handled again from the beginning.
- **Work can happen twice**, for example when a file is handled again or a task is retried after its answer got lost. Nothing is retried unless you ask for it.
- **So write in a way that's safe to repeat.** The example above does, with `"mode": "upsert"`. A step that sends an email or makes a payment needs more thought.

[Crashes, retries and limits](guide/reliability.md) says exactly what is kept, what can run twice and how to make a task safe to repeat.

## How much data

Tables are held in memory as a whole. This is a pipeline like the one above, with ten columns and a total per customer, on a desktop computer from 2019 (Ryzen 7 3700X):

| Rows | CSV file | Time | Most memory used |
|---|---|---|---|
| 100,000 | 10 MB | 2 s | 160 MB |
| 500,000 | 52 MB | 7 s | 500 MB |
| 1,000,000 | 104 MB | 13 s | 930 MB |

More than half of the time went into writing to the database, which was a SQLite file on the same computer. Larger tables weren't tested. Pipelines that run at the same time each need their own memory. For more data, let the database do the work with `database.execute`, or split it into parts, such as one per day.

## Which packages you need

| To | Use |
|---|---|
| Work with tables, CSV, files, databases and web services, and send email | `UltimateTaskEngine.Tasks` |
| Run pipelines on a schedule, when files arrive or in a queue, with a history | also `UltimateTaskEngine.Hosting` |
| Read mailboxes, or send with OAuth, as Microsoft 365 and Gmail need | also `UltimateTaskEngine.Tasks.Mail` |
| Use MongoDB | also `UltimateTaskEngine.Tasks.MongoDb` |
| Measure distances, find the nearest place, convert coordinates, or use GeoJSON and KML | also `UltimateTaskEngine.Tasks.Geo` |
| Make PDF reports | also `UltimateTaskEngine.Tasks.Pdf` |
| Reach SFTP servers | also `UltimateTaskEngine.Tasks.Sftp` |
| Run only tasks you write yourself | `UltimateTaskEngine`, which all others bring along |

Add each with `--prerelease`, and keep them all on the same version. For a database, add its own .NET library too, such as `Microsoft.Data.SqlClient` or `Npgsql`.

## Guide

| Page | What's in it |
|---|---|
| [Pipelines](guide/pipelines.md) | Steps, where they get their input, `forEach` and conditions |
| [Crashes, retries and limits](guide/reliability.md) | What survives, what can run twice, time limits, parallel work, separate processes, and seeing what happens |
| [Running jobs](guide/jobs.md) | Schedules, watched folders, queued runs, the history and the status API |
| [Your own tasks](guide/own-tasks.md) | Writing a task, and a connector for a system of your own |
| [Tables and formulas](guide/tables.md) | CSV, filters, joins, totals, dates, formulas, and values from texts |
| [Templates](guide/templates.md) | Texts, HTML and JSON with values filled in |
| [Files and SFTP](guide/files.md) | Files on disk, network shares and SFTP servers |
| [Databases and MongoDB](guide/databases.md) | Queries and writing |
| [Web services](guide/web.md) | Logins, paging and busy services |
| [Email](guide/email.md) | Sending, and reading a mailbox |
| [PDF](guide/pdf.md) | Reports |
| [Places](guide/geo.md) | Distances, coordinates and maps |
| [Agents](guide/agents.md) | Experimental: other computers do part of the work |

The [samples](samples) folder has programs to start from:

- `UltimateTaskEngine.Samples.CsvToDatabase`: the quick start above
- `UltimateTaskEngine.Samples.Service`: a Windows service, or a program on any system, that runs jobs
- `UltimateTaskEngine.Samples.AccountingDemo`: tasks for a system of your own
- `UltimateTaskEngine.Samples.Agent`: an agent for another computer

## Why "Ultimate"?

Over the last 20 years I've built four integration engines, and each was good at something the others weren't:

1. A set of static classes that read from different databases and joined the tables in memory.
2. An engine with thorough monitoring and reporting, which did one thing at a time on one computer.
3. An engine that still did only one kind of work, but could spread it over several processes or hand it to other computers.
4. An engine with pipelines that users could build themselves by chaining small, separate tasks, but without the strengths of the first three.

This one is written from scratch to bring their best ideas together. "Ultimate" also means "last", and I'd like this to be the last one I have to write.

## Build

Requires the .NET 10 SDK (see `global.json`).

```
dotnet build
dotnet test
```

The tests use only your own computer. Those for database, MongoDB, SFTP and mail servers are skipped unless there are servers to test against; `eng/test-servers.ps1` starts them in Docker.

Every warning stops the build. `pwsh eng/inspect.ps1` also checks the code with Rider's rules, as GitHub does. `.editorconfig` says which rules are off, and why.

## License

Apache-2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE).
