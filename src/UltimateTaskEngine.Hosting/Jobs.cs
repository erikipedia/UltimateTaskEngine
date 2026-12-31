using Cronos;

namespace UltimateTaskEngine.Hosting;

/// <summary>
/// What a job's pipeline gets as its input. Steps use its members, such as
/// <c>"from": "$input.lastSuccessAt"</c> to fetch only what changed since the last successful run.
/// </summary>
/// <param name="Job">The job's name.</param>
/// <param name="Trigger">
/// What started the run: <c>schedule</c>, <c>file</c>, <c>manual</c>, <c>queue</c>, or <c>failure</c> when another job failed.
/// </param>
/// <param name="StartedAt">When this run started, in UTC.</param>
/// <param name="LastSuccessAt">
/// When the last successful run of the job with the same <see cref="Data"/> started, in UTC, or null if none has
/// succeeded yet. So a run with other data doesn't change what the next one fetches.
/// </param>
/// <param name="FilePath">For a run started by a file, the file's full path.</param>
public sealed record JobRun(string Job, string Trigger, DateTime StartedAt, DateTime? LastSuccessAt, string? FilePath)
{
    internal static readonly IReadOnlyDictionary<string, object?> NoData =
        new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase).AsReadOnly();

    /// <summary>
    /// The job's own values and those given when it was started, by name, such as <c>"from": "$input.data.region"</c>.
    /// If both have a name, the one given at the start counts. A name that isn't there is an error.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Data { get; init; } = NoData;

    /// <summary>For a job that runs because another one failed, what happened. Otherwise null.</summary>
    public JobFailure? Failure { get; init; }
}

/// <summary>What a job that runs after a failure is told, as <c>$input.failure</c>.</summary>
/// <param name="Job">The job that failed.</param>
/// <param name="Reason">
/// <c>failed</c>; or <c>skipped</c> for a scheduled run that was due while the job was busy, and <c>missed</c> for one
/// that was due while the engine wasn't running.
/// </param>
/// <param name="At">When it failed, or when the skipped or missed run was due, in UTC.</param>
/// <param name="Error">What went wrong.</param>
/// <param name="Step">The step that failed, if one did.</param>
/// <param name="RunId">The run that failed, if it had started.</param>
/// <param name="FilePath">For a run started by a file, the file's full path.</param>
public sealed record JobFailure(
    string Job, string Reason, DateTime At, string Error, string? Step = null, Guid? RunId = null, string? FilePath = null);

/// <summary>A job's line is full, so another run can't wait in it.</summary>
public sealed class JobQueueFullException : InvalidOperationException
{
    internal JobQueueFullException(string job, int limit)
        : base($"Job '{job}' already has {limit} runs waiting, which is its limit.") => Job = job;

    /// <summary>The job.</summary>
    public string Job { get; }
}

/// <summary>A pipeline that runs by itself: on a schedule, when files arrive, or when the application or another job's failure starts it.</summary>
public sealed class JobDefinition
{
    private readonly Dictionary<string, object?> _data = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _settings = new(StringComparer.OrdinalIgnoreCase);

    internal JobDefinition(string name, Func<IServiceProvider, PipelineDefinition> pipeline)
    {
        Name = name;
        Pipeline = pipeline;
    }

    /// <summary>The job's name. It appears in the logs, the history and the status API.</summary>
    public string Name { get; }

    internal Func<IServiceProvider, PipelineDefinition> Pipeline { get; }

    internal JobSchedule? Schedule { get; private set; }

    internal FileTrigger? Files { get; private set; }

    internal IReadOnlyDictionary<string, object?> Data => _data;

    /// <summary>The names in <see cref="Data"/> that came from configuration, so they're text whatever they mean.</summary>
    internal IReadOnlySet<string> Settings => _settings;

    internal int QueueLimit { get; private set; } = 100;

    /// <summary>How often a queued run that keeps being cut off is started in all, or 0 if it isn't run again.</summary>
    internal int MaxStarts { get; private set; }

    internal string? FailureJob { get; private set; }

    internal bool AlsoIfSkipped { get; private set; }

    /// <summary>
    /// Runs the job on a cron schedule, such as <c>0 2 * * *</c> for 2:00 every night or <c>*/15 * * * *</c> for
    /// every 15 minutes. Six parts mean the first is seconds. A run that's due while the previous one is still
    /// going is skipped, and the log says so.
    /// </summary>
    /// <param name="cron">The schedule.</param>
    /// <param name="timeZone">The time zone it's in. The computer's own if not set. Daylight saving time is handled.</param>
    /// <param name="runMissed">
    /// Whether to run once at start if a run was due while the engine wasn't running. Off by default, so a restart
    /// never sends anything unexpected.
    /// </param>
    /// <returns>The same job.</returns>
    /// <exception cref="ArgumentException">The schedule isn't valid.</exception>
    public JobDefinition OnSchedule(string cron, TimeZoneInfo? timeZone = null, bool runMissed = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cron);
        if (Schedule is not null)
        {
            throw new InvalidOperationException($"Job '{Name}' already has a schedule.");
        }

        CronExpression expression;
        try
        {
            expression = CronExpression.Parse(cron, cron.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);
        }
        catch (CronFormatException exception)
        {
            throw new ArgumentException($"Job '{Name}': '{cron}' isn't a cron schedule. {exception.Message}", nameof(cron), exception);
        }

        Schedule = new JobSchedule(cron, expression, timeZone ?? TimeZoneInfo.Local, runMissed);
        return this;
    }

    /// <summary>
    /// Runs the job once for each file that appears in a folder, one at a time, oldest first. A file is only taken
    /// once nothing has changed it for a while and nothing else has it open. Each file is handled once: a file
    /// that's changed afterwards counts as new.
    /// </summary>
    /// <param name="folder">The folder. It must exist when the host starts. Folders inside it aren't searched.</param>
    /// <param name="pattern">Which files, with <c>*</c> and <c>?</c>, such as <c>*.csv</c>.</param>
    /// <param name="configure">Changes where files go afterwards, and how often the folder is checked.</param>
    /// <returns>The same job.</returns>
    public JobDefinition OnFileArrival(string folder, string pattern = "*", Action<FileTriggerOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (Files is not null)
        {
            throw new InvalidOperationException($"Job '{Name}' already watches a folder.");
        }

        var options = new FileTriggerOptions();
        configure?.Invoke(options);
        if (options.PollInterval <= TimeSpan.Zero || options.QuietFor < TimeSpan.Zero)
        {
            throw new ArgumentException($"Job '{Name}': the poll interval must be positive, and the quiet time can't be negative.");
        }

        Files = new FileTrigger(Path.GetFullPath(folder), pattern, options);
        return this;
    }

    /// <summary>
    /// Gives the job a value of its own, which its pipeline gets on every run as <c>$input.data.</c> and the name. Two
    /// jobs can then share a pipeline, one for each region for example. Data given when the job is started goes
    /// before it.
    /// </summary>
    /// <param name="name">The name. Capital and small letters don't matter.</param>
    /// <param name="value">The value. Don't change it afterwards: every run shares it.</param>
    /// <returns>The same job.</returns>
    public JobDefinition WithData(string name, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _data.TryAdd(name, value) ? this : throw new ArgumentException($"Job '{Name}' already has a value named '{name}'.", nameof(name));
    }

    /// <summary>How many runs of the job may wait in line, see <see cref="TaskEngineHost.QueueRunAsync"/>. 100 if not set.</summary>
    /// <param name="limit">The number, 1 or more.</param>
    /// <returns>The same job.</returns>
    public JobDefinition WithQueueLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        QueueLimit = limit;
        return this;
    }

    /// <summary>
    /// Runs a queued run again, from its first step, if the application stopped or crashed while it was going. Only for
    /// a pipeline that's safe to repeat: what the first run did, such as sending an email, happens again. Without this,
    /// such a run is marked <c>Interrupted</c>. Runs that were still waiting are always kept.
    /// </summary>
    /// <remarks>
    /// It becomes a new run with a new id; the old one's error in the history says which. Runs started by a schedule or
    /// by <see cref="TaskEngineHost.RunNowAsync(string, CancellationToken)"/> aren't run again. Files always are.
    /// </remarks>
    /// <param name="maxStarts">
    /// How often a run is started in all when the application keeps crashing during it, 2 or more. After that it's marked
    /// <c>Interrupted</c>, in case it's the run that causes the crash. Being cut off by a normal stop doesn't count.
    /// </param>
    /// <returns>The same job.</returns>
    public JobDefinition RepeatInterrupted(int maxStarts = 3)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxStarts, 2);
        MaxStarts = maxStarts;
        return this;
    }

    /// <summary>
    /// Runs another job each time this one fails, for example one that sends an email. Its pipeline is told what
    /// happened as <c>$input.failure</c>, a <see cref="JobFailure"/>. If that run fails too, it's only logged.
    /// </summary>
    /// <param name="job">The other job's name.</param>
    /// <param name="alsoIfSkipped">
    /// Whether to run it too when a scheduled run was skipped because this job was busy, or missed because the engine
    /// wasn't running. A missed run that's made up doesn't count.
    /// </param>
    /// <returns>The same job.</returns>
    public JobDefinition OnFailure(string job, bool alsoIfSkipped = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(job);
        if (FailureJob is not null)
        {
            throw new InvalidOperationException($"Job '{Name}' already has a job to run when it fails.");
        }

        if (job.Equals(Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Job '{Name}' can't be the one that runs when it fails.", nameof(job));
        }

        (FailureJob, AlsoIfSkipped) = (job, alsoIfSkipped);
        return this;
    }

    internal void WithSetting(string name, string? text)
    {
        WithData(name, text);
        _settings.Add(name);
    }

    internal string Describe() => Schedule is null && Files is null
        ? "runs only when the application or another job's failure starts it"
        : string.Join(", ", new[]
        {
            Schedule is { } s ? $"schedule '{s.Cron}' ({s.TimeZone.Id})" : null,
            Files is { } f ? $"files '{f.Pattern}' in {f.Folder}" : null,
        }.Where(t => t is not null));
}

/// <summary>Where files go once a job has dealt with them, and how often the folder is checked.</summary>
public sealed class FileTriggerOptions
{
    /// <summary>A folder to move each file to once its run has succeeded. Left in place if not set.</summary>
    public string? DoneFolder { get; set; }

    /// <summary>A folder to move each file to if its run fails. Left in place if not set, and not tried again until it changes.</summary>
    public string? FailedFolder { get; set; }

    /// <summary>How often the folder is checked. 5 seconds if not set.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a file must stay unchanged before it's taken. 2 seconds if not set.</summary>
    public TimeSpan QuietFor { get; set; } = TimeSpan.FromSeconds(2);
}

internal sealed record JobSchedule(string Cron, CronExpression Expression, TimeZoneInfo TimeZone, bool RunMissed);

internal sealed record FileTrigger(string Folder, string Pattern, FileTriggerOptions Options);
