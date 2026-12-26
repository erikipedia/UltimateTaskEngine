using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UltimateTaskEngine;

/// <summary>Settings for the processes that execute tasks whose policy is <see cref="WorkerKind.ChildProcess"/>.</summary>
/// <remarks>
/// Processes are started when needed, execute one task at a time, and are reused until the engine stops, or for
/// <see cref="MaxTasksPerProcess"/> tasks. There are never more than <see cref="TaskEngineOptions.MaxConcurrentTasks"/>
/// of them at work, or on an agent, more than its <see cref="AgentOptions.Slots"/>.
/// </remarks>
public sealed class WorkerProcessOptions
{
    private const long SmallestMemoryLimit = 32 * 1024 * 1024;

    /// <summary>
    /// The program to start. Null, the default, starts this application again. A separate program must
    /// register the same task types, with the same policies.
    /// </summary>
    public string? FileName { get; set; }

    /// <summary>Arguments for the program. This application's own arguments aren't passed on.</summary>
    public IList<string> Arguments { get; } = [];

    /// <summary>How long a process gets to start and call <see cref="WorkerProcess.RunAsync"/>. Defaults to 30 seconds.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often to check that a process still answers. Defaults to 10 seconds.</summary>
    /// <remarks>
    /// This finds processes that are frozen as a whole. A task that hangs doesn't stop its process from
    /// answering; use <see cref="TaskPolicy.Timeout"/> for that.
    /// </remarks>
    public TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>After how many checks in a row without a sign of life a process is killed. Defaults to 3.</summary>
    public int MaxMissedHealthChecks { get; set; } = 3;

    /// <summary>
    /// How many bytes of .NET objects each process may hold. Beyond that, its task gets an
    /// <see cref="OutOfMemoryException"/>. Null, the default, means no limit. Memory that .NET doesn't
    /// manage, such as that of native libraries, isn't counted.
    /// </summary>
    public long? MemoryLimit { get; set; }

    /// <summary>
    /// After how many tasks a process is ended and replaced by a new one. 1 gives every task a process of its own, and
    /// a number such as 100 keeps slow memory leaks small. Null, the default, means never. Starting a process takes
    /// time, often longer than a small task.
    /// </summary>
    public int? MaxTasksPerProcess { get; set; }

    /// <summary>
    /// How inputs and outputs are turned into JSON and back. Like the task types, these settings must be the
    /// same in the engine and its workers.
    /// </summary>
    public JsonSerializerOptions Json { get; } = new()
    {
        // Without this, tuples would silently arrive empty.
        IncludeFields = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>Ends a process and what it started. Replaceable so that tests can make it fail.</summary>
    internal Action<Process> EndProcess { get; set; } = process => process.Kill(entireProcessTree: true);

    internal (string FileName, IEnumerable<string> Arguments) GetCommand()
    {
        if (FileName is not null)
        {
            return (FileName, Arguments);
        }

        var program = Environment.ProcessPath
            ?? throw new WorkerLostException($"This application's path is unknown. Set {nameof(FileName)}.");

        // Started as "dotnet app.dll" rather than by its own executable.
        return Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && Environment.GetCommandLineArgs() is [{ Length: > 0 } application, ..]
            && Assembly.GetEntryAssembly() is not null
            ? (program, [application, .. Arguments])
            : (program, Arguments);
    }

    internal void Validate()
    {
        Check(FileName is null || !string.IsNullOrWhiteSpace(FileName), nameof(FileName), "empty");
        Check(IsTime(StartTimeout), nameof(StartTimeout), StartTimeout);
        Check(IsTime(HealthCheckInterval), nameof(HealthCheckInterval), HealthCheckInterval);
        Check(MaxMissedHealthChecks >= 1, nameof(MaxMissedHealthChecks), MaxMissedHealthChecks);
        Check(MemoryLimit is null or >= SmallestMemoryLimit, nameof(MemoryLimit), $"less than {SmallestMemoryLimit} bytes");
        Check(MaxTasksPerProcess is null or >= 1, nameof(MaxTasksPerProcess), MaxTasksPerProcess ?? 0);

        static bool IsTime(TimeSpan time) => time > TimeSpan.Zero && time <= TaskPolicy.LongestTime;

        static void Check(bool valid, string setting, object value)
        {
            if (!valid)
            {
                throw new InvalidOperationException($"The worker process settings are not valid: {setting} can't be {value}.");
            }
        }
    }
}
