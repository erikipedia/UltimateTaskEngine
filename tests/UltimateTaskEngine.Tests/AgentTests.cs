using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UltimateTaskEngine.TestWorker;

namespace UltimateTaskEngine.Tests;

/// <summary>An engine that hands runs to agents over TLS, with real agents on this computer.</summary>
public sealed class AgentTests : IAsyncLifetime
{
    private static readonly X509Certificate2 Certificate = AgentCertificates.CreateSelfSigned("localhost");
    private static readonly string Fingerprint = AgentCertificates.Fingerprint(Certificate);

    private static readonly string[] ProcessTasks = ["child.who-am-i", "child.exit", "child.polite", "child.blocker"];

    private readonly List<IAsyncDisposable> _owned = [];
    private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // Agents first, so they don't keep reconnecting while the engine stops.
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_run_goes_to_an_agent_and_its_output_comes_back()
    {
        var server = Server();
        var agent = Agent(server, "a");
        await AgentsAsync(server, 1);

        var result = await server.RunAsync("agent.who", "hi");

        Assert.Equal("hi from a", result.GetOutput<string>());

        // The agent's own log says what it's doing, without asking the server.
        var runId = server.Log.Entries.Select(e => e.Message).First(m => m.Contains("(agent.who) goes to agent a", StringComparison.Ordinal)).Split(' ')[1];
        Assert.Contains(agent.Log.Entries, e => e.Level == LogLevel.Information
            && e.Message == $"Started agent.who for run {runId} (step none, attempt 1).");
        Assert.Contains(agent.Log.Entries, e => e.Level == LogLevel.Information
            && e.Message.StartsWith($"agent.who for run {runId} ended as Succeeded after ", StringComparison.Ordinal));
        var info = Assert.Single(server.Engine.Agents);
        Assert.Equal("a", info.AgentId);
        Assert.Equal(Environment.MachineName, info.Machine);
        Assert.Equal(["agent.fail", "agent.hold", "agent.picky", "agent.who", "agent.work", "toy.started-at"], info.TaskTypes);
    }

    [Fact]
    public async Task An_agent_knows_when_the_whole_run_started()
    {
        var server = Server();
        Agent(server, "a");
        await AgentsAsync(server, 1);

        var handle = server.Submit(new PipelineBuilder("start")
            .Step("wait", "agent.who", StepInput.Value("x"))
            .Step("at", "toy.started-at", StepInput.Value(1), "wait")
            .Returns("at"));

        Assert.Equal(handle.Run.CreatedAt, (await handle.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<DateTimeOffset>());
    }

    [Fact]
    public async Task The_idle_agent_gets_work_while_the_other_is_busy()
    {
        var server = Server();
        var agents = new[] { Agent(server, "a"), Agent(server, "b") };
        await AgentsAsync(server, 2);

        var hold = server.Engine.Submit("agent.hold", None.Value);
        var busy = agents[await StartedAsync(agents)];
        var idle = agents.Single(a => a != busy);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal($"{i} from {idle.Name}", (await server.RunAsync("agent.who", $"{i}")).GetOutput<string>());
        }

        busy.Gate.Open.SetResult();
        Assert.Equal(busy.Name, (await hold.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<string>());
    }

    [Fact]
    public async Task Agents_with_the_same_free_slots_take_turns()
    {
        var server = Server();
        Agent(server, "a");
        Agent(server, "b");
        await AgentsAsync(server, 2);

        var outputs = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            outputs.Add((await server.RunAsync("agent.who", "x")).GetOutput<string>());
        }

        Assert.Equal(2, outputs.Count(o => o == "x from a"));
        Assert.Equal(2, outputs.Count(o => o == "x from b"));
    }

    [Fact]
    public async Task A_retry_goes_to_an_agent_that_hasnt_tried_the_run()
    {
        // The failing agent has more free slots, so only knowing who tried keeps the retry away from it.
        var server = Server();
        Agent(server, "bad", slots: 2);
        await AgentsAsync(server, 1);
        Agent(server, "good");
        await AgentsAsync(server, 2);

        var result = await server.RunAsync("agent.picky", None.Value);

        Assert.Equal("good", result.GetOutput<string>());
        Assert.Contains(server.Log.Entries, e => e.Message.Contains("goes to agent bad", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Agents_report_their_computer_and_how_busy_it_is()
    {
        var server = Server(heartbeat: TimeSpan.FromSeconds(1));
        Agent(server, "a", machine: new FakeMachine(speed: 123, cpuBusy: 0.25, freeMemory: 2L << 30));
        await AgentsAsync(server, 1);
        await EngineFixture.UntilAsync(() => server.Engine.Agents.Single().Load is not null);

        var info = server.Engine.Agents.Single();

        Assert.Equal(new AgentCapabilities(4, 16L << 30, "Test OS", "X64", 123), info.Capabilities);
        Assert.Equal(0.25, info.Load!.CpuBusy);
        Assert.Equal(2L << 30, info.Load.FreeMemoryBytes);
        Assert.Equal(0, info.Load.Running);
    }

    [Theory]
    [InlineData("0::/", "max", "300", 1000)]
    [InlineData("0::/", "500", "300", 250)]
    [InlineData("0::/", "5000", "300", 1000)]
    [InlineData("0::/", "100", "300", 0)]
    [InlineData("0::/system/agent", "max", "300", 120)]
    [InlineData("0::/system/agent", "150", "100", 100)]
    [InlineData("4:memory:/old", "500", "300", 250)]
    [InlineData("0::/", "500", "unreadable", 1000)]
    public void Free_memory_is_no_more_than_a_container_or_service_may_use(string membership, string max, string current, long expected)
    {
        var root = Directory.CreateTempSubdirectory("ute-cgroup-").FullName;
        try
        {
            var own = Directory.CreateDirectory(Path.Combine(root, "system", "agent")).FullName;
            var isInside = membership.EndsWith("agent", StringComparison.Ordinal);
            Write(isInside ? own : root, max, current);
            if (isInside)
            {
                // The group around it has 120 left.
                Write(Path.Combine(root, "system"), "200", "130");
            }

            var file = Path.Combine(root, "membership");
            File.WriteAllText(file, $"{membership}\n");

            Assert.Equal(expected, MachineProbe.LimitToControlGroup(1000, root, file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        static void Write(string folder, string max, string current)
        {
            File.WriteAllText(Path.Combine(folder, "memory.max"), $"{max}\n");
            File.WriteAllText(Path.Combine(folder, "memory.current"), $"{current}\n");
            File.WriteAllText(Path.Combine(folder, "memory.stat"), "anon 10\ninactive_file 50\nactive_file 7\n");
        }
    }

    [Fact]
    public void The_real_probe_measures_this_computer()
    {
        var probe = new MachineProbe();

        var capabilities = probe.Capabilities();
        probe.Load();
        Thread.Sleep(100);
        var (busy, free) = probe.Load();

        Assert.Equal(Environment.ProcessorCount, capabilities.Processors);
        Assert.True(capabilities.MemoryBytes > 0);
        Assert.True(capabilities.SpeedScore > 0);
        Assert.Same(capabilities, probe.Capabilities());
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            Assert.InRange(busy!.Value, 0, 1);
            Assert.InRange(free!.Value, 1, capabilities.MemoryBytes);
        }
    }

    [Fact]
    public async Task With_no_run_times_yet_the_faster_agent_gets_the_run()
    {
        var server = Server();
        Agent(server, "slow", machine: new FakeMachine(speed: 10));
        Agent(server, "fast", machine: new FakeMachine(speed: 100));
        await AgentsAsync(server, 2);

        Assert.Equal("fast", (await server.RunAsync("agent.work", None.Value)).GetOutput<string>());
        Assert.Contains(server.Log.Entries, e => e.Message.Contains("goes to agent fast", StringComparison.Ordinal)
            && e.Message.EndsWith("no timings for agent.work yet; speed 100.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_agent_with_busy_processors_loses_to_an_idle_one()
    {
        var server = Server(heartbeat: TimeSpan.FromSeconds(1));
        // More free slots would win it the run if how busy it is didn't count.
        Agent(server, "busy", slots: 2, machine: new FakeMachine(cpuBusy: 0.9));
        Agent(server, "idle", machine: new FakeMachine(cpuBusy: 0.05));
        await AgentsAsync(server, 2);
        await EngineFixture.UntilAsync(() => server.Engine.Agents.All(a => a.Load is not null));

        Assert.Equal("idle", (await server.RunAsync("agent.work", None.Value)).GetOutput<string>());
    }

    [Fact]
    public async Task An_agent_short_of_memory_loses_even_to_a_slower_one()
    {
        var server = Server(heartbeat: TimeSpan.FromSeconds(1));
        Agent(server, "cramped", machine: new FakeMachine(speed: 100, freeMemory: 100L << 20));
        Agent(server, "roomy", machine: new FakeMachine(speed: 10));
        await AgentsAsync(server, 2);
        await EngineFixture.UntilAsync(() => server.Engine.Agents.All(a => a.Load is not null));

        Assert.Equal("roomy", (await server.RunAsync("agent.work", None.Value)).GetOutput<string>());
    }

    [Fact]
    public async Task Learned_run_times_win_over_speed_scores()
    {
        var server = Server();

        // Far apart, because times within half a second count as equal and a busy computer can stall for longer than that.
        Agent(server, "sluggish", machine: new FakeMachine(speed: 100), workTakes: TimeSpan.FromSeconds(4));
        Agent(server, "quick", machine: new FakeMachine(speed: 10), workTakes: TimeSpan.FromMilliseconds(20));
        await AgentsAsync(server, 2);

        // Two at once, so each agent runs one and the server learns both times.
        var both = await Task.WhenAll(
            server.Engine.Submit("agent.work", None.Value).Completion,
            server.Engine.Submit("agent.work", None.Value).Completion).WaitAsync(EngineFixture.Limit);
        Assert.Equal(["quick", "sluggish"], both.Select(r => r.GetOutput<string>()).Order());

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("quick", (await server.RunAsync("agent.work", None.Value)).GetOutput<string>());
        }

        var learned = server.Engine.Agents.Single(a => a.AgentId == "sluggish").TypicalDurations["agent.work"];
        Assert.InRange(learned, TimeSpan.FromSeconds(3.9), TimeSpan.FromSeconds(10));
        Assert.Contains(server.Log.Entries, e => e.Message.Contains("goes to agent quick", StringComparison.Ordinal)
            && e.Message.Contains("expected to take", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_welcome_comes_before_any_work()
    {
        var server = Server();
        var run = server.Engine.Submit("agent.who", "hi");

        await using var agent = await RawAgentAsync(server, "a");

        Assert.IsType<AgentWelcome>(await agent.ReadAsync().WaitAsync(EngineFixture.Limit));
        Assert.Equal(run.Run.Id, Assert.IsType<RunTask>(await agent.ReadAsync().WaitAsync(EngineFixture.Limit)).Run.RunId);
    }

    [Fact]
    public async Task A_time_limit_counts_while_the_input_is_being_sent()
    {
        // Silence is allowed for much longer than the test takes.
        var server = Server(
            engine =>
            {
                engine.Options.CancellationGracePeriod = TimeSpan.FromMilliseconds(200);
                engine.ConfigureTask("agent.who", policy => (policy.Timeout, policy.MaxAttempts) = (TimeSpan.FromSeconds(1), 1));
            },
            heartbeat: TimeSpan.FromMinutes(1));

        // It never reads what comes after the welcome.
        await using var agent = await RawAgentAsync(server, "a");
        Assert.IsType<AgentWelcome>(await agent.ReadAsync().WaitAsync(EngineFixture.Limit));

        var result = await server.RunAsync("agent.who", new string('x', 50_000_000));

        Assert.Equal(TaskRunState.TimedOut, result.State);
        Assert.Equal(1, Assert.Single(server.Engine.Agents).Running);
    }

    /// <summary>Connects and says hello like an agent, and leaves the rest to the test.</summary>
    private async Task<MessageConnection> RawAgentAsync(EngineFixture server, string id)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Engine.AgentServerPort!.Value);
        var ssl = new System.Net.Security.SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("localhost");
        var connection = new MessageConnection(ssl);
        await connection.SendAsync(new AgentHello(
            AgentHello.CurrentVersion, id, _keys[id], "raw", 1, [], [new TaskSignature("agent.who", typeof(string).ToString(), typeof(string).ToString(), false)]));
        return connection;
    }

    [Fact]
    public async Task A_run_waits_until_an_agent_connects()
    {
        var server = Server();
        var run = server.Engine.Submit("agent.who", "early");
        await Task.Delay(300);
        Assert.False(run.Completion.IsCompleted);
        Assert.Contains(server.Log.Entries, e => e.Message.Contains("no connected agent can run it", StringComparison.Ordinal));

        Agent(server, "late");

        Assert.Equal("early from late", (await run.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<string>());
    }

    [Fact]
    public async Task A_run_whose_agent_is_cut_off_is_retried_on_another()
    {
        var server = Server();
        using var relay = new Relay(server.Engine.AgentServerPort!.Value);
        var doomed = Agent(server, "doomed", port: relay.Port);
        await AgentsAsync(server, 1);
        var hold = server.Engine.Submit("agent.hold", None.Value);
        Assert.True(await doomed.Gate.Started.WaitAsync(EngineFixture.Limit));
        var spare = Agent(server, "spare");
        spare.Gate.Open.SetResult();
        await AgentsAsync(server, 2);

        relay.Cut();

        var result = await hold.Completion.WaitAsync(EngineFixture.Limit);
        Assert.Equal("spare", result.GetOutput<string>());
        Assert.Equal(2, hold.Run.Attempts);
        AssertFirstAttemptLost(server);
        Assert.Contains(server.Log.Entries, e => e.Message.Contains("Agent doomed disconnected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_agent_that_goes_silent_is_counted_as_lost()
    {
        var server = Server(heartbeat: TimeSpan.FromMilliseconds(200));
        using var relay = new Relay(server.Engine.AgentServerPort!.Value);
        var silent = Agent(server, "silent", port: relay.Port);
        await AgentsAsync(server, 1);
        var hold = server.Engine.Submit("agent.hold", None.Value);
        Assert.True(await silent.Gate.Started.WaitAsync(EngineFixture.Limit));
        var spare = Agent(server, "spare");
        spare.Gate.Open.SetResult();
        await AgentsAsync(server, 2);

        // The connection stays open, but nothing gets through, as when a computer loses power.
        relay.Freeze();

        Assert.Equal("spare", (await hold.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<string>());
        Assert.Contains(server.Log.Entries, e => e.Message.Contains("It sent nothing for", StringComparison.Ordinal));
        AssertFirstAttemptLost(server);

        // The agent notices too, and gives up on its task.
        await EngineFixture.UntilAsync(() => silent.Agent.Running == 0);
    }

    [Fact]
    public async Task An_agent_that_shuts_down_hands_its_run_back()
    {
        var server = Server();
        var leaving = Agent(server, "leaving");
        await AgentsAsync(server, 1);
        var hold = server.Engine.Submit("agent.hold", None.Value);
        Assert.True(await leaving.Gate.Started.WaitAsync(EngineFixture.Limit));
        var staying = Agent(server, "staying");
        staying.Gate.Open.SetResult();
        await AgentsAsync(server, 2);

        await leaving.StopAsync();

        Assert.Equal("staying", (await hold.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<string>());
        AssertFirstAttemptLost(server);
    }

    [Fact]
    public async Task A_draining_agent_finishes_its_work_but_gets_no_more()
    {
        var server = Server();
        var draining = Agent(server, "draining");
        await AgentsAsync(server, 1);
        var hold = server.Engine.Submit("agent.hold", None.Value);
        Assert.True(await draining.Gate.Started.WaitAsync(EngineFixture.Limit));

        var drained = draining.Agent.DrainAsync();
        await EngineFixture.UntilAsync(() => server.Engine.Agents.Single().Draining);
        var waiting = server.Engine.Submit("agent.who", "later");
        draining.Gate.Open.SetResult();
        await drained.WaitAsync(EngineFixture.Limit);

        Assert.Equal("draining", (await hold.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<string>());
        Assert.False(waiting.Completion.IsCompleted);

        // A drained agent that stops is a normal shutdown, not a warning.
        await draining.StopAsync();
        await EngineFixture.UntilAsync(() => server.Log.Entries.Any(e => e.Level == LogLevel.Information
            && e.Message.StartsWith("Agent draining at ", StringComparison.Ordinal) && e.Message.EndsWith("drained and left.", StringComparison.Ordinal)));
        Assert.DoesNotContain(server.Log.Entries, e => e.Message.StartsWith("Agent draining disconnected", StringComparison.Ordinal));
        Agent(server, "fresh");
        Assert.Equal("later from fresh", (await waiting.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<string>());
    }

    [Fact]
    public async Task A_task_that_fails_on_an_agent_fails_the_run_with_its_error()
    {
        var server = Server();
        var agent = Agent(server, "a");
        await AgentsAsync(server, 1);

        var result = await server.RunAsync("agent.fail", "The disk is full.");

        Assert.Equal(TaskRunState.Failed, result.State);
        Assert.Contains(agent.Log.Entries, e => e.Level == LogLevel.Warning
            && e.Message.Contains("ended as Failed after", StringComparison.Ordinal) && e.Message.EndsWith(": The disk is full.", StringComparison.Ordinal));
        var error = Assert.IsType<RemoteTaskException>(result.Error);
        Assert.Equal("The disk is full.", error.Message);
        Assert.Equal(typeof(IOException).FullName, error.OriginalType);
    }

    [Fact]
    public async Task Cancelling_a_run_cancels_it_on_the_agent()
    {
        var server = Server();
        var agent = Agent(server, "a");
        await AgentsAsync(server, 1);
        var hold = server.Engine.Submit("agent.hold", None.Value);
        Assert.True(await agent.Gate.Started.WaitAsync(EngineFixture.Limit));

        hold.Cancel();

        Assert.Equal(TaskRunState.Cancelled, (await hold.Completion.WaitAsync(EngineFixture.Limit)).State);
        await EngineFixture.UntilAsync(() => agent.Agent.Running == 0 && server.Engine.Agents.Single().Running == 0);
    }

    [Fact]
    public async Task Only_agents_with_the_tags_a_type_needs_get_it()
    {
        var server = Server(engine => engine.ConfigureTask("agent.who", policy => policy.AgentTags.Add("db")));
        Agent(server, "plain");
        Agent(server, "near-db", tags: ["DB"]);
        await AgentsAsync(server, 2);

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal($"{i} from near-db", (await server.RunAsync("agent.who", $"{i}")).GetOutput<string>());
        }
    }

    [Fact]
    public async Task An_agent_task_type_with_other_input_or_output_types_isnt_used()
    {
        var server = Server(engine => engine.ConfigureTask("agent.who", policy => policy.Timeout = TimeSpan.FromMilliseconds(500)));
        Agent(server, "other", tasks: engine => engine.AddTask<OtherWhoTask>());
        await AgentsAsync(server, 1);

        var result = await server.RunAsync("agent.who", "x");

        Assert.Empty(server.Engine.Agents.Single().TaskTypes);
        Assert.Equal(TaskRunState.TimedOut, result.State);
    }

    [Fact]
    public async Task An_agent_with_a_wrong_key_is_rejected_and_stops()
    {
        var server = Server();
        var (key, _) = AgentKeys.New();
        var agent = Agent(server, "a", key: key);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => agent.Running.WaitAsync(EngineFixture.Limit));

        Assert.Contains("isn't accepted", error.Message, StringComparison.Ordinal);
        Assert.Empty(server.Engine.Agents);
        Assert.Contains(server.Log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("wasn't accepted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unknown_agent_is_rejected_the_same_way()
    {
        var server = Server();
        var (key, _) = AgentKeys.New();
        var agent = Agent(server, "stranger", key: key, register: false);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => agent.Running.WaitAsync(EngineFixture.Limit));

        Assert.Contains("The agent id or key isn't accepted.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_agent_doesnt_connect_to_a_server_with_another_certificate()
    {
        var server = Server();
        using var other = AgentCertificates.CreateSelfSigned("localhost");
        var agent = Agent(server, "a", fingerprint: AgentCertificates.Fingerprint(other));

        await EngineFixture.UntilAsync(() => agent.Log.Entries.Any(e => e.Message.Contains("isn't the one this agent expects", StringComparison.Ordinal)));

        Assert.False(agent.Agent.IsConnected);
        Assert.Empty(server.Engine.Agents);
    }

    [Fact]
    public async Task An_agent_reconnects_after_the_connection_is_lost()
    {
        var server = Server();
        using var relay = new Relay(server.Engine.AgentServerPort!.Value);
        Agent(server, "a", port: relay.Port);
        await AgentsAsync(server, 1);

        relay.Cut();
        await EngineFixture.UntilAsync(() => server.Engine.Agents.Count == 0);
        await AgentsAsync(server, 1);

        Assert.Equal("again from a", (await server.RunAsync("agent.who", "again")).GetOutput<string>());
    }

    [Fact]
    public void An_engine_without_an_agent_server_refuses_task_types_that_run_on_agents()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new EngineFixture(engine => engine.AddTask<WhoTask>(policy => policy.Worker = WorkerKind.Agent)));

        Assert.Contains("'agent.who' runs on agents", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Keys_and_fingerprints_are_checked()
    {
        var (key, hash) = AgentKeys.New();
        Assert.Equal(hash, AgentKeys.Hash(key));
        Assert.DoesNotContain(key, hash, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new AgentServerOptions().AddAgent("a", key));
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", Fingerprint);

        var options = new AgentServerOptions { Certificate = Certificate };
        Assert.Throws<InvalidOperationException>(() => new EngineFixture(engine =>
        {
            engine.AddTask<WhoTask>(policy => policy.Worker = WorkerKind.Agent);
            engine.Options.AgentServer = options;
        }));
    }

    [Fact]
    public void Each_task_type_gets_its_own_list_of_tags()
    {
        var policy = new TaskPolicy();
        var copy = policy.Copy();
        copy.AgentTags.Add("db");

        Assert.Empty(policy.AgentTags);
    }

    [Fact]
    public async Task A_task_in_its_own_process_on_an_agent_can_crash_alone()
    {
        var server = Server(ProcessTasksOnAgents);
        var agent = Agent(server, "a", slots: 2, tasks: InProcesses);
        await AgentsAsync(server, 1);
        var other = server.Engine.Submit("child.polite", None.Value);
        await EngineFixture.UntilAsync(() => other.Run.State == TaskRunState.Running || other.Completion.IsCompleted);
        Assert.Equal(TaskRunState.Running, other.Run.State);

        var lost = await server.RunAsync("child.exit", 99);
        var first = (await server.RunAsync("child.who-am-i", None.Value)).GetOutput<Identity>();

        Assert.Equal(TaskRunState.WorkerLost, lost.State);
        var error = Assert.IsType<WorkerLostException>(lost.Error);
        Assert.StartsWith("On agent 'a': The worker process ended unexpectedly with exit code 3.", error.Message);
        Assert.Contains("Last words.", error.Message);
        Assert.NotEqual(Environment.ProcessId, first.ProcessId);

        // The agent and its other task never noticed, and the slot is free again.
        Assert.Equal(TaskRunState.Running, other.Run.State);
        Assert.Equal(1, Assert.Single(server.Engine.Agents).Running);
        other.Cancel();
        Assert.Equal(TaskRunState.Cancelled, (await other.Completion.WaitAsync(EngineFixture.Limit)).State);
        Assert.DoesNotContain(agent.Log.Entries, e => e.Message.StartsWith("Disconnected", StringComparison.Ordinal));

        await agent.StopAsync();
        Assert.False(ChildProcessTests.IsRunning(first.ProcessId));
    }

    [Fact]
    public async Task A_crash_on_an_agent_is_retried()
    {
        var server = Server(engine =>
        {
            ProcessTasksOnAgents(engine);
            engine.ConfigureTask("child.exit", policy => (policy.MaxAttempts, policy.RetryDelay) = (2, TimeSpan.Zero));
        });
        Agent(server, "a", tasks: InProcesses);
        await AgentsAsync(server, 1);

        var handle = server.Engine.Submit("child.exit", 2);

        Assert.True((await handle.Completion.WaitAsync(EngineFixture.Limit)).Succeeded);
        Assert.Equal(2, handle.Run.Attempts);
    }

    [Fact]
    public async Task A_stuck_task_in_its_own_process_is_killed_and_frees_the_agents_slot()
    {
        var server = Server(engine =>
        {
            ProcessTasksOnAgents(engine);
            engine.Options.CancellationGracePeriod = TimeSpan.FromMilliseconds(200);
            engine.ConfigureTask("child.blocker", policy => (policy.Timeout, policy.MaxAttempts, policy.RetryDelay) = (TimeSpan.FromSeconds(3), 2, TimeSpan.Zero));
        });

        // The agent's own grace period is longer. The server's counts, or it would give up before the kill.
        var agent = Agent(server, "a", tasks: InProcesses);
        await AgentsAsync(server, 1);

        var handle = server.Engine.Submit("child.blocker", None.Value);

        Assert.Equal(TaskRunState.TimedOut, (await handle.Completion.WaitAsync(EngineFixture.Limit)).State);
        Assert.Equal(2, handle.Run.History.Count(h => h.To == TaskRunState.Running));
        Assert.Equal(2, agent.Log.Entries.Count(e => e.Message.StartsWith("Killing worker process", StringComparison.Ordinal)));
        Assert.DoesNotContain(server.Log.Entries, e => e.Message.Contains("didn't confirm within", StringComparison.Ordinal));
        Assert.True((await server.RunAsync("child.who-am-i", None.Value)).Succeeded);
    }

    [Fact]
    public async Task An_agents_processes_are_replaced_too()
    {
        var server = Server(ProcessTasksOnAgents);
        Agent(server, "a", tasks: engine =>
        {
            InProcesses(engine);
            engine.Options.WorkerProcesses.MaxTasksPerProcess = 1;
        });
        await AgentsAsync(server, 1);

        var first = (await server.RunAsync("child.who-am-i", None.Value)).GetOutput<Identity>();
        var second = (await server.RunAsync("child.who-am-i", None.Value)).GetOutput<Identity>();

        Assert.NotEqual(first.ProcessId, second.ProcessId);
        await EngineFixture.UntilAsync(() => !ChildProcessTests.IsRunning(first.ProcessId) && !ChildProcessTests.IsRunning(second.ProcessId));
    }

    private static void ProcessTasksOnAgents(TaskEngineBuilder engine)
    {
        engine.AddTask<WhoAmITask>().AddTask<ExitTask>().AddTask<PoliteTask>().AddTask<ChildBlockerTask>();
        foreach (var name in ProcessTasks)
        {
            engine.ConfigureTask(name, policy => policy.Worker = WorkerKind.Agent);
        }
    }

    private static void InProcesses(TaskEngineBuilder engine)
    {
        engine.AddTask<WhoAmITask>().AddTask<ExitTask>().AddTask<PoliteTask>().AddTask<ChildBlockerTask>();
        engine.Options.WorkerProcesses.FileName = ChildProcessTests.TestWorkerPath;
        foreach (var name in ProcessTasks)
        {
            engine.ConfigureTask(name, policy => policy.Worker = WorkerKind.ChildProcess);
        }
    }

    /// <summary>The retry happened because the agent was lost, not because the task seemed to fail.</summary>
    private static void AssertFirstAttemptLost(EngineFixture server) =>
        Assert.Contains(server.Log.Entries, e => e.Message.Contains("-> WaitingForRetry. Attempt 1 of 2 ended as WorkerLost.", StringComparison.Ordinal));

    private static void OnAgents(TaskPolicy policy)
    {
        policy.Worker = WorkerKind.Agent;
        policy.MaxAttempts = 2;
        policy.RetryDelay = TimeSpan.Zero;
    }

    private static async Task AgentsAsync(EngineFixture server, int count) =>
        await EngineFixture.UntilAsync(() => server.Engine.Agents.Count == count);

    private static async Task<int> StartedAsync(IReadOnlyList<TestAgent> agents)
    {
        var started = agents.Select(a => a.Gate.Started.WaitAsync(EngineFixture.Limit)).ToList();
        var first = await Task.WhenAny(started);
        Assert.True(await first);
        return started.IndexOf(first);
    }

    /// <param name="configure">What else the engine needs.</param>
    /// <param name="heartbeat">
    /// An agent gives up on the server after 3 of these without a sign of life, and the server on an agent after 5. A busy
    /// computer can stall for a second, for example while a process starts, so only tests about silence make it short.
    /// </param>
    private EngineFixture Server(Action<TaskEngineBuilder>? configure = null, TimeSpan? heartbeat = null)
    {
        var interval = heartbeat ?? TimeSpan.FromSeconds(2);
        var options = new AgentServerOptions
        {
            Address = IPAddress.Loopback,
            Port = 0,
            Certificate = Certificate,
            HeartbeatInterval = interval,
            LostAfter = interval * 5,
        };
        foreach (var id in new[] { "a", "b", "doomed", "spare", "silent", "leaving", "staying", "draining", "fresh", "late", "plain", "near-db", "other", "bad", "good", "fast", "slow", "busy", "idle", "cramped", "roomy", "sluggish", "quick" })
        {
            var (key, hash) = AgentKeys.New();
            _keys[id] = key;
            options.AddAgent(id, hash);
        }

        var server = new EngineFixture(engine =>
        {
            engine.Options.AgentServer = options;

            // The default is the number of processors, which can be too few for several agents at once.
            engine.Options.MaxConcurrentTasks = 4;
            engine.Options.CancellationGracePeriod = TimeSpan.FromSeconds(5);
            engine.ConfigureTask("toy.started-at", OnAgents);
            engine.AddTask<WhoTask>(OnAgents).AddTask<HoldTask>(OnAgents).AddTask<PickyAgentTask>(OnAgents).AddTask<WorkTask>(OnAgents).AddTask<FailTask>(policy =>
            {
                OnAgents(policy);
                policy.MaxAttempts = 1;
            });
            configure?.Invoke(engine);
        });
        _owned.Add(server);
        server.Engine.Start();
        return server;
    }

    private TestAgent Agent(
        EngineFixture server,
        string id,
        int? port = null,
        string? key = null,
        string? fingerprint = null,
        string[]? tags = null,
        Action<TaskEngineBuilder>? tasks = null,
        bool register = true,
        int slots = 1,
        FakeMachine? machine = null,
        TimeSpan? workTakes = null)
    {
        var agent = new TestAgent(id, options =>
        {
            options.Server = "127.0.0.1";
            options.Port = port ?? server.Engine.AgentServerPort!.Value;
            options.ServerFingerprint = fingerprint ?? Fingerprint;
            options.AgentId = id;
            options.Key = key ?? (register ? _keys[id] : "unknown");
            options.Slots = slots;
            options.MaxReconnectDelay = TimeSpan.FromMilliseconds(200);
            foreach (var tag in tags ?? [])
            {
                options.Tags.Add(tag);
            }
        }, tasks, machine ?? new FakeMachine(), workTakes ?? TimeSpan.Zero);
        _owned.Add(agent);
        return agent;
    }
}

/// <summary>An agent in this process, with its own services and log.</summary>
internal sealed class TestAgent : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly CancellationTokenSource _stop = new();

    public TestAgent(string name, Action<AgentOptions> configure, Action<TaskEngineBuilder>? tasks, FakeMachine machine, TimeSpan workTakes)
    {
        Name = name;
        var services = new ServiceCollection();
        services.AddSingleton<IMachineProbe>(machine);
        services.AddSingleton(new WorkTime(workTakes));
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Log));
        services.AddSingleton(new AgentName(name));
        services.AddSingleton(Gate);
        services.AddUltimateTaskEngine(engine =>
        {
            if (tasks is null)
            {
                engine.AddTask<WhoTask>().AddTask<HoldTask>().AddTask<PickyAgentTask>().AddTask<WorkTask>().AddTask<FailTask>().AddTask<StartedAtTask>();
            }
            else
            {
                tasks(engine);
            }
        });
        services.AddTaskEngineAgent(configure);
        _provider = services.BuildServiceProvider(validateScopes: true);
        Agent = _provider.GetRequiredService<TaskAgent>();
        Running = Task.Run(() => Agent.RunAsync(_stop.Token));
    }

    public string Name { get; }

    public TaskAgent Agent { get; }

    public Task Running { get; }

    public Gate Gate { get; } = new();

    public LogCollector Log { get; } = new();

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await Running.WaitAsync(EngineFixture.Limit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask DisposeAsync()
    {
        Gate.Open.TrySetResult();
        await StopAsync();
        await _provider.DisposeAsync();
        _stop.Dispose();
    }
}

/// <summary>Passes bytes between agents and the server, until a test cuts or freezes it.</summary>
internal sealed class Relay : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _clients = [];
    private readonly int _target;
    private volatile bool _frozen;

    public Relay(int target)
    {
        _target = target;
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Closes every connection at once, as when a process is killed. New ones still work.</summary>
    public void Cut()
    {
        lock (_clients)
        {
            foreach (var client in _clients)
            {
                try
                {
                    // Null if it has closed by itself in the meantime.
                    if (client.Client is { } socket)
                    {
                        socket.LingerState = new LingerOption(true, 0);
                    }
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                    // It closed just now.
                }

                client.Dispose();
            }

            _clients.Clear();
        }
    }

    /// <summary>Keeps every connection open but passes nothing more through.</summary>
    public void Freeze() => _frozen = true;

    public void Dispose()
    {
        _listener.Stop();
        Cut();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient inbound;
            try
            {
                inbound = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                return;
            }

            var outbound = new TcpClient();
            try
            {
                await outbound.ConnectAsync(IPAddress.Loopback, _target);
            }
            catch (SocketException)
            {
                inbound.Dispose();
                outbound.Dispose();
                continue;
            }

            lock (_clients)
            {
                _clients.Add(inbound);
                _clients.Add(outbound);
            }

            _ = PumpAsync(inbound, outbound);
            _ = PumpAsync(outbound, inbound);
        }
    }

    private async Task PumpAsync(TcpClient from, TcpClient to)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (await from.GetStream().ReadAsync(buffer) is var read and > 0)
            {
                while (_frozen)
                {
                    await Task.Delay(20);
                }

                await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Cut, or the other side closed.
        }

        from.Dispose();
        to.Dispose();
    }
}

public sealed record AgentName(string Value);

[TaskType("agent.who")]
public sealed class WhoTask(AgentName name) : ITask<string, string>
{
    public Task<string> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult($"{input} from {name.Value}");
}

/// <summary>Same name, but another input type, so it isn't the same task type.</summary>
[TaskType("agent.who")]
public sealed class OtherWhoTask : ITask<int, string>
{
    public Task<string> ExecuteAsync(int input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

[TaskType("agent.hold")]
public sealed class HoldTask(AgentName name, Gate gate) : ITask<None, string>
{
    public async Task<string> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        gate.Started.Release();
        await gate.Open.Task.WaitAsync(cancellationToken);
        return name.Value;
    }
}

/// <summary>A made-up computer for a test agent.</summary>
internal sealed class FakeMachine(double speed = 100, double? cpuBusy = 0, long? freeMemory = 8L << 30) : IMachineProbe
{
    public AgentCapabilities Capabilities() => new(4, 16L << 30, "Test OS", "X64", speed);

    public (double? CpuBusy, long? FreeMemoryBytes) Load() => (cpuBusy, freeMemory);
}

public sealed record WorkTime(TimeSpan Value);

/// <summary>Takes as long as its agent is set to take, whatever its speed score says.</summary>
[TaskType("agent.work")]
public sealed class WorkTask(AgentName name, WorkTime time) : ITask<None, string>
{
    public async Task<string> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(time.Value, cancellationToken);
        return name.Value;
    }
}

/// <summary>Fails on the agent named "bad", as if that machine lacked something.</summary>
[TaskType("agent.picky")]
public sealed class PickyAgentTask(AgentName name) : ITask<None, string>
{
    public Task<string> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) =>
        name.Value == "bad" ? throw new IOException("This machine can't do it.") : Task.FromResult(name.Value);
}

[TaskType("agent.fail")]
public sealed class FailTask : ITask<string, None>
{
    public Task<None> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        throw new IOException(input);
}
