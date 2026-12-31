# Crashes, retries and limits

The engine works in memory, inside your application. Only the hosting package writes things down. This page says what that means when something goes wrong.

## What survives a crash

| | If the application stops or crashes |
|---|---|
| Runs that are going | Lost. No pipeline goes on where it was. With the hosting package, they're marked `Interrupted` in the history at the next start. Queued runs start again from the beginning if the job says [`RepeatInterrupted`](jobs.md#after-a-restart) |
| A job's queued runs that are waiting | Kept in the history file. They go after the next start, in the same order |
| Other runs that are waiting, such as those from `engine.Submit`, and retries that are due | Lost |
| A file that was being handled | Handled again from the beginning after the next start |
| A scheduled run that fell due meanwhile | Logged, but not made up unless the job says `runMissed` |
| The history, and when each job last succeeded | Kept, in the SQLite file |
| What tasks already did, such as rows written | Stays done. The engine can't undo it |

When the application stops normally, work that's going gets time to finish, as long as the host's shutdown limit allows.

Without the hosting package nothing is written down, so nothing at all survives.

## What can run twice

The engine never promises that something happens exactly once. A task's work can be done more than once when:

- its policy allows retries (`MaxAttempts`, 1 unless you change it). An attempt can fail *after* the work was done, for example when the answer of a web service gets lost;
- a file is handled again because the application stopped halfway;
- a queued run of a job with `RepeatInterrupted` is started again for the same reason;
- a job runs again over the same data, by hand, with `runMissed`, or because a row changed during the last run;
- an agent is lost while its task goes on, and the policy tries again elsewhere.

The engine doesn't retry when it knows that the first attempt may still be going: a task in its own process that ignores its time limit, or a worker process that couldn't be ended.

## Making a task safe to repeat

| Ready-made task | If it runs twice |
|---|---|
| Tables, coordinates, templates, PDF, and everything that only reads | No harm |
| `database.write` with `upsert`, `update` or `insertMissing`, and `database.delete` | No harm, if the keys identify a row |
| `database.write` with `insert` | Doubles the rows, unless the table has a unique key |
| `database.execute` | Depends on the statement. `SET stock = 5` is safe, `SET stock = stock - 1` isn't |
| `file.write-text` with `"ifExists": "replace"` | No harm. `append` adds the text twice, and the default, `fail`, gives an error |
| `web.send`, `web.send-rows` | Depends on the service. Use its own way to recognize a repeat, if it has one |
| `email.send`, `email.send-rows` | Sends the emails again |

In a task of your own, `context.RunId` is the same for every attempt of a run, so a service that accepts such a key can recognize a retry:

```csharp
request.Headers.Add("Idempotency-Key", context.RunId.ToString());
```

It only covers retries. A file or a queued run that's started again after a restart, or a job that runs again, is a new run with a new id. To recognize those too, use something from the data itself, such as the invoice's number.

Put the steps that can't be repeated at the end of a pipeline, so that an error in an earlier step stops it before they run.

## When tasks fail

By default a failed task isn't retried and has no time limit. Set a policy per task type at startup:

```csharp
services.AddUltimateTaskEngine(engine => engine
    .AddTasksFrom(typeof(WordCountTask).Assembly)
    .ConfigureTask("text.word-count", policy =>
    {
        policy.Timeout = TimeSpan.FromSeconds(30);
        policy.MaxAttempts = 3;                      // Waits 1 s, then 2 s.
        policy.MaxConcurrent = 4;
        policy.RetryWhen = error => error is IOException or TimeoutException;
        policy.OnFailure = FailureAction.StopEngine; // Or FailRun, the default.
    }));
```

With `StopEngine`, a final failure stops everything and `engine.Completion` throws. Await it in the host to end the process. Tasks must honor their cancellation token: .NET can't kill one that doesn't, unless it runs in a separate process.

## How much runs at once

Three limits work together, and the lowest one counts:

| Limit | What it covers | Unless you change it |
|---|---|---|
| `engine.Options.MaxConcurrentTasks` | All tasks of the engine together | The number of processors |
| `policy.MaxConcurrent` | All runs of one task type | No limit |
| `parallel` on a `forEach` step | The items of that step, in one run | 1 |

So `"parallel": 20` on a computer with 8 processors runs at most 8 items at a time, and fewer if other work is going. Tasks that mostly wait, such as web requests, can use more: set `MaxConcurrentTasks` higher, and give the task types that keep the processor busy a `MaxConcurrent` of their own.

- A pipeline takes no place itself, only its running tasks do. Neither does a run that waits for its next attempt or for its type's limit.
- Tasks in worker processes count too, so there are never more processes than `MaxConcurrentTasks`.
- A task for an agent takes a place on the server for as long as it waits for an agent and runs there. With many agents, raise `MaxConcurrentTasks` on the server to at least the number of their slots.
- A job never runs twice at the same time. Different jobs do.

## Tasks that might crash or hang

A task type can run in a separate process. If it crashes, runs out of memory or ignores its time limit, only that process is lost, and the engine starts a new one. If the operating system can't end a process, the log says so, and its task isn't tried again while it may still be running.

The worker process is your own application, started a second time. So check for that right after building the services:

```csharp
var services = new ServiceCollection();
services.AddLogging();
services.AddUltimateTaskEngine(engine =>
{
    engine.AddTask<WordCountTask>(policy =>
    {
        policy.Worker = WorkerKind.ChildProcess;
        policy.Timeout = TimeSpan.FromSeconds(30);
        policy.MaxAttempts = 2;
    });
    engine.Options.WorkerProcesses.MemoryLimit = 500_000_000;
});
await using var provider = services.BuildServiceProvider();

if (WorkerProcess.IsCurrent)
{
    await WorkerProcess.RunAsync(provider);
    return;
}

// The application itself starts here.
```

The task's input and output travel as JSON, so use plain data types for them.

A process is used again for the next task. `engine.Options.WorkerProcesses.MaxTasksPerProcess = 100` replaces it after 100 tasks, which keeps slow memory leaks small; 1 gives every task a process of its own. It's off unless set, because starting a process takes time.

## Seeing what happens

With the hosting package, there's a history and a [status API](jobs.md). Without it, you have:

- **The run itself.** `engine.Submit` returns a handle. `handle.Run` has the state, the error, the number of attempts and every change so far with its time and reason. For a pipeline, `handle.Steps["orders"]` has the same for each step.
- **The result.** `handle.Completion` never throws. Its `Error` says what went wrong, and for a pipeline which step it was.
- **The log.** Everything a task logs carries the run's id and task type, and the step if there is one.
- **Every change of every run.** Register an `ITaskRunObserver` as a service to feed your own monitoring:

```csharp
public sealed class SlowRuns(ILogger<SlowRuns> logger) : ITaskRunObserver
{
    public void OnTransition(TaskRun run, TaskRunTransition transition)
    {
        if (transition.To == TaskRunState.TimedOut)
        {
            logger.LogWarning("{TaskType} took too long", run.TaskType);
        }
    }
}

services.AddSingleton<ITaskRunObserver, SlowRuns>();
```

An observer is called on the thread that made the change, so it should return quickly.

[Back to the overview](../README.md)
