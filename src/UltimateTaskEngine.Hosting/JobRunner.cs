using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Hosting;

/// <summary>What starts a run of a job, and what it brings along.</summary>
internal sealed record JobStart(string Trigger)
{
    /// <summary>The trigger of a run that tells about another job's failure. Its own failure is only logged.</summary>
    public const string Failed = "failure";

    /// <summary>The run's data, complete and checked. Null means only the job's own.</summary>
    public IReadOnlyDictionary<string, object?>? Data { get; init; }

    public string? FilePath { get; init; }

    public JobFailure? Failure { get; init; }

    /// <summary>For a run that waits in line, how the history keeps it, with the id it was promised.</summary>
    public QueuedRun? Queued { get; init; }

    /// <summary>Completes once <see cref="Queued"/> is stored, and fails if it can't be.</summary>
    public Task Stored { get; init; } = Task.CompletedTask;
}

/// <summary>What a run in line needs besides its job, as it's written in the history.</summary>
internal sealed record QueuedDetails(Dictionary<string, QueuedValue> Data, JobFailure? Failure);

/// <summary>
/// A value as JSON. A simple one has its type with it, so that a date stays a date for a step that takes anything.
/// </summary>
internal sealed record QueuedValue(
    JsonElement Value, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Type = null);

/// <summary>A job's own values, and the check that a run's data fits its pipeline.</summary>
internal sealed class JobData
{
    private const string Member = nameof(JobRun.Data);

    // By name, because a type's full name in a file could make the application load anything.
    private static readonly Dictionary<string, Type> SimpleTypes = new[]
    {
        typeof(string), typeof(bool), typeof(int), typeof(long), typeof(decimal), typeof(double), typeof(DateTime),
        typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan), typeof(Guid),
    }.ToDictionary(t => t.Name);

    private readonly JobDefinition _job;
    private readonly Pipeline _pipeline;

    /// <param name="job">The job.</param>
    /// <param name="pipeline">Its pipeline.</param>
    /// <param name="startsByItself">Whether it can start without anyone giving it data, so its own has to be enough.</param>
    /// <exception cref="ArgumentException">The job's own values don't fit.</exception>
    public JobData(JobDefinition job, Pipeline pipeline, bool startsByItself)
    {
        _job = job;
        _pipeline = pipeline;
        CheckNames(job.Data.Keys);
        var own = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in job.Data)
        {
            try
            {
                own[name] = value is string text && job.Settings.Contains(name) ? pipeline.ReadInputText(text, Member, name) : value;
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"Data '{name}': {exception.Message}", exception);
            }
        }

        Own = own.AsReadOnly();
        CheckValues(Own, startsByItself ? _ => true : own.ContainsKey);
    }

    public IReadOnlyDictionary<string, object?> Own { get; }

    /// <summary>The job's own values, and those given for one run, which go first.</summary>
    /// <exception cref="ArgumentException">They don't fit the pipeline.</exception>
    public IReadOnlyDictionary<string, object?> With(IReadOnlyDictionary<string, object?> given)
    {
        CheckNames(given.Keys);
        var all = new Dictionary<string, object?>(Own, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in given)
        {
            all[name] = value;
        }

        CheckValues(all, _ => true);
        return all.AsReadOnly();
    }

    /// <summary>Writes what a run in line has to keep: the values it was given, not the job's own.</summary>
    /// <exception cref="ArgumentException">A value can't be written as JSON.</exception>
    public static string Write(IReadOnlyDictionary<string, object?> given, JobFailure? failure)
    {
        var values = new Dictionary<string, QueuedValue>();
        foreach (var (name, value) in given)
        {
            try
            {
                values[name] = value is not null && SimpleTypes.ContainsValue(value.GetType())
                    ? new QueuedValue(JsonSerializer.SerializeToElement(value), value.GetType().Name)
                    : new QueuedValue(JsonSerializer.SerializeToElement(value));
            }
            catch (Exception exception) when (exception is NotSupportedException or JsonException or ArgumentException or InvalidOperationException)
            {
                throw NotKept(name, exception);
            }
        }

        return JsonSerializer.Serialize(new QueuedDetails(values, failure));
    }

    /// <summary>Reads that again, and adds the job's own values.</summary>
    /// <exception cref="ArgumentException">The values don't fit the pipeline.</exception>
    public (IReadOnlyDictionary<string, object?> Data, JobFailure? Failure) Read(string details)
    {
        QueuedDetails read;
        try
        {
            read = JsonSerializer.Deserialize<QueuedDetails>(details) ?? throw new JsonException("It's empty.");
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"What the history keeps about the waiting run can't be read. {exception.Message}", nameof(details), exception);
        }

        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in read.Data)
        {
            try
            {
                values[name] = value switch
                {
                    { Value.ValueKind: JsonValueKind.Null } => null,
                    { Type: { } type } => value.Value.Deserialize(SimpleTypes[type]),
                    _ => _pipeline.ReadInputJson(value.Value, Member, name),
                };
            }
            catch (Exception exception) when (exception is ArgumentException or JsonException or KeyNotFoundException)
            {
                throw NotKept(name, exception);
            }
        }

        return (With(values), read.Failure);
    }

    /// <summary>
    /// A text that's the same for runs with the same data, to keep the last success of each apart. Null if the
    /// pipeline doesn't use the last success, or if the data can't be compared; then the pipeline gets none.
    /// </summary>
    public string? Key(IReadOnlyDictionary<string, object?> data)
    {
        if (!_pipeline.UsesInputMember(nameof(JobRun.LastSuccessAt)))
        {
            return null;
        }

        try
        {
            var values = data.Select(d => KeyValuePair.Create(d.Key.ToUpperInvariant(), d.Value)).OrderBy(d => d.Key, StringComparer.Ordinal);
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(values))));
        }
        catch (Exception exception) when (exception is NotSupportedException or JsonException)
        {
            return null;
        }
    }

    private static ArgumentException NotKept(string name, Exception exception) => new(
        $"Data '{name}' can't be kept while the run waits, because it can't be written as JSON and read again. {exception.Message}", exception);

    private void CheckNames(IEnumerable<string> names)
    {
        // Otherwise a mistake in a name would quietly leave the job's own value in place.
        if (names.FirstOrDefault(name => !_pipeline.UsesInputMember(Member, name)) is { } unused)
        {
            throw new ArgumentException($"Data '{unused}' isn't used: no step of pipeline '{_pipeline.Name}' has '$input.data.{unused}'.");
        }
    }

    private void CheckValues(IReadOnlyDictionary<string, object?> data, Func<string, bool> isChecked) => _pipeline.CheckInput(
        new JobRun(_job.Name, "check", default, null, null) { Data = data },
        members => members[0].Equals(Member, StringComparison.OrdinalIgnoreCase) && members.Count > 1 && isChecked(members[1]));
}

/// <summary>Runs one job: one run at a time, with what it needs to know about earlier runs.</summary>
internal sealed partial class JobRunner(
    JobDefinition job,
    Pipeline pipeline,
    JobData data,
    TaskEngine engine,
    IRunHistory history,
    TimeProvider time,
    ILogger logger,
    CancellationToken stopping)
{
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly Lock _gate = new();
    private readonly Queue<JobStart> _waiting = new();
    private bool _emptying;
    private bool _closed;

    public JobDefinition Job => job;

    public JobData Data => data;

    /// <summary>Runs the job that's told when this one fails, if there is one.</summary>
    public JobRunner? FailureRunner { get; set; }

    /// <summary>Completes when no waiting run is being started or going.</summary>
    public Task QueueEnded { get; private set; } = Task.CompletedTask;

    public int WaitingCount
    {
        get
        {
            lock (_gate)
            {
                return _waiting.Count;
            }
        }
    }

    public bool IsRunning => _oneAtATime.CurrentCount == 0;

    public DateTime? NextRunAt { get; set; }

    /// <summary>Runs the job and waits for it, unless a run is already going and <paramref name="wait"/> is off.</summary>
    /// <returns>The run and how it ended, or null if it was skipped.</returns>
    public async Task<(Guid RunId, TaskRunResult Result)?> RunAsync(JobStart start, bool wait, CancellationToken cancellationToken)
    {
        if (!await _oneAtATime.WaitAsync(wait ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, cancellationToken))
        {
            LogSkipped(job.Name, start.Trigger);
            return null;
        }

        try
        {
            return await RunOneAsync(start, null, cancellationToken);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>Puts a run in line, and returns the id it will have once a crash can't lose it any more.</summary>
    /// <exception cref="ArgumentException">The data doesn't fit, or can't be kept.</exception>
    /// <exception cref="InvalidOperationException">The line is full, or the application is stopping.</exception>
    public async Task<Guid> EnqueueAsync(string trigger, IReadOnlyDictionary<string, object?> given, JobFailure? failure = null)
    {
        // Read back at once, so that the run gets the same whether or not there's a restart before it.
        var details = JobData.Write(given, failure);
        var (values, _) = data.Read(details);
        var now = time.GetUtcNow();
        var run = new QueuedRun(Guid.CreateVersion7(now), job.Name, trigger, now.UtcDateTime, details);
        Task stored;
        lock (_gate)
        {
            if (_closed)
            {
                throw new InvalidOperationException("The task engine host is stopping and takes no new runs.");
            }

            if (_waiting.Count >= job.QueueLimit)
            {
                throw new JobQueueFullException(job.Name, job.QueueLimit);
            }

            // Here, so that the order in the history is the same.
            stored = history.AddQueuedAsync(run);
            _waiting.Enqueue(new JobStart(trigger) { Data = values, Failure = failure, Queued = run, Stored = stored });
            StartEmptying();
        }

        await stored;
        return run.Id;
    }

    /// <summary>Puts runs back in line that the history kept. They start with <see cref="StartQueue"/>.</summary>
    public void Restore(IEnumerable<QueuedRun> runs)
    {
        lock (_gate)
        {
            foreach (var run in runs)
            {
                // Its data is read when it starts, so that a run that no longer fits fails like any other.
                _waiting.Enqueue(new JobStart(run.Trigger) { Queued = run });
            }
        }
    }

    public void StartQueue()
    {
        lock (_gate)
        {
            StartEmptying();
        }
    }

    /// <summary>Takes no more runs in line. What's waiting stays in the history once the host's stopping token is cancelled.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
        }
    }

    /// <summary>A run that's still in line, as the history would show it.</summary>
    public RunRecord? FindWaiting(Guid id)
    {
        lock (_gate)
        {
            return _waiting.FirstOrDefault(w => w.Queued!.Id == id) is { } start ? NotStarted(start.Queued!, "Waiting") : null;
        }
    }

    /// <summary>Tells the failure job about a scheduled run that didn't happen, if it wants to know.</summary>
    public Task ReportNotRunAsync(string reason, DateTime dueAt, string error) =>
        job.AlsoIfSkipped ? ReportAsync(new JobFailure(job.Name, reason, dueAt, error)) : Task.CompletedTask;

    /// <summary>A run that hasn't started, as the history would show it.</summary>
    public static RunRecord NotStarted(QueuedRun run, string pipeline, string state) =>
        new(run.Id, null, null, pipeline, run.Job, run.Trigger, state, run.QueuedAt, null, null, 0, null);

    private RunRecord NotStarted(QueuedRun run, string state) => NotStarted(run, pipeline.Name, state);

    /// <summary>The caller holds the gate.</summary>
    private void StartEmptying()
    {
        if (!_emptying && _waiting.Count > 0)
        {
            _emptying = true;
            QueueEnded = Task.Run(EmptyQueueAsync);
        }
    }

    /// <summary>Starts the waiting runs, one after another, until none is left.</summary>
    private async Task EmptyQueueAsync()
    {
        while (true)
        {
            JobStart? next;
            lock (_gate)
            {
                if (IsStopping && _waiting.Count > 0)
                {
                    LogKept(job.Name, _waiting.Count, string.Join(", ", _waiting.Select(w => w.Queued!.Id)));
                    _waiting.Clear();
                }

                if (!_waiting.TryPeek(out next))
                {
                    _emptying = false;
                    return;
                }
            }

            var run = next.Queued!;
            try
            {
                await next.Stored;
            }
            catch (Exception)
            {
                // Whoever queued it is told. It has no id that anyone knows, so it never was in line.
                Leave();
                continue;
            }

            try
            {
                await _oneAtATime.WaitAsync(stopping);
            }
            catch (OperationCanceledException)
            {
                continue;
            }

            // It stays in line until the engine has it, so that it can always be found.
            try
            {
                var (_, result) = await RunOneAsync(next, Leave, stopping);
                await EndQueuedAsync(run, isRepeated: IsRepeated(next, result));
            }
            catch (OperationCanceledException) when (IsStopping)
            {
                // Not started, so it stays in line with the others.
                await KeepAsync(() => history.ReplaceQueuedAsync(run.Id, run), run.Id);
                continue;
            }
            catch (Exception exception)
            {
                // The runs behind it may still work. Whoever has this one's id can still find out what became of it.
                LogNotStarted(exception, job.Name, run.Id);
                history.RecordNotStarted(NotStarted(run, nameof(TaskRunState.Failed)) with
                {
                    EndedAt = time.GetUtcNow().UtcDateTime,
                    Error = SqliteRunHistory.Describe(exception),
                });
                await EndQueuedAsync(run, isRepeated: false);
            }
            finally
            {
                _oneAtATime.Release();
            }

            Leave();

            void Leave()
            {
                lock (_gate)
                {
                    if (_waiting.TryPeek(out var first) && ReferenceEquals(first, next))
                    {
                        _waiting.Dequeue();
                    }
                }
            }
        }
    }

    /// <summary>Whether no run can start any more, because the application is stopping or a task stopped the engine.</summary>
    private bool IsStopping => stopping.IsCancellationRequested || engine.IsStopping;

    /// <summary>Whether a run was cut off and goes again after the next start. Only the engine cancels a job's run, when it stops.</summary>
    private bool IsRepeated(JobStart start, TaskRunResult result) =>
        start.Queued is not null && job.MaxStarts > 0 && result.State == TaskRunState.Cancelled;

    /// <summary>Takes a run that ended out of the history's line, or puts one that was cut off back in as a new run.</summary>
    private async Task EndQueuedAsync(QueuedRun run, bool isRepeated)
    {
        if (isRepeated)
        {
            // The run it was has ended, so its id can't be used again. This start isn't counted, because nothing crashed.
            var again = run with { Id = Guid.CreateVersion7(time.GetUtcNow()) };
            await KeepAsync(() => history.ReplaceQueuedAsync(run.Id, again), run.Id);
            LogRepeated(job.Name, run.Id, again.Id);
        }
        else
        {
            await KeepAsync(() => history.RemoveQueuedAsync(run.Id), run.Id);
        }
    }

    /// <summary>Changes the history's line. If that fails, the runs behind this one still go.</summary>
    private async Task KeepAsync(Func<Task> change, Guid runId)
    {
        try
        {
            await change();
        }
        catch (Exception exception)
        {
            LogNotKept(exception, job.Name, runId);
        }
    }

    /// <summary>Makes one run and waits for it. The caller holds the job.</summary>
    private async Task<(Guid RunId, TaskRunResult Result)> RunOneAsync(
        JobStart start, Action? onSubmitted, CancellationToken cancellationToken)
    {
        var startedAt = time.GetUtcNow().UtcDateTime;
        string? key;
        PipelineRunHandle handle;
        try
        {
            if (start is { Queued: { } kept, Data: null })
            {
                // It waited since before the application started.
                var (read, failure) = data.Read(kept.Details);
                start = start with { Data = read, Failure = failure };
            }

            var values = start.Data ?? data.Own;
            key = data.Key(values);
            var lastSuccessAt = key is null ? null : await history.GetLastSuccessAsync(job.Name, key, cancellationToken);
            var input = new JobRun(job.Name, start.Trigger, startedAt, lastSuccessAt, start.FilePath)
            {
                Data = values,
                Failure = start.Failure,
            };
            cancellationToken.ThrowIfCancellationRequested();
            await history.RecordJobRunAsync(job.Name, startedAt, succeeded: false, dataKey: null);
            if (start.Queued is { } queued)
            {
                // Before the start, so that a crash from here on can't make it run twice unasked.
                await history.ReplaceQueuedAsync(queued.Id, queued with { IsStarted = true, Starts = queued.Starts + 1 });
            }

            handle = engine.Submit(pipeline, pipeline.UsesInput ? input : null, start.Queued?.Id);
        }
        catch (InvalidOperationException exception) when (cancellationToken.IsCancellationRequested || engine.IsStopping)
        {
            // The engine began to stop a moment ago.
            throw new OperationCanceledException(exception.Message, exception, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ReportFailureAsync(start, null, exception);
            throw;
        }

        history.RecordJob(handle.Run.Id, job.Name, start.Trigger);
        onSubmitted?.Invoke();
        LogStarted(job.Name, start.Trigger, handle.Run.Id, start.FilePath);

        // Not cancelled with the trigger: once started, a run ends the engine's way, including when it stops.
        var result = await handle.Completion;
        if (result.Succeeded)
        {
            await history.RecordJobRunAsync(job.Name, startedAt, succeeded: true, key);
            LogSucceeded(job.Name, handle.Run.Id, time.GetUtcNow().UtcDateTime - startedAt);
        }
        else
        {
            LogFailed(result.Error, job.Name, handle.Run.Id, result.State);
            if (!IsRepeated(start, result))
            {
                await ReportFailureAsync(start, handle.Run.Id, result.Error ?? new InvalidOperationException($"The run ended as {result.State}."));
            }
        }

        return (handle.Run.Id, result);
    }

    private async Task ReportFailureAsync(JobStart start, Guid? runId, Exception error)
    {
        // Two jobs that tell each other about failures would otherwise never stop.
        if (start.Trigger != JobStart.Failed)
        {
            await ReportAsync(new JobFailure(
                job.Name,
                "failed",
                time.GetUtcNow().UtcDateTime,
                SqliteRunHistory.Describe(error),
                (error as PipelineStepException)?.StepId,
                runId,
                start.FilePath));
        }
    }

    private async Task ReportAsync(JobFailure failure)
    {
        if (FailureRunner is null)
        {
            return;
        }

        try
        {
            await FailureRunner.EnqueueAsync(JobStart.Failed, JobRun.NoData, failure);
        }
        catch (Exception exception)
        {
            LogNotTold(exception, job.Name, FailureRunner.Job.Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job}: {Count} waiting runs stay in line and go after the next start: {RunIds}")]
    private partial void LogKept(string job, int count, string runIds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} run {RunId} was cut off, because the application is stopping. It runs again as {NewRunId} after the next start")]
    private partial void LogRepeated(string job, Guid runId, Guid newRunId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {Job}: the history couldn't store what became of queued run {RunId}, so after a restart it may count as interrupted")]
    private partial void LogNotKept(Exception error, string job, Guid runId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {Job} couldn't start its waiting run {RunId}")]
    private partial void LogNotStarted(Exception error, string job, Guid runId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {Job} has something to tell job {FailureJob}, but that job can't take it now")]
    private partial void LogNotTold(Exception error, string job, string failureJob);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} wasn't started by its {Trigger}, because its last run is still going")]
    private partial void LogSkipped(string job, string trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} started by its {Trigger} as run {RunId} {File}")]
    private partial void LogStarted(string job, string trigger, Guid runId, string? file);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} run {RunId} succeeded in {Duration}")]
    private partial void LogSucceeded(string job, Guid runId, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {Job} run {RunId} ended as {State}")]
    private partial void LogFailed(Exception? error, string job, Guid runId, TaskRunState state);
}

/// <summary>Starts a job on its schedule.</summary>
internal sealed partial class ScheduleLoop(JobRunner runner, JobSchedule schedule, IRunHistory history, TimeProvider time, ILogger logger)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (await FirstMissedAsync(cancellationToken) is { } missed)
        {
            if (schedule.RunMissed)
            {
                LogCatchingUp(runner.Job.Name);

                // Runs that were kept in line may have the job, and then it waits for its turn.
                await runner.RunAsync(new JobStart("schedule"), wait: true, cancellationToken);
            }
            else
            {
                LogMissed(runner.Job.Name, missed);
                await runner.ReportNotRunAsync("missed", missed, $"The run due at {missed:yyyy-MM-dd HH:mm:ss} UTC was missed, because the engine wasn't running.");
            }
        }

        var now = time.GetUtcNow().UtcDateTime;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (schedule.Expression.GetNextOccurrence(now, schedule.TimeZone) is not { } next)
            {
                LogNoMoreRuns(runner.Job.Name);
                return;
            }

            runner.NextRunAt = next;

            // A timer can end a little early, so wait until the time has really come.
            while (time.GetUtcNow().UtcDateTime < next)
            {
                await Task.Delay(next - time.GetUtcNow().UtcDateTime, time, cancellationToken);
            }

            // Waits for the run, so runs that fall due meanwhile are skipped rather than piling up.
            var isSkipped = await runner.RunAsync(new JobStart("schedule"), wait: false, cancellationToken) is null;
            now = time.GetUtcNow().UtcDateTime;
            if (now < next)
            {
                // The clock was set back. Without this, the same run would come again.
                now = next;
            }

            var skipped = schedule.Expression.GetOccurrences(next, now, schedule.TimeZone, fromInclusive: isSkipped, toInclusive: true).ToList();
            if (skipped.Count > 0)
            {
                LogSkipped(runner.Job.Name, skipped.Count, skipped[0]);
                await runner.ReportNotRunAsync("skipped", skipped[0], skipped.Count == 1
                    ? $"The run due at {skipped[0]:yyyy-MM-dd HH:mm:ss} UTC was skipped, because the job was still busy."
                    : $"{skipped.Count} runs, the first due at {skipped[0]:yyyy-MM-dd HH:mm:ss} UTC, were skipped, because the job was still busy.");
            }
        }
    }

    /// <summary>When the first run was due that the engine wasn't running for, if there was one.</summary>
    private async Task<DateTime?> FirstMissedAsync(CancellationToken cancellationToken)
    {
        var state = await history.GetJobAsync(runner.Job.Name, cancellationToken);
        return state?.LastStartedAt is { } last
            && schedule.Expression.GetNextOccurrence(last, schedule.TimeZone) is { } due
            && due <= time.GetUtcNow().UtcDateTime
                ? due
                : null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} missed the run due at {DueAt:u}, because the engine wasn't running. It isn't made up")]
    private partial void LogMissed(string job, DateTime dueAt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} skipped {Count} scheduled runs, the first due at {DueAt:u}, because it was still busy")]
    private partial void LogSkipped(string job, int count, DateTime dueAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} missed a scheduled run while the engine wasn't running, so it runs now")]
    private partial void LogCatchingUp(string job);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} has no more scheduled runs")]
    private partial void LogNoMoreRuns(string job);
}

/// <summary>Starts a job for each file that arrives in a folder.</summary>
internal sealed partial class FilePoller(JobRunner runner, FileTrigger trigger, IRunHistory history, TimeProvider time, ILogger logger)
{
    // Files that are new, and how they looked when first seen like that.
    private readonly Dictionary<string, (FileStamp Stamp, DateTime Since)> _settling = new(StringComparer.OrdinalIgnoreCase);
    private bool _folderMissing;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await CheckAsync(cancellationToken);
            await Task.Delay(trigger.Options.PollInterval, time, cancellationToken);
        }
    }

    /// <summary>Looks at the folder once, and runs the job for every file that's ready.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        List<FileStamp> files;
        try
        {
            files = [.. new DirectoryInfo(trigger.Folder).EnumerateFiles(trigger.Pattern, SearchOption.TopDirectoryOnly)
                .Select(f => new FileStamp(f.FullName, f.Length, f.LastWriteTimeUtc))
                .OrderBy(f => f.ModifiedAt)
                .ThenBy(f => f.Path, StringComparer.Ordinal)];
            if (_folderMissing)
            {
                _folderMissing = false;
                LogFolderBack(runner.Job.Name, trigger.Folder);
            }
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            if (!_folderMissing)
            {
                _folderMissing = true;
                LogFolderMissing(exception, runner.Job.Name, trigger.Folder);
            }

            return;
        }

        var now = time.GetUtcNow().UtcDateTime;
        foreach (var gone in _settling.Keys.Except(files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase).ToList())
        {
            _settling.Remove(gone);
        }

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await history.HasFileAsync(runner.Job.Name, file, cancellationToken))
            {
                _settling.Remove(file.Path);
                continue;
            }

            if (!_settling.TryGetValue(file.Path, out var seen) || seen.Stamp != file)
            {
                _settling[file.Path] = (file, now);
                if (trigger.Options.QuietFor > TimeSpan.Zero)
                {
                    continue;
                }
            }
            else if (now - seen.Since < trigger.Options.QuietFor)
            {
                continue;
            }

            if (!CanTake(file.Path))
            {
                continue;
            }

            // The files before it may have taken long, so it's compared once more. A newer version is seen next time.
            if (Stamp(file.Path) != file)
            {
                continue;
            }

            _settling.Remove(file.Path);
            await HandleAsync(file, cancellationToken);
        }
    }

    /// <summary>How the file is now, under the path it was found at. Null if it isn't there.</summary>
    private static FileStamp? Stamp(string path) =>
        new FileInfo(path) is { Exists: true } file ? new FileStamp(path, file.Length, file.LastWriteTimeUtc) : null;

    private static bool CanTake(string path)
    {
        try
        {
            // Nothing else may have it open, so a file that's still being copied isn't taken.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task HandleAsync(FileStamp file, CancellationToken cancellationToken)
    {
        if (await runner.RunAsync(new JobStart("file") { FilePath = file.Path }, wait: true, cancellationToken) is not var (runId, result))
        {
            return;
        }

        if (result.State == TaskRunState.Cancelled)
        {
            // Only the engine cancels a job's run, when it stops. The file did nothing wrong, so it's taken again next
            // time. Until the host stops too, there's nothing left to do here.
            LogLeft(runner.Job.Name, file.Path);
            await Task.Delay(Timeout.InfiniteTimeSpan, time, cancellationToken);
            return;
        }

        var target = result.Succeeded ? trigger.Options.DoneFolder : trigger.Options.FailedFolder;
        if (target is not null && Stamp(file.Path) is { } now && now != file)
        {
            // Another file came in under the same name. It stays, and is taken next time.
            LogReplaced(runner.Job.Name, file.Path);
        }
        else if (target is not null)
        {
            try
            {
                var destination = Path.Combine(target, Path.GetFileName(file.Path));
                if (File.Exists(destination))
                {
                    destination = Path.Combine(
                        target, $"{Path.GetFileNameWithoutExtension(file.Path)}.{time.GetUtcNow():yyyyMMdd'T'HHmmssfff}{Path.GetExtension(file.Path)}");
                }

                File.Move(file.Path, destination);
                if (Stamp(destination) is { } moved && moved with { Path = file.Path } != file)
                {
                    // It was replaced at the very last moment, so what was moved is the new one.
                    File.Move(destination, file.Path);
                    LogReplaced(runner.Job.Name, file.Path);
                }
                else
                {
                    LogMoved(runner.Job.Name, file.Path, destination);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogNotMoved(exception, runner.Job.Name, file.Path, target);
            }
        }

        // Remembered even when it failed, so it isn't tried again and again. Changing the file makes it new.
        await history.RecordFileAsync(runner.Job.Name, file, runId);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {Job} can't read its folder {Folder}; it keeps trying")]
    private partial void LogFolderMissing(Exception error, string job, string folder);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} can read its folder {Folder} again")]
    private partial void LogFolderBack(string job, string folder);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} moved {File} to {Destination}")]
    private partial void LogMoved(string job, string file, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} was stopped while it handled {File}. The file stays where it is and is taken again after the next start")]
    private partial void LogLeft(string job, string file);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} found a new version of {File} after handling the old one. It stays, and is taken next")]
    private partial void LogReplaced(string job, string file);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {Job} couldn't move {File} to {Folder}")]
    private partial void LogNotMoved(Exception error, string job, string file, string folder);
}
