# Running jobs

`UltimateTaskEngine.Hosting` runs pipelines by themselves in a .NET host, such as a Windows service: on a schedule, whenever a file arrives in a folder, or when the application asks. It keeps the history of every run in a SQLite file, and it can answer questions about it on this computer.

```csharp
builder.Services.AddUltimateTaskEngine(engine => engine.AddFileTasks("data").AddTableTasks());
builder.Services.AddTaskEngineHost(host =>
{
    host.UseSqliteHistory("data/history.db");
    host.AddJob("nightly", PipelineJson.Parse(File.ReadAllText("nightly.json")))
        .OnSchedule("0 2 * * *", TimeZoneInfo.FindSystemTimeZoneById("Europe/Oslo"));
    host.AddJob("incoming", "pipelines/import.json")
        .OnFileArrival("data/inbox", "*.csv", o => (o.DoneFolder, o.FailedFolder) = ("data/done", "data/failed"));
    host.AddStatusApi(5088);
});
```

Jobs can also come from configuration with `host.AddJobs(configuration.GetSection("Jobs"))`; see the example in `samples/UltimateTaskEngine.Samples.Service`.

- **What a job's pipeline gets.** Its input is a `JobRun`: the job's name, what started it, when, the file's path for a file, and when the last run that succeeded with the same data started. `"from": "$input.lastSuccessAt"` gives a database query only what changed since then. A row that changed during that run can come along twice, so write it in a way that's [safe to repeat](reliability.md#making-a-task-safe-to-repeat). It's empty the first time, and again after a change in the job's data.
- **Schedules** are cron, with a time zone and daylight saving time. A run that falls due while the last one is still going is skipped, and the log says so. A run missed while the engine wasn't running is logged, but not made up unless the job says `runMissed`.
- **Files** are taken one at a time, oldest first, once they've stayed unchanged for a while and nothing has them open. Each file is handled once, for as long as it's there; a file that changes counts as new, also if that happens while the old version is being handled. It can be moved to a done or failed folder afterwards. If the application stops halfway through a file, the file stays where it is and is taken again after the next start, so let its pipeline write all or nothing, or in a way that's safe to repeat.
- **Restarts.** Runs that were going when the engine stopped are marked `Interrupted` and logged when it starts again. They aren't run again by themselves, except for files and for [queued runs of jobs that allow it](#after-a-restart). Queued runs that were still waiting go as usual.
- **One copy at a time.** A second copy of the application with the same history file doesn't start, because both would run the same jobs. The first one keeps a file next to the history open for this, `history.db.lock`. Another program that locks the history, such as a backup, makes jobs wait until it's done. Copies with different history files don't know about each other, so don't let them watch the same folder.
- **Mistakes stop the start.** Every job is checked before anything starts, and the error lists every problem: an unknown task, a wrong type, a missing folder, a bad schedule, an unknown setting.
- **A fatal error stops the application,** with exit code 1, so a service manager can restart it.
- **Status API.** Read-only JSON on 127.0.0.1: `GET /status` (the jobs, their next and last runs), `GET /agents` (connected agents: their computers, load, task types and learned run times), `GET /runs?job=…&limit=…` and `GET /runs/{id}` (a run and its steps, with their errors). It answers only requests addressed to `localhost` or `127.0.0.1`, and has no login because it can't change anything and other computers can't reach it.
- Runs are kept for 30 days unless told otherwise. Older ones are deleted at the start and once a day.

## Data for a job

A job can have values of its own, so that two jobs share a pipeline. The pipeline uses them as `$input.data.` and the name:

```csharp
host.AddJob("sales-west", "pipelines/sales.json").WithData("region", "West").OnSchedule("0 6 * * *");
host.AddJob("sales-east", "pipelines/sales.json").WithData("region", "East").OnSchedule("0 6 * * *");
```

In configuration: `"data": { "region": "West", "days": 7 }`, with single values only. They're read as the type the steps need.

The application can also give data when it starts a job, through the `TaskEngineHost` service. `RunNowAsync` waits for the run, and gives null if the job is busy:

```csharp
var result = await host.RunNowAsync("sales-west", new Dictionary<string, object?> { ["region"] = "North" });
```

- If both have a name, the value given at the start counts. So a job's own values are what it uses when nobody says otherwise.
- A name that no step uses is an error, and so is a value of the wrong type or a missing one. For a job's own values that stops the start, like any other mistake in the setup.

## Queued runs

`host.QueueRunAsync(job, data)` puts a run in line and returns its id, without waiting for the run. Once you have the id, the run is in the history file and isn't lost if the application stops or crashes. A job's waiting runs go one after another, instead of being skipped while the job is busy. With it, a web application of your own can start jobs. This is an endpoint in ASP.NET Core, with a login rule of the application's own:

```csharp
app.MapPost("/reports", async (ReportRequest request, TaskEngineHost host) =>
{
    try
    {
        var id = await host.QueueRunAsync("report", new Dictionary<string, object?> { ["region"] = request.Region });
        return Results.Accepted(value: new { id });
    }
    catch (JobQueueFullException)
    {
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }
})
.RequireAuthorization("can-run-reports");

record ReportRequest(string Region);
```

- At most 100 runs of a job wait, unless the job says `WithQueueLimit(…)` (`queueLimit` in configuration). One more is a `JobQueueFullException`.
- **Give no passwords or other secrets in the data.** It's kept as plain text in the history file until the run ends.
- The data is kept as JSON, so use plain values, lists and objects. Something that can't be kept is an `ArgumentException`.
- The status API shows how many are waiting, and `GET /runs/{id}` says `Waiting` until the run starts. A run that can't be started ends up in the history as `Failed`.
- A schedule that falls due while queued runs are going is skipped, as always.

### After a restart

- **Runs that were waiting** go after the next start, in the same order and with the same ids. They use the job as it's set up then. If the data no longer fits, the run ends up in the history as `Failed`.
- **The run that was going** gets time to finish when the application stops normally. If it was cut off, by a crash or because that took too long, it's marked `Interrupted` and doesn't run again. The engine can't know how far it got, and running it again could send an email twice.
- **If the pipeline is [safe to repeat](reliability.md#making-a-task-safe-to-repeat),** let the job say so. Then its queued runs that were cut off run again from the first step, before the ones that wait:

```csharp
host.AddJob("report", "pipelines/report.json").RepeatInterrupted();
```

- In configuration: `"repeatInterrupted": true`. It becomes a new run with a new id, and the old run's error in the history names it. After three starts that ended in a crash it stops trying, in case the run itself is the cause. `RepeatInterrupted(5)` allows five.
- Runs started by a schedule or with `RunNowAsync` aren't repeated.
- If a job is no longer there, its waiting runs are kept for 30 days in case it comes back, and the log says so at each start. After that they end up in the history as `Failed`.

## When a job fails

A job can name another job that runs each time it fails, for example one that sends an email:

```csharp
host.AddJob("nightly", "pipelines/nightly.json").OnSchedule("0 2 * * *").OnFailure("tell-us", alsoIfSkipped: true);
host.AddJob("tell-us", "pipelines/tell-us.json");
```

In configuration: `"onFailure": "tell-us", "alsoIfSkipped": true`. The other job's pipeline gets `$input.failure`, with `job`, `reason` (`failed`, `skipped` or `missed`), `at`, `error`, `step`, `runId` and `filePath`:

```json
{ "id": "message", "task": "text.template", "input": { "fields": {
    "template": { "value": "{{ job }} {{ reason }} at {{ at }}, step {{ step }}: {{ error }}" },
    "values": { "fields": {
        "job": { "from": "$input.failure.job" }, "reason": { "from": "$input.failure.reason" },
        "at": { "from": "$input.failure.at" }, "step": { "from": "$input.failure.step" },
        "error": { "from": "$input.failure.error" } } } } } }
```

- With `alsoIfSkipped`, it also runs when a scheduled run was skipped because the job was busy, or missed because the engine wasn't running. Without it, those are only logged.
- These runs wait in line like queued ones, so several failures at once are all told about. They survive a restart too: what fails while the application is stopping, or stops it, is told about after the next start.
- If that job fails too, it's only logged. So two jobs that name each other can't go on forever.

[Back to the overview](../README.md)
