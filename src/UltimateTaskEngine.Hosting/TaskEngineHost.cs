using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Hosting;

/// <summary>Chooses the jobs, where their history goes, and whether there's a status API.</summary>
public sealed class TaskEngineHostBuilder
{
    private readonly List<JobDefinition> _jobs = [];

    internal TaskEngineHostBuilder(IServiceCollection services) => Services = services;

    /// <summary>The application's services.</summary>
    public IServiceCollection Services { get; }

    internal IReadOnlyList<JobDefinition> Jobs => _jobs;

    internal int? StatusPort { get; private set; }

    internal bool HasHistory { get; private set; }

    /// <summary>Keeps run history and job progress in a SQLite file.</summary>
    /// <param name="path">The file. It's created if it isn't there; its folder must exist.</param>
    /// <param name="keepFor">How long runs are kept. 30 days if not set.</param>
    /// <returns>The same builder.</returns>
    public TaskEngineHostBuilder UseSqliteHistory(string path, TimeSpan? keepFor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return UseHistory(services => new SqliteRunHistory(
            path, keepFor ?? TimeSpan.FromDays(30), services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<SqliteRunHistory>>()));
    }

    /// <summary>Keeps run history somewhere of the application's choosing.</summary>
    /// <param name="create">Makes the history.</param>
    /// <returns>The same builder.</returns>
    public TaskEngineHostBuilder UseHistory(Func<IServiceProvider, IRunHistory> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        if (HasHistory)
        {
            throw new InvalidOperationException("The run history is already chosen.");
        }

        HasHistory = true;
        Services.AddSingleton(create);
        Services.AddSingleton<ITaskRunObserver, HistoryObserver>();
        return this;
    }

    /// <summary>Adds a job whose pipeline is given in C# or read from JSON by the application.</summary>
    /// <param name="name">The job's name.</param>
    /// <param name="pipeline">The pipeline.</param>
    /// <returns>The job, to add its schedule or folder to.</returns>
    public JobDefinition AddJob(string name, PipelineDefinition pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        return Add(name, _ => pipeline);
    }

    /// <summary>Adds a job whose pipeline is in a JSON file. The file is read when the host starts.</summary>
    /// <param name="name">The job's name.</param>
    /// <param name="pipelineFile">The JSON file.</param>
    /// <returns>The job, to add its schedule or folder to.</returns>
    public JobDefinition AddJob(string name, string pipelineFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipelineFile);
        var path = Path.GetFullPath(pipelineFile);
        return Add(name, _ => PipelineJson.Parse(File.ReadAllText(path)));
    }

    /// <summary>
    /// Adds the jobs described in configuration, such as the <c>Jobs</c> section of appsettings.json. Each has a
    /// <c>name</c> and a <c>pipeline</c> file. It can have a <c>schedule</c> (with <c>timeZone</c> and
    /// <c>runMissed</c>), a <c>folder</c> (with <c>pattern</c>, <c>doneFolder</c>, <c>failedFolder</c>), <c>data</c>
    /// (names and single values), <c>onFailure</c> (another job's name, with <c>alsoIfSkipped</c>) a
    /// <c>queueLimit</c> and <c>repeatInterrupted</c>. Unknown settings are errors.
    /// </summary>
    /// <param name="section">The section that lists the jobs.</param>
    /// <param name="baseFolder">What relative paths are relative to. The application's folder if not set.</param>
    /// <returns>The same builder.</returns>
    public TaskEngineHostBuilder AddJobs(IConfiguration section, string? baseFolder = null)
    {
        ArgumentNullException.ThrowIfNull(section);
        var folder = baseFolder ?? AppContext.BaseDirectory;
        string Full(string path) => Path.GetFullPath(path, folder);
        foreach (var child in section.GetChildren())
        {
            var settings = child.Get<JobSettings>(o => o.ErrorOnUnknownConfiguration = true)
                ?? throw new ArgumentException($"Job {child.Path} is empty.");
            var where = settings.Name ?? child.Path;
            if (settings.Name is null || settings.Pipeline is null)
            {
                throw new ArgumentException($"Job {where} needs a name and a pipeline file.");
            }

            var job = AddJob(settings.Name, Full(settings.Pipeline));
            foreach (var value in child.GetSection("data").GetChildren())
            {
                if (value.GetChildren().Any())
                {
                    throw new ArgumentException($"Job {where}: data '{value.Key}' must be a single value. Give lists and objects in code, or as JSON in text.");
                }

                job.WithSetting(value.Key, value.Value);
            }

            if (settings.QueueLimit is { } limit)
            {
                job.WithQueueLimit(limit);
            }

            if (settings.RepeatInterrupted)
            {
                job.RepeatInterrupted();
            }

            if (settings.OnFailure is not null)
            {
                job.OnFailure(settings.OnFailure, settings.AlsoIfSkipped);
            }
            else if (settings.AlsoIfSkipped)
            {
                throw new ArgumentException($"Job {where}: 'alsoIfSkipped' needs 'onFailure'.");
            }

            if (settings.Schedule is not null)
            {
                TimeZoneInfo? zone = null;
                if (settings.TimeZone is not null && !TimeZoneInfo.TryFindSystemTimeZoneById(settings.TimeZone, out zone))
                {
                    throw new ArgumentException($"Job {where}: there's no time zone '{settings.TimeZone}'.");
                }

                job.OnSchedule(settings.Schedule, zone, settings.RunMissed);
            }

            if (settings.Folder is not null)
            {
                job.OnFileArrival(Full(settings.Folder), settings.Pattern ?? "*", o =>
                {
                    o.DoneFolder = settings.DoneFolder is null ? null : Full(settings.DoneFolder);
                    o.FailedFolder = settings.FailedFolder is null ? null : Full(settings.FailedFolder);
                    o.PollInterval = settings.PollInterval ?? o.PollInterval;
                    o.QuietFor = settings.QuietFor ?? o.QuietFor;
                });
            }
        }

        return this;
    }

    /// <summary>
    /// Serves a read-only status API as JSON on this computer only: <c>/status</c>, <c>/agents</c>,
    /// <c>/runs</c> and <c>/runs/{id}</c>. It can't change anything, so it has no login; other computers can't reach it.
    /// </summary>
    /// <param name="port">The port on 127.0.0.1.</param>
    /// <returns>The same builder.</returns>
    public TaskEngineHostBuilder AddStatusApi(int port)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        StatusPort = port;
        return this;
    }

    private JobDefinition Add(string name, Func<IServiceProvider, PipelineDefinition> pipeline)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (_jobs.Any(j => j.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"There's already a job named '{name}'.", nameof(name));
        }

        var job = new JobDefinition(name, pipeline);
        _jobs.Add(job);
        return job;
    }

    private sealed class JobSettings
    {
        public string? Name { get; set; }

        public string? Pipeline { get; set; }

        public string? Schedule { get; set; }

        public string? TimeZone { get; set; }

        public bool RunMissed { get; set; }

        public string? Folder { get; set; }

        public string? Pattern { get; set; }

        public string? DoneFolder { get; set; }

        public string? FailedFolder { get; set; }

        public TimeSpan? PollInterval { get; set; }

        public TimeSpan? QuietFor { get; set; }

        /// <summary>Read from the configuration itself. It's here so that it isn't an unknown setting.</summary>
        public IConfigurationSection? Data { get; set; }

        public int? QueueLimit { get; set; }

        public bool RepeatInterrupted { get; set; }

        public string? OnFailure { get; set; }

        public bool AlsoIfSkipped { get; set; }
    }
}

/// <summary>Adds the task engine host to an application.</summary>
public static class TaskEngineHostServiceCollectionExtensions
{
    /// <summary>
    /// Runs the task engine while the application runs: it starts with it, runs the jobs, and on shutdown lets
    /// running work finish within the host's shutdown time. Register the engine itself with
    /// <c>AddUltimateTaskEngine</c>, and a run history is required.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="configure">Chooses the history, jobs and status API.</param>
    /// <returns>The same services.</returns>
    public static IServiceCollection AddTaskEngineHost(this IServiceCollection services, Action<TaskEngineHostBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(s => s.ServiceType == typeof(TaskEngineHostBuilder)))
        {
            throw new InvalidOperationException("The task engine host is already added.");
        }

        var builder = new TaskEngineHostBuilder(services);
        configure(builder);
        if (!builder.HasHistory)
        {
            throw new InvalidOperationException("Choose where run history goes, such as with UseSqliteHistory.");
        }

        services.AddSingleton(builder);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<TaskEngineHost>();
        services.AddHostedService(s => s.GetRequiredService<TaskEngineHost>());
        return services;
    }
}

/// <summary>
/// Starts the engine and the jobs with the application, and stops them with it. If anything in the setup is
/// wrong, nothing starts. If a task stops the engine, the application stops with exit code 1.
/// </summary>
public sealed partial class TaskEngineHost : IHostedService, IAsyncDisposable
{
    private const string Interrupted = "Interrupted";
    private const string CutOff = "The engine stopped before the run ended.";

    private static readonly TimeSpan StoreLimit = TimeSpan.FromSeconds(10);

    /// <summary>How long waiting runs are kept for a job that isn't there any more.</summary>
    private static readonly TimeSpan KeepWithoutJob = TimeSpan.FromDays(30);

    private readonly TaskEngineHostBuilder _builder;
    private readonly IServiceProvider _services;
    private readonly TaskEngine _engine;
    private readonly IRunHistory _history;
    private readonly TimeProvider _time;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger<TaskEngineHost> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _loops = [];
    private IReadOnlyList<QueuedRun> _withoutJob = [];
    private StatusApi? _statusApi;

    /// <summary>Made by the application's services.</summary>
    /// <param name="builder">The settings.</param>
    /// <param name="services">The application's services.</param>
    /// <param name="engine">The engine.</param>
    /// <param name="history">The run history.</param>
    /// <param name="time">The clock.</param>
    /// <param name="lifetime">Stops the application if the engine fails.</param>
    /// <param name="loggers">Where to log.</param>
    public TaskEngineHost(
        TaskEngineHostBuilder builder,
        IServiceProvider services,
        TaskEngine engine,
        IRunHistory history,
        TimeProvider time,
        IHostApplicationLifetime lifetime,
        ILoggerFactory loggers)
    {
        _builder = builder;
        _services = services;
        _engine = engine;
        _history = history;
        _time = time;
        _lifetime = lifetime;
        _loggers = loggers;
        _logger = loggers.CreateLogger<TaskEngineHost>();
    }

    /// <summary>When the host started, in UTC.</summary>
    public DateTime? StartedAt { get; private set; }

    internal IReadOnlyList<JobRunner> Runners { get; private set; } = [];

    internal TaskEngine Engine => _engine;

    internal IRunHistory History => _history;

    /// <summary>Checks every job, then starts the engine, the jobs and the status API.</summary>
    /// <param name="cancellationToken">Stops starting.</param>
    /// <returns>A task that completes once everything has started.</returns>
    /// <exception cref="InvalidOperationException">Something in the setup is wrong. The message lists every problem.</exception>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Everything is checked before anything starts, so a mistake can't leave half the jobs running.
        var problems = new List<string>();
        var runners = new List<JobRunner>();
        var failureJobs = _builder.Jobs.Select(j => j.FailureJob).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var job in _builder.Jobs)
        {
            try
            {
                if (job.Files is { } files)
                {
                    foreach (var folder in new[] { files.Folder, files.Options.DoneFolder, files.Options.FailedFolder })
                    {
                        if (folder is not null && !Directory.Exists(folder))
                        {
                            throw new DirectoryNotFoundException($"The folder {folder} isn't there.");
                        }
                    }
                }

                if (job.FailureJob is { } other && !_builder.Jobs.Any(j => j.Name.Equals(other, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"There's no job '{other}' to run when it fails.");
                }

                var pipeline = _engine.CreatePipeline(job.Pipeline(_services));
                runners.Add(new JobRunner(
                    job,
                    pipeline,
                    new JobData(job, pipeline, startsByItself: job.Schedule is not null || job.Files is not null || failureJobs.Contains(job.Name)),
                    _engine,
                    _history,
                    _time,
                    _loggers.CreateLogger($"UltimateTaskEngine.Jobs.{job.Name}"),
                    _stopping.Token));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                problems.Add($"Job '{job.Name}': {exception.Message}");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"The task engine didn't start, because its setup is wrong:{Environment.NewLine}- {string.Join($"{Environment.NewLine}- ", problems)}");
        }

        foreach (var run in await _history.OpenAsync(cancellationToken))
        {
            LogInterrupted(run.Name, run.Id, run.Job, run.CreatedAt);
        }

        foreach (var runner in runners.Where(r => r.Job.FailureJob is not null))
        {
            runner.FailureRunner = runners.First(r => r.Job.Name.Equals(runner.Job.FailureJob, StringComparison.OrdinalIgnoreCase));
        }

        await RestoreQueueAsync(runners, cancellationToken);
        Runners = runners;
        _engine.Start();
        StartedAt = _time.GetUtcNow().UtcDateTime;
        _ = WatchEngineAsync();
        runners.ForEach(r => r.StartQueue());
        foreach (var runner in runners)
        {
            var logger = _loggers.CreateLogger($"UltimateTaskEngine.Jobs.{runner.Job.Name}");
            if (runner.Job.Schedule is { } schedule)
            {
                _loops.Add(Loop(new ScheduleLoop(runner, schedule, _history, _time, logger).RunAsync));
            }

            if (runner.Job.Files is { } files)
            {
                _loops.Add(Loop(new FilePoller(runner, files, _history, _time, logger).RunAsync));
            }

            LogJob(runner.Job.Name, runner.Job.Describe());
        }

        if (_builder.StatusPort is { } port)
        {
            _statusApi = new StatusApi(this, port);
            await _statusApi.StartAsync(cancellationToken);
            LogStatusApi(port);
        }
    }

    /// <summary>
    /// Runs a job now, as if its schedule had come, and waits for it. Skipped if it's already running.
    /// </summary>
    /// <param name="job">The job's name.</param>
    /// <param name="cancellationToken">Stops waiting to start; a run that started isn't cancelled.</param>
    /// <returns>How the run ended, or null if it was skipped.</returns>
    /// <exception cref="ArgumentException">There's no such job.</exception>
    public Task<TaskRunResult?> RunNowAsync(string job, CancellationToken cancellationToken = default) =>
        RunNowAsync(job, JobRun.NoData, cancellationToken);

    /// <summary>
    /// Runs a job now, with data for its pipeline, and waits for it. Skipped if it's already running.
    /// </summary>
    /// <param name="job">The job's name.</param>
    /// <param name="data">Values by name, which the pipeline gets as <c>$input.data</c>. They go before the job's own.</param>
    /// <param name="cancellationToken">Stops waiting to start; a run that started isn't cancelled.</param>
    /// <returns>How the run ended, or null if it was skipped.</returns>
    /// <exception cref="ArgumentException">There's no such job, or the data doesn't fit its pipeline.</exception>
    public async Task<TaskRunResult?> RunNowAsync(
        string job, IReadOnlyDictionary<string, object?> data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        var runner = Runner(job);
        return (await runner.RunAsync(new JobStart("manual") { Data = runner.Data.With(data) }, wait: false, cancellationToken))?.Result;
    }

    /// <summary>
    /// Puts a run of a job in line, without waiting for the run. The job's waiting runs go one after another, each as soon as
    /// the job isn't busy. Once this returns, the run is in the history, so it goes even if the application stops or
    /// crashes first. A run that had already started then is marked <c>Interrupted</c>, unless the job says
    /// <see cref="JobDefinition.RepeatInterrupted"/>.
    /// </summary>
    /// <remarks>
    /// The data is kept as JSON, in a form that anyone who can read the history can read. So give no passwords in it.
    /// </remarks>
    /// <param name="job">The job's name.</param>
    /// <param name="data">Values by name, which the pipeline gets as <c>$input.data</c>. They go before the job's own.</param>
    /// <returns>The id the run has in the history and the status API.</returns>
    /// <exception cref="ArgumentException">There's no such job, or the data doesn't fit its pipeline or can't be kept as JSON.</exception>
    /// <exception cref="JobQueueFullException">Too many runs of the job are waiting, see <see cref="JobDefinition.WithQueueLimit"/>.</exception>
    /// <exception cref="InvalidOperationException">The host hasn't started, or is stopping.</exception>
    public async Task<Guid> QueueRunAsync(string job, IReadOnlyDictionary<string, object?>? data = null) =>
        await Runner(job).EnqueueAsync("queue", data ?? JobRun.NoData);

    /// <summary>Stops the triggers, lets running work finish, and stores the history.</summary>
    /// <param name="cancellationToken">Cancelled when the host's shutdown time is up; what's left is then cancelled.</param>
    /// <returns>A task that completes once everything has stopped.</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var runner in Runners)
        {
            runner.Close();
        }

        await _stopping.CancelAsync();
        if (_statusApi is not null)
        {
            await _statusApi.StopAsync(cancellationToken);
        }

        try
        {
            await _engine.StopAsync(cancellationToken);
        }
        catch (TimeoutException exception)
        {
            LogStopTimedOut(exception);
        }

        // This takes a moment, unless a task is stuck or the history can't be written. Neither may keep the application alive.
        try
        {
            await StoreAsync().WaitAsync(StoreLimit, CancellationToken.None);
        }
        catch (TimeoutException exception)
        {
            LogNotStored(exception);
        }

        async Task StoreAsync()
        {
            await Task.WhenAll([.. _loops, .. Runners.Select(r => r.QueueEnded)]);
            await _history.FlushAsync(CancellationToken.None);
        }
    }

    /// <summary>Stops the status API and the history.</summary>
    /// <returns>A task that completes when they have.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_statusApi is not null)
        {
            await _statusApi.DisposeAsync();
        }

        if (_history is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }

        _stopping.Dispose();
    }

    /// <summary>A run that waits for a job that isn't there any more.</summary>
    internal RunRecord? FindWithoutJob(Guid id) =>
        _withoutJob.FirstOrDefault(r => r.Id == id) is { } run ? JobRunner.NotStarted(run, run.Job, "Waiting") : null;

    /// <summary>Puts the runs back in line that were waiting when the application last stopped, and deals with those that were cut off.</summary>
    private async Task RestoreQueueAsync(List<JobRunner> runners, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var kept = new List<QueuedRun>();
        foreach (var run in await _history.GetQueuedAsync(cancellationToken))
        {
            var job = runners.Find(r => r.Job.Name.Equals(run.Job, StringComparison.OrdinalIgnoreCase))?.Job;
            if (!run.IsStarted)
            {
                if (job is null && now.UtcDateTime - run.QueuedAt > KeepWithoutJob)
                {
                    await GiveUpAsync(run, nameof(TaskRunState.Failed), $"There has been no job '{run.Job}' for a long time.");
                }
                else
                {
                    kept.Add(run);
                }

                continue;
            }

            var ended = (await _history.GetRunAsync(run.Id, cancellationToken))?.Run;
            if (ended is not null && ended.State is not (Interrupted or nameof(TaskRunState.Cancelled)))
            {
                // It ended just before the application did.
                await _history.RemoveQueuedAsync(run.Id);
            }
            else if (job is not null && run.Starts < job.MaxStarts)
            {
                var again = run with { Id = Guid.CreateVersion7(now), IsStarted = false };
                Record(run, Interrupted, CutOff);
                await _history.ReplaceQueuedAsync(run.Id, again);
                LogRepeated(run.Job, run.Id, again.Id, run.Starts);
                kept.Add(again);
            }
            else
            {
                await GiveUpAsync(run, Interrupted, CutOff);
            }
        }

        foreach (var runner in runners)
        {
            var mine = kept.Where(r => r.Job.Equals(runner.Job.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count > 0)
            {
                runner.Restore(mine);
                LogRestored(runner.Job.Name, mine.Count);
            }
        }

        _withoutJob = [.. kept.Where(r => !runners.Exists(j => j.Job.Name.Equals(r.Job, StringComparison.OrdinalIgnoreCase)))];
        foreach (var group in _withoutJob.GroupBy(r => r.Job, StringComparer.OrdinalIgnoreCase))
        {
            LogWithoutJob(group.Key, group.Count(), KeepWithoutJob.Days);
        }

        Task GiveUpAsync(QueuedRun run, string state, string error)
        {
            LogGivenUp(run.Job, run.Id, state, error);
            Record(run, state, error);
            return _history.RemoveQueuedAsync(run.Id);
        }

        // Does nothing if the history has the run already, as it does unless it was cut off at its very start.
        void Record(QueuedRun run, string state, string error) => _history.RecordNotStarted(
            JobRunner.NotStarted(run, run.Job, state) with { EndedAt = now.UtcDateTime, Error = error });
    }

    private JobRunner Runner(string job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return StartedAt is null
            ? throw new InvalidOperationException("The task engine host hasn't started yet.")
            : Runners.FirstOrDefault(r => r.Job.Name.Equals(job, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"There's no job '{job}'.", nameof(job));
    }

    private Task Loop(Func<CancellationToken, Task> body) => Task.Run(async () =>
    {
        try
        {
            await body(_stopping.Token);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // A trigger that breaks would silently stop a job, so it stops everything instead.
            LogTriggerFailed(exception);
            Environment.ExitCode = 1;
            _lifetime.StopApplication();
        }
    });

    private async Task WatchEngineAsync()
    {
        try
        {
            await _engine.Completion;
        }
        catch (TaskEngineFatalException exception)
        {
            LogEngineFailed(exception, exception.Run.TaskType);
            Environment.ExitCode = 1;
            _lifetime.StopApplication();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId} of {Name} (job {Job}, created {CreatedAt:u}) was interrupted: the engine stopped before it ended")]
    private partial void LogInterrupted(string name, Guid runId, string? job, DateTime createdAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} has {Count} runs in line from before the restart")]
    private partial void LogRestored(string job, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job}: queued run {RunId} was cut off after start {Starts}, so it runs again as {NewRunId}")]
    private partial void LogRepeated(string job, Guid runId, Guid newRunId, int starts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job}: queued run {RunId} won't go any more and ends as {State}. {Reason}")]
    private partial void LogGivenUp(string job, Guid runId, string state, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "There's no job {Job}, but {Count} runs wait for it. They're kept for {Days} days in case it comes back")]
    private partial void LogWithoutJob(string job, int count, int days);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} is ready: {Triggers}")]
    private partial void LogJob(string job, string triggers);

    [LoggerMessage(Level = LogLevel.Information, Message = "The status API answers on http://127.0.0.1:{Port}/status")]
    private partial void LogStatusApi(int port);

    [LoggerMessage(Level = LogLevel.Error, Message = "Some tasks didn't stop in time and may still be running")]
    private partial void LogStopTimedOut(Exception error);

    [LoggerMessage(Level = LogLevel.Error, Message = "The application stops before everything is in the run history")]
    private partial void LogNotStored(Exception error);

    [LoggerMessage(Level = LogLevel.Critical, Message = "A job's trigger failed, so the application stops")]
    private partial void LogTriggerFailed(Exception error);

    [LoggerMessage(Level = LogLevel.Critical, Message = "A run of {Task} stopped the engine, so the application stops")]
    private partial void LogEngineFailed(Exception error, string task);
}
