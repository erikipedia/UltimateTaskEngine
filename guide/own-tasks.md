# Your own tasks

A task is a class with one method, a name, an input type and an output type.

```csharp
[TaskType("text.word-count")]
public sealed class WordCountTask : ITask<string, int>
{
    public Task<int> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
}

// At startup:
services.AddLogging();
services.AddUltimateTaskEngine(engine => engine.AddTasksFrom(typeof(WordCountTask).Assembly));

// Then, with the TaskEngine service:
engine.Start();
var result = await engine.Submit("text.word-count", "one two three").Completion;
Console.WriteLine(result.GetOutput<int>()); // 3
await engine.StopAsync();
```

A task's constructor can take any service that your application registers. A new instance is made for every run. `context` has the run's id, the attempt, the time the run started and a logger.

- Pass the cancellation token on to everything that takes one. It's how time limits and stopping work.
- Throw an exception if something goes wrong. The run then fails with that error, and the task type's policy decides what happens next.
- Decide what happens if the task runs twice. [Crashes, retries and limits](reliability.md#making-a-task-safe-to-repeat) shows how.

## Tasks for your own systems

There are no ready-made tasks for particular business systems, such as accounting or sales. If `web.get-table` and `web.send-rows` aren't enough for yours, write tasks for it. [`samples/UltimateTaskEngine.Samples.Accounting`](../samples/UltimateTaskEngine.Samples.Accounting) shows how, for an accounting service that's made up:

- **Settings** come from configuration, and are checked when the application starts.
- **The login** belongs to the application, which hands the tasks something that sends requests. The demo keeps an OAuth refresh token and renews it. The tasks never see a token.
- **Reading** goes page by page and always gives a `Table` with the same typed columns, so that the ready-made table tasks work on it.
- **Writing** says for each row whether it worked, and is safe to repeat: every payment has a number of its own, so none is made twice.
- **Errors** say what went wrong. Only trouble that can pass, such as a busy service, is tried again.

To see it work, with a stand-in for the service on your own computer:

```
dotnet run --project samples/UltimateTaskEngine.Samples.AccountingDemo
```

[Back to the overview](../README.md)
