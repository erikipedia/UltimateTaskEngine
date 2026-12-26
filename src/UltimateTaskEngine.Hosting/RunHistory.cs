namespace UltimateTaskEngine.Hosting;

/// <summary>One run, as the history keeps it.</summary>
/// <param name="Id">The run's id.</param>
/// <param name="ParentId">The pipeline run it's a step of, if any.</param>
/// <param name="StepId">The step it ran, if any.</param>
/// <param name="Name">The task type or pipeline.</param>
/// <param name="Job">The job that started it, if any.</param>
/// <param name="Trigger">What started it, see <see cref="JobRun.Trigger"/>.</param>
/// <param name="State">
/// Its state, a <see cref="TaskRunState"/>, or <c>Interrupted</c> if the engine stopped before it ended. The status
/// API also shows <c>Waiting</c>, for a job's run that's still in line.
/// </param>
/// <param name="CreatedAt">When it was created, in UTC.</param>
/// <param name="StartedAt">When it first started executing, in UTC.</param>
/// <param name="EndedAt">When it ended, in UTC.</param>
/// <param name="Attempts">How many times a worker took it.</param>
/// <param name="Error">What went wrong, if anything.</param>
public sealed record RunRecord(
    Guid Id,
    Guid? ParentId,
    string? StepId,
    string Name,
    string? Job,
    string? Trigger,
    string State,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? EndedAt,
    int Attempts,
    string? Error);

/// <summary>A job's progress, as the history keeps it.</summary>
/// <param name="Job">The job's name.</param>
/// <param name="LastStartedAt">When its last run started, in UTC.</param>
/// <param name="LastSuccessAt">When its last successful run started, in UTC.</param>
public sealed record JobState(string Job, DateTime? LastStartedAt, DateTime? LastSuccessAt);

/// <summary>A file as it was when a job took it. A file that's changed since counts as new.</summary>
/// <param name="Path">Its full path.</param>
/// <param name="Length">Its size in bytes.</param>
/// <param name="ModifiedAt">When it was last written, in UTC.</param>
public sealed record FileStamp(string Path, long Length, DateTime ModifiedAt);

/// <summary>
/// Keeps runs and job progress between restarts. <see cref="SqliteRunHistory"/> is the built-in one; implement
/// this to keep them somewhere else.
/// </summary>
public interface IRunHistory
{
    /// <summary>
    /// Gets ready, and marks every run that hadn't ended as <c>Interrupted</c>: the engine stopped while it was
    /// going. Called once, before anything else.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The pipeline and task runs that were interrupted; not their steps.</returns>
    Task<IReadOnlyList<RunRecord>> OpenAsync(CancellationToken cancellationToken);

    /// <summary>Records a state change. Must return at once: it's called while the engine works.</summary>
    /// <param name="run">The run.</param>
    /// <param name="transition">The change.</param>
    void Record(TaskRun run, TaskRunTransition transition);

    /// <summary>Records which job started a run. Must return at once.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="job">The job.</param>
    /// <param name="trigger">What started it.</param>
    void RecordJob(Guid runId, string job, string trigger);

    /// <summary>Records that a job's run started, or succeeded.</summary>
    /// <param name="job">The job.</param>
    /// <param name="startedAt">When the run started, in UTC.</param>
    /// <param name="succeeded">Whether it's done and succeeded, rather than just started.</param>
    /// <returns>A task that completes once it's stored.</returns>
    Task RecordJobRunAsync(string job, DateTime startedAt, bool succeeded);

    /// <summary>Records that a job has dealt with a file, so that it isn't taken again.</summary>
    /// <param name="job">The job.</param>
    /// <param name="file">The file as it was taken.</param>
    /// <param name="runId">The run that dealt with it.</param>
    /// <returns>A task that completes once it's stored.</returns>
    Task RecordFileAsync(string job, FileStamp file, Guid runId);

    /// <summary>Gets a job's progress.</summary>
    /// <param name="job">The job.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>Its progress, or null if it never ran.</returns>
    Task<JobState?> GetJobAsync(string job, CancellationToken cancellationToken);

    /// <summary>Whether a job has already dealt with a file, unchanged since.</summary>
    /// <param name="job">The job.</param>
    /// <param name="file">The file as it is now.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>Whether it has.</returns>
    Task<bool> HasFileAsync(string job, FileStamp file, CancellationToken cancellationToken);

    /// <summary>Gets the latest pipeline and task runs, newest first; not their steps.</summary>
    /// <param name="job">Only this job's runs, if set.</param>
    /// <param name="limit">At most this many.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The runs.</returns>
    Task<IReadOnlyList<RunRecord>> GetRunsAsync(string? job, int limit, CancellationToken cancellationToken);

    /// <summary>Gets one run and its steps.</summary>
    /// <param name="id">The run's id.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The run and its steps in the order they were created, or null if it isn't known.</returns>
    Task<(RunRecord Run, IReadOnlyList<RunRecord> Steps)?> GetRunAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Waits until everything recorded so far is stored.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that completes once it's stored.</returns>
    Task FlushAsync(CancellationToken cancellationToken);
}

/// <summary>Passes every state change on to the history.</summary>
internal sealed class HistoryObserver(IRunHistory history) : ITaskRunObserver
{
    public void OnTransition(TaskRun run, TaskRunTransition transition) => history.Record(run, transition);
}
