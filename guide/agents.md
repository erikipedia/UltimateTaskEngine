# Agents on other computers

> **Experimental.** Agents are tested, but they're the newest and least used part. Try them with your own work before you rely on them.

The engine can hand runs to **agents**: other programs, usually on other computers, that have the same task types installed and connect to the engine. A busy machine's work goes to an idle one, step by step. The engine never sends code; an agent runs only the task types it has.

On the engine (the server), say which task types run on agents, and which agents may connect:

```csharp
builder.Services.AddUltimateTaskEngine(engine =>
{
    engine.AddTableTasks().AddPdfTasks();
    engine.ConfigureTask("pdf.create", policy =>
    {
        policy.Worker = WorkerKind.Agent;
        policy.MaxAttempts = 3;        // a lost agent's run is tried again on another
    });
    engine.Options.AgentServer = new AgentServerOptions
    {
        Port = 7300,
        Certificate = X509CertificateLoader.LoadPkcs12FromFile("server.pfx", password),
    }
    .AddAgent("reports-1", "sha256:…")
    .AddAgent("reports-2", "sha256:…");
});
```

On each agent, register the same task types and say where the server is:

```csharp
builder.Services.AddUltimateTaskEngine(engine => engine.AddTableTasks().AddPdfTasks());
builder.Services.AddTaskAgentService(agent =>
{
    agent.Server = "engine.example.local";
    agent.ServerFingerprint = "3F:A0:…";   // the server certificate's SHA-256 fingerprint
    agent.AgentId = "reports-1";
    agent.Key = builder.Configuration["Agent:Key"]!;
    agent.Slots = 4;
});
```

`AgentKeys.New()` makes an agent's key and the hash the server keeps; `AgentCertificates.CreateSelfSigned(name)` makes a server certificate and `AgentCertificates.Fingerprint(certificate)` gives its fingerprint.

- **Security.** Connections use TLS. An agent connects only to the server whose certificate has the fingerprint it was given, so a self-signed certificate is fine and nobody can pose as the server. Each agent has its own key; the server keeps only its hash, and removing an agent's line locks it out. A wrong id or key is refused after a pause, and the answer doesn't say which was wrong. An agent that's refused stops (with exit code 1 as a service) instead of retrying forever.
- **Who gets what.** A run waits until an agent that has its task type, with the same input and output types, has a free slot. `policy.AgentTags` limits a type to agents with those tags (such as `can-reach-db`). The time limit includes the wait.
- **Choosing among agents.** Each agent reports its computer when it connects (processors, memory, operating system, and a speed score from a quarter-second test), and how busy it is with every heartbeat (CPU in use, free memory, tasks running). The server also learns how long each task type takes on each agent. In order, it prefers: an agent that hasn't tried the run yet, for retries; one with at least 256 MB of memory free; and the one expected to finish soonest, from its own past runs, other agents' past runs scaled by speed, or speed alone before any runs, all made longer by how busy its CPU is. Agents within 20% (or half a second) of the best count as equal and take turns, most free slots first. So a slow computer still gets work, but only when faster ones are busy. Learned times are kept in memory until the server restarts. The server's debug log says why each run went where it did.
- **On the agent.** Each agent logs when a task starts and how it ended, with how long it took, so its own console shows what it's doing.
- **Tasks that might crash or hang.** Tasks run in the agent's own process, unless the agent's registration says `policy.Worker = WorkerKind.ChildProcess` for the type. Then a crash ends only that run, as `WorkerLost`, and a stuck task is killed and its slot is free again. The server needn't know: there the type still says `WorkerKind.Agent`. The agent's application must check `WorkerProcess.IsCurrent` as [described here](reliability.md#tasks-that-might-crash-or-hang), and `MaxTasksPerProcess` works there too.
- **Lost agents.** The server checks each agent every 5 seconds; one that's silent for 15 seconds, or whose connection closes, is lost. Its runs end as `WorkerLost`, which the policy can retry on another agent. Every assignment has a lease id, so a result that arrives late from a lost agent is ignored. Agents reconnect by themselves, and notice a silent server too.
- **Cancelling** a run asks its agent to cancel the task. If the agent doesn't confirm within the grace period, the run ends anyway, isn't retried (it may still be going), and the agent's slot stays taken until it confirms.
- **Draining.** `agent.DrainAsync()` takes no more work and waits for what's running; stopping the service does the same within the host's shutdown time. Runs an agent cancels because it's stopping count as lost, so they're retried elsewhere.
- **Data** travels through the server, up to 256 MB per input or output, as JSON. Use the policy's `Worker = WorkerKind.Agent` only for tasks whose input and output survive that.
- **One server.** If it restarts, the runs it was running are marked `Interrupted` (with the hosting package) and aren't run again by themselves. The agents reconnect when it's back.
- `engine.Agents` lists the connected agents; with the hosting package, so does `GET /agents`.
- **Examples.** `samples/UltimateTaskEngine.Samples.Service` turns agents on with its `TaskEngine:Agents` settings and has two commands: `new-agent-key <id>` prints a key for an agent and the hash for the server, and `fingerprint` prints what agents need. `samples/UltimateTaskEngine.Samples.Agent` is an agent that runs as a console program or a Windows service; its key can come from the environment variable `Agent__Key` instead of its settings file. Task types listed under its `WorkerProcesses:TaskTypes` setting run in separate processes.

[Back to the overview](../README.md)
