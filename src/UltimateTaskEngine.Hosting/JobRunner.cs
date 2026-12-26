using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

    /// <summary>For a run that waits in line, the id it was promised.</summary>
    public Guid? RunId { get; init; }

    public DateTime QueuedAt { get; init; }
}

/// <summary>A job's own values, and the check that a run's data fits its pipeline.</summary>
internal sealed class JobData
{
    private const string Member = nameof(JobRun.Data);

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

    /// <summary>Puts a run in line, and returns the id it will have.</summary>
    /// <exception cref="InvalidOperationException">The line is full, or the application is stopping.</exception>
    public Guid Enqueue(JobStart start)
    {
        var now = time.GetUtcNow();
        var id = Guid.CreateVersion7(now);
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

            _waiting.Enqueue(start with { RunId = id, QueuedAt = now.UtcDateTime });
            if (!_emptying)
            {
                _emptying = true;
                QueueEnded = Task.Run(EmptyQueueAsync);
            }
        }

        return id;
    }

    /// <summary>Takes no more runs in line. What's waiting is dropped once the host's stopping token is cancelled.</summary>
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
            return _waiting.FirstOrDefault(w => w.RunId == id) is { } start
                ? new RunRecord(id, null, null, pipeline.Name, job.Name, start.Trigger, "Waiting", start.QueuedAt, null, null, 0, null)
                : null;
        }
    }

    /// <summary>Tells the failure job about a scheduled run that didn't happen, if it wants to know.</summary>
    public void ReportNotRun(string reason, DateTime dueAt, string error)
    {
        if (job.AlsoIfSkipped)
        {
            Report(new JobFailure(job.Name, reason, dueAt, error));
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
                if (stopping.IsCancellationRequested && _waiting.Count > 0)
                {
                    LogDropped(job.Name, _waiting.Count, string.Join(", ", _waiting.Select(w => w.RunId)));
                    _waiting.Clear();
                }

                if (!_waiting.TryPeek(out next))
                {
                    _emptying = false;
                    return;
                }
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
            var inLine = true;
            try
            {
                await RunOneAsync(next, Leave, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                // Not started, so it's dropped with the others.
                continue;
            }
            catch (Exception exception)
            {
                // The runs behind it may still work. Whoever has this one's id can still find out what became of it.
                LogNotStarted(exception, job.Name, next.RunId!.Value);
                history.RecordNotStarted(new RunRecord(
                    next.RunId.Value, null, null, pipeline.Name, job.Name, next.Trigger, nameof(TaskRunState.Failed),
                    next.QueuedAt, null, time.GetUtcNow().UtcDateTime, 0, SqliteRunHistory.Describe(exception)));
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
                    if (inLine)
                    {
                        _waiting.Dequeue();
                        inLine = false;
                    }
                }
            }
        }
    }

    /// <summary>Makes one run and waits for it. The caller holds the job.</summary>
    private async Task<(Guid RunId, TaskRunResult Result)> RunOneAsync(
        JobStart start, Action? onSubmitted, CancellationToken cancellationToken)
    {
        var startedAt = time.GetUtcNow().UtcDateTime;
        var values = start.Data ?? data.Own;
        var key = data.Key(values);
        PipelineRunHandle handle;
        try
        {
            var lastSuccessAt = key is null ? null : await history.GetLastSuccessAsync(job.Name, key, cancellationToken);
            var input = new JobRun(job.Name, start.Trigger, startedAt, lastSuccessAt, start.FilePath)
            {
                Data = values,
                Failure = start.Failure,
            };
            cancellationToken.ThrowIfCancellationRequested();
            await history.RecordJobRunAsync(job.Name, startedAt, succeeded: false, dataKey: null);
            handle = engine.Submit(pipeline, pipeline.UsesInput ? input : null, start.RunId);
        }
        catch (InvalidOperationException exception) when (cancellationToken.IsCancellationRequested)
        {
            // The engine began to stop a moment ago.
            throw new OperationCanceledException(exception.Message, exception, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportFailure(start, null, exception);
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
            ReportFailure(start, handle.Run.Id, result.Error ?? new InvalidOperationException($"The run ended as {result.State}."));
        }

        return (handle.Run.Id, result);
    }

    private void ReportFailure(JobStart start, Guid? runId, Exception error)
    {
        // Two jobs that tell each other about failures would otherwise never stop.
        if (start.Trigger != JobStart.Failed)
        {
            Report(new JobFailure(
                job.Name,
                "failed",
                time.GetUtcNow().UtcDateTime,
                SqliteRunHistory.Describe(error),
                (error as PipelineStepException)?.StepId,
                runId,
                start.FilePath));
        }
    }

    private void Report(JobFailure failure)
    {
        try
        {
            FailureRunner?.Enqueue(new JobStart(JobStart.Failed) { Failure = failure });
        }
        catch (InvalidOperationException exception)
        {
            LogNotTold(exception, job.Name, FailureRunner!.Job.Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job}: {Count} waiting runs are dropped, because the application is stopping: {RunIds}")]
    private partial void LogDropped(string job, int count, string runIds);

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
                await runner.RunAsync(new JobStart("schedule"), wait: false, cancellationToken);
            }
            else
            {
                LogMissed(runner.Job.Name, missed);
                runner.ReportNotRun("missed", missed, $"The run due at {missed:yyyy-MM-dd HH:mm:ss} UTC was missed, because the engine wasn't running.");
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
                runner.ReportNotRun("skipped", skipped[0], skipped.Count == 1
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
