# UltimateTaskEngine

A task engine and data-pipeline library for .NET 10. It runs inside your own application, needs no server or account, and isn't tied to any vendor.

| Package | What's in it |
|---|---|
| `UltimateTaskEngine` | The engine: tasks, pipelines, worker processes and agents |
| `UltimateTaskEngine.Hosting` | Jobs: schedules, watched folders, queued runs, run history and a read-only status API |
| `UltimateTaskEngine.Tasks` | Tasks for tables, text, files, databases, web services and sending email |
| `UltimateTaskEngine.Tasks.Mail` | Reads mailboxes over IMAP, and sends email with MailKit |
| `UltimateTaskEngine.Tasks.MongoDb` | MongoDB |
| `UltimateTaskEngine.Tasks.Pdf` | Makes PDF reports |
| `UltimateTaskEngine.Tasks.Sftp` | Files on SFTP servers |

## A task and a run

```csharp
[TaskType("text.word-count")]
public sealed class WordCountTask : ITask<string, int>
{
    public Task<int> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
}

// At startup:
services.AddLogging();
services.AddUltimateTaskEngine(engine => engine.AddTask<WordCountTask>());

// Then, with the TaskEngine service:
engine.Start();
var result = await engine.Submit("text.word-count", "one two three").Completion;
Console.WriteLine(result.GetOutput<int>()); // 3
```

Pipelines, jobs, agents and all ready-made tasks are described in the guide of the source repository. It also says what survives a crash and what can run twice, so read that before you rely on it.
