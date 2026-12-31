using System.Globalization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Hosting;

/// <summary>
/// Keeps the history in one SQLite file. Writes go through one background writer, in order, so recording never
/// holds up a task. Runs older than the keeping time are deleted at the start and once a day. What's known about a
/// file is kept for as long as the file is there.
/// </summary>
/// <remarks>
/// One application at a time can use the file. While it does, it holds a second file next to it open, with
/// <c>.lock</c> added to the name. The operating system lets go of that one even if the application crashes.
/// </remarks>
public sealed class SqliteRunHistory : IRunHistory, IAsyncDisposable
{
    private const int MaxErrorLength = 4000;
    private const string Interrupted = "Interrupted";
    private const int Busy = 5;
    private const int Locked = 6;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly Channel<Write> _writes = Channel.CreateUnbounded<Write>(new UnboundedChannelOptions { SingleReader = true });

    private readonly string _connectionString;
    private readonly TimeSpan _keepFor;
    private readonly TimeProvider _time;
    private readonly ILogger<SqliteRunHistory> _logger;
    private readonly string _path;
    private readonly CancellationTokenSource _closing = new();
    private Task? _writer;
    private Task? _trimmer;
    private FileStream? _lock;

    /// <summary>Uses the file at a path. It's created if it isn't there, and its folder must exist.</summary>
    /// <param name="path">The file.</param>
    /// <param name="keepFor">How long runs are kept.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">Where problems are logged.</param>
    public SqliteRunHistory(string path, TimeSpan keepFor, TimeProvider time, ILogger<SqliteRunHistory> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (keepFor <= TimeSpan.Zero)
        {
            throw new ArgumentException("Runs must be kept for some time.", nameof(keepFor));
        }

        var full = Path.GetFullPath(path);
        if (!Directory.Exists(Path.GetDirectoryName(full)))
        {
            throw new DirectoryNotFoundException($"The folder for the run history, {Path.GetDirectoryName(full)}, isn't there.");
        }

        _path = full;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = full, Pooling = true }.ToString();
        _keepFor = keepFor;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RunRecord>> OpenAsync(CancellationToken cancellationToken)
    {
        if (_writer is not null)
        {
            throw new InvalidOperationException("The run history is already open.");
        }

        Lock();
        try
        {
            return await OpenLockedAsync(cancellationToken);
        }
        catch
        {
            Unlock();
            throw;
        }
    }

    private async Task<IReadOnlyList<RunRecord>> OpenLockedAsync(CancellationToken cancellationToken)
    {
        await using var connection = await ConnectAsync(cancellationToken);
        await ExecuteAsync(connection, null, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS runs (
                id TEXT PRIMARY KEY, parent_id TEXT, step_id TEXT, name TEXT NOT NULL, job TEXT, trigger TEXT,
                state TEXT NOT NULL, created_at TEXT NOT NULL, started_at TEXT, ended_at TEXT,
                attempts INTEGER NOT NULL DEFAULT 0, error TEXT);
            CREATE INDEX IF NOT EXISTS runs_by_job ON runs (job, created_at);
            CREATE INDEX IF NOT EXISTS runs_by_parent ON runs (parent_id);
            CREATE INDEX IF NOT EXISTS runs_by_time ON runs (created_at);
            CREATE TABLE IF NOT EXISTS jobs (name TEXT PRIMARY KEY, last_started_at TEXT, last_success_at TEXT);
            CREATE TABLE IF NOT EXISTS job_successes (
                job TEXT NOT NULL, data_key TEXT NOT NULL, last_success_at TEXT NOT NULL, PRIMARY KEY (job, data_key));
            CREATE TABLE IF NOT EXISTS files (
                job TEXT NOT NULL, path TEXT NOT NULL, length INTEGER NOT NULL, modified_at TEXT NOT NULL,
                run_id TEXT NOT NULL, handled_at TEXT NOT NULL, PRIMARY KEY (job, path, length, modified_at));
            CREATE TABLE IF NOT EXISTS queue (
                place INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE, job TEXT NOT NULL, trigger TEXT NOT NULL,
                queued_at TEXT NOT NULL, details TEXT NOT NULL, is_started INTEGER NOT NULL, starts INTEGER NOT NULL);
            """, cancellationToken);

        var now = Text(_time.GetUtcNow().UtcDateTime);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var interrupted = await ReadRunsAsync(
            connection, transaction, "SELECT * FROM runs WHERE ended_at IS NULL AND parent_id IS NULL ORDER BY created_at", [], cancellationToken);
        await ExecuteAsync(connection, transaction, """
            UPDATE runs SET state = $state, ended_at = $now, error = COALESCE(error, $error) WHERE ended_at IS NULL;
            """, cancellationToken,
            ("$state", Interrupted), ("$now", now), ("$error", "The engine stopped before the run ended."));
        await transaction.CommitAsync(cancellationToken);

        _writer = Task.Run(WriteAsync, CancellationToken.None);
        await TrimAsync(cancellationToken);
        _trimmer = TrimDailyAsync(_closing.Token);
        return [.. interrupted.Select(r => r with { State = Interrupted, EndedAt = DateTime.Parse(now, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) })];
    }

    /// <inheritdoc/>
    public void Record(TaskRun run, TaskRunTransition transition)
    {
        var final = TaskRunLifecycle.IsFinal(transition.To);
        var error = final && run.Error is { } e ? Shorten(Describe(e)) : null;
        var (id, parent, step, name, created, attempts) = (run.Id, run.ParentId, run.StepId, run.TaskType, run.CreatedAt, run.Attempts);
        var at = Text(transition.At.UtcDateTime);
        Enqueue((connection, transaction) => ExecuteAsync(connection, transaction, """
            INSERT INTO runs (id, parent_id, step_id, name, state, created_at, started_at, ended_at, attempts, error)
            VALUES ($id, $parent, $step, $name, $state, $created, $started, $ended, $attempts, $error)
            ON CONFLICT (id) DO UPDATE SET
                state = CASE WHEN runs.ended_at IS NULL THEN excluded.state ELSE runs.state END,
                started_at = COALESCE(runs.started_at, excluded.started_at),
                ended_at = COALESCE(runs.ended_at, excluded.ended_at),
                attempts = MAX(runs.attempts, excluded.attempts),
                error = COALESCE(runs.error, excluded.error);
            """, CancellationToken.None,
            ("$id", id.ToString()), ("$parent", parent?.ToString()), ("$step", step), ("$name", name),
            ("$state", transition.To.ToString()), ("$created", Text(created.UtcDateTime)),
            ("$started", transition.To is TaskRunState.Running or TaskRunState.WaitingForChildren ? at : null), ("$ended", final ? at : null),
            ("$attempts", attempts), ("$error", error)));
    }

    /// <inheritdoc/>
    public void RecordNotStarted(RunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);
        Enqueue((connection, transaction) => ExecuteAsync(connection, transaction, """
            INSERT INTO runs (id, name, job, trigger, state, created_at, ended_at, attempts, error)
            VALUES ($id, $name, $job, $trigger, $state, $created, $ended, 0, $error)
            ON CONFLICT (id) DO NOTHING;
            """, CancellationToken.None,
            ("$id", run.Id.ToString()), ("$name", run.Name), ("$job", run.Job), ("$trigger", run.Trigger), ("$state", run.State),
            ("$created", Text(run.CreatedAt)), ("$ended", run.EndedAt is { } ended ? Text(ended) : null),
            ("$error", run.Error is { } error ? Shorten(error) : null)));
    }

    /// <inheritdoc/>
    public void RecordJob(Guid runId, string job, string trigger) =>
        Enqueue((connection, transaction) => ExecuteAsync(
            connection, transaction, "UPDATE runs SET job = $job, trigger = $trigger WHERE id = $id", CancellationToken.None,
            ("$job", job), ("$trigger", trigger), ("$id", runId.ToString())));

    /// <inheritdoc/>
    public Task RecordJobRunAsync(string job, DateTime startedAt, bool succeeded, string? dataKey) =>
        EnqueueAsync((connection, transaction) => ExecuteAsync(connection, transaction, succeeded
            ? """
              INSERT INTO jobs (name, last_success_at) VALUES ($job, $at)
              ON CONFLICT (name) DO UPDATE SET last_success_at = MAX(COALESCE(jobs.last_success_at, ''), excluded.last_success_at);
              INSERT INTO job_successes (job, data_key, last_success_at) SELECT $job, $key, $at WHERE $key IS NOT NULL
              ON CONFLICT (job, data_key) DO UPDATE SET last_success_at = MAX(job_successes.last_success_at, excluded.last_success_at);
              """
            : """
              INSERT INTO jobs (name, last_started_at) VALUES ($job, $at)
              ON CONFLICT (name) DO UPDATE SET last_started_at = excluded.last_started_at;
              """,
            CancellationToken.None, ("$job", job), ("$at", Text(startedAt)), ("$key", dataKey)));

    /// <inheritdoc/>
    public async Task<DateTime?> GetLastSuccessAsync(string job, string dataKey, CancellationToken cancellationToken)
    {
        await using var connection = await ConnectAsync(cancellationToken);
        await using var command = Command(
            connection, null, "SELECT last_success_at FROM job_successes WHERE job = $job AND data_key = $key", ("$job", job), ("$key", dataKey));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Time(reader, 0) : null;
    }

    /// <inheritdoc/>
    public Task RecordFileAsync(string job, FileStamp file, Guid runId) =>
        EnqueueAsync((connection, transaction) => ExecuteAsync(connection, transaction, """
            INSERT OR REPLACE INTO files (job, path, length, modified_at, run_id, handled_at)
            VALUES ($job, $path, $length, $modified, $run, $now);
            """, CancellationToken.None,
            ("$job", job), ("$path", file.Path), ("$length", file.Length), ("$modified", Text(file.ModifiedAt)),
            ("$run", runId.ToString()), ("$now", Text(_time.GetUtcNow().UtcDateTime))));

    /// <inheritdoc/>
    public Task AddQueuedAsync(QueuedRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return EnqueueAsync((connection, transaction) => ExecuteAsync(connection, transaction, """
            INSERT INTO queue (id, job, trigger, queued_at, details, is_started, starts)
            VALUES ($id, $job, $trigger, $queued, $details, $started, $starts);
            """, CancellationToken.None, Parameters(run)));
    }

    /// <inheritdoc/>
    public Task ReplaceQueuedAsync(Guid id, QueuedRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return EnqueueAsync((connection, transaction) => ExecuteAsync(connection, transaction, """
            UPDATE queue SET id = $id, job = $job, trigger = $trigger, queued_at = $queued, details = $details,
                is_started = $started, starts = $starts WHERE id = $old;
            UPDATE runs SET error = COALESCE(error || ' ', '') || 'It runs again as ' || $id || '.' WHERE id = $old AND $old <> $id;
            """, CancellationToken.None, [.. Parameters(run), ("$old", id.ToString())]));
    }

    /// <inheritdoc/>
    public Task RemoveQueuedAsync(Guid id) =>
        EnqueueAsync((connection, transaction) => ExecuteAsync(
            connection, transaction, "DELETE FROM queue WHERE id = $id", CancellationToken.None, ("$id", id.ToString())));

    /// <inheritdoc/>
    public async Task<IReadOnlyList<QueuedRun>> GetQueuedAsync(CancellationToken cancellationToken)
    {
        await using var connection = await ConnectAsync(cancellationToken);
        await using var command = Command(connection, null, "SELECT id, job, trigger, queued_at, details, is_started, starts FROM queue ORDER BY place");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var runs = new List<QueuedRun>();
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(new QueuedRun(
                Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), Time(reader, 3)!.Value, reader.GetString(4),
                reader.GetBoolean(5), reader.GetInt32(6)));
        }

        return runs;
    }

    private static (string Name, object? Value)[] Parameters(QueuedRun run) =>
    [
        ("$id", run.Id.ToString()), ("$job", run.Job), ("$trigger", run.Trigger), ("$queued", Text(run.QueuedAt)),
        ("$details", run.Details), ("$started", run.IsStarted), ("$starts", run.Starts),
    ];

    /// <inheritdoc/>
    public async Task<JobState?> GetJobAsync(string job, CancellationToken cancellationToken)
    {
        await using var connection = await ConnectAsync(cancellationToken);
        await using var command = Command(connection, null, "SELECT last_started_at, last_success_at FROM jobs WHERE name = $job", ("$job", job));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new JobState(job, Time(reader, 0), Time(reader, 1))
            : null;
    }

    /// <inheritdoc/>
    public async Task<bool> HasFileAsync(string job, FileStamp file, CancellationToken cancellationToken)
    {
        await using var connection = await ConnectAsync(cancellationToken);
        await using var command = Command(
            connection, null, "SELECT 1 FROM files WHERE job = $job AND path = $path AND length = $length AND modified_at = $modified",
            ("$job", job), ("$path", file.Path), ("$length", file.Length), ("$modified", Text(file.ModifiedAt)));
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RunRecord>> GetRunsAsync(string? job, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await ConnectAsync(cancellationToken);
        return await ReadRunsAsync(
            connection, null,
            "SELECT * FROM runs WHERE parent_id IS NULL AND ($job IS NULL OR job = $job) ORDER BY created_at DESC, rowid DESC LIMIT $limit",
            [("$job", job), ("$limit", Math.Clamp(limit, 1, 1000))], cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<(RunRecord Run, IReadOnlyList<RunRecord> Steps)?> GetRunAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await ConnectAsync(cancellationToken);
        var runs = await ReadRunsAsync(connection, null, "SELECT * FROM runs WHERE id = $id", [("$id", id.ToString())], cancellationToken);
        if (runs.Count == 0)
        {
            return null;
        }

        var steps = await ReadRunsAsync(
            connection, null, "SELECT * FROM runs WHERE parent_id = $id ORDER BY created_at, rowid", [("$id", id.ToString())], cancellationToken);
        return (runs[0], steps);
    }

    /// <inheritdoc/>
    public Task FlushAsync(CancellationToken cancellationToken) =>
        _writer is null ? Task.CompletedTask : EnqueueAsync((_, _) => Task.CompletedTask).WaitAsync(cancellationToken);

    /// <summary>Stores what's left, and stops the writer.</summary>
    /// <returns>A task that completes when it has.</returns>
    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        if (_trimmer is not null)
        {
            await _trimmer.ConfigureAwait(false);
        }

        _writes.Writer.TryComplete();
        if (_writer is not null)
        {
            await _writer.ConfigureAwait(false);
        }

        // Last, so that another application can't come in while something is still being stored.
        Unlock();
    }

    private void Lock()
    {
        try
        {
            _lock = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                $"The run history {_path} can't be used, probably because another copy of the application is running. " +
                "Two copies would start the same jobs, so stop the other one first, or give each its own history and jobs.", exception);
        }
    }

    private void Unlock()
    {
        _lock?.Dispose();
        _lock = null;
    }

    private async Task TrimDailyAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await Task.Delay(TimeSpan.FromDays(1), _time, cancellationToken).ConfigureAwait(false);
                await TrimAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // It's only tidying, so it can wait for tomorrow.
                _logger.LogError(exception, "Old runs couldn't be deleted from the run history.");
            }
        }
    }

    /// <summary>Deletes old runs, and what's known about files that have been gone for as long.</summary>
    private async Task TrimAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var before = Text(now - _keepFor);
        await EnqueueAsync((connection, transaction) => ExecuteAsync(connection, transaction, """
            DELETE FROM runs WHERE created_at < $before AND ended_at IS NOT NULL
                AND (parent_id IS NULL OR parent_id NOT IN (SELECT id FROM runs WHERE ended_at IS NULL));
            """, CancellationToken.None, ("$before", before))).WaitAsync(cancellationToken).ConfigureAwait(false);

        // Looking at folders can be slow, so it's done outside the transaction.
        foreach (var folder in (await ReadFilesAsync(cancellationToken).ConfigureAwait(false)).GroupBy(f => Path.GetDirectoryName(f.File.Path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadFolder(folder.Key) is not { } there)
            {
                // It can't be read now, so nobody knows whether the files are gone.
                continue;
            }

            foreach (var (job, file, seenAt) in folder)
            {
                // A file that's there is noted every day, so a network folder that's empty for a day can't make it forgotten.
                var isThere = there.Contains(file);
                if (!isThere && seenAt >= now - _keepFor)
                {
                    continue;
                }

                var sql = isThere
                    ? "UPDATE files SET handled_at = $now WHERE job = $job AND path = $path AND length = $length AND modified_at = $modified"
                    : "DELETE FROM files WHERE job = $job AND path = $path AND length = $length AND modified_at = $modified";
                Enqueue((connection, transaction) => ExecuteAsync(
                    connection, transaction, sql, CancellationToken.None,
                    ("$now", Text(now)), ("$job", job), ("$path", file.Path), ("$length", file.Length), ("$modified", Text(file.ModifiedAt))));
            }
        }
    }

    private async Task<List<(string Job, FileStamp File, DateTime SeenAt)>> ReadFilesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, null, "SELECT job, path, length, modified_at, handled_at FROM files");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var files = new List<(string, FileStamp, DateTime)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            files.Add((reader.GetString(0), new FileStamp(reader.GetString(1), reader.GetInt64(2), Time(reader, 3)!.Value), Time(reader, 4)!.Value));
        }

        return files;
    }

    private static HashSet<FileStamp>? ReadFolder(string? folder)
    {
        try
        {
            return folder is null ? null : [.. new DirectoryInfo(folder).EnumerateFiles().Select(f => new FileStamp(f.FullName, f.Length, f.LastWriteTimeUtc))];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Text(DateTime time) =>
        DateTime.SpecifyKind(time, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static DateTime? Time(SqliteDataReader reader, int column) => reader.IsDBNull(column)
        ? null
        : DateTime.Parse(reader.GetString(column), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    /// <summary>The error and what caused it, so the real reason shows and not only the step that reported it.</summary>
    internal static string Describe(Exception error)
    {
        var parts = new List<string>();
        for (Exception? e = error; e is not null && parts.Count < 10; e = e.InnerException)
        {
            parts.Add($"{e.GetType().Name}: {e.Message}");
        }

        return string.Join(" ---> ", parts);
    }

    private static string Shorten(string text) => text.Length <= MaxErrorLength ? text : text[..MaxErrorLength] + "…";

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<RunRecord>> ReadRunsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, (string, object?)[] parameters, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var runs = new List<RunRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Get(string column) => reader.IsDBNull(reader.GetOrdinal(column)) ? null : reader.GetString(reader.GetOrdinal(column));
            runs.Add(new RunRecord(
                Guid.Parse(Get("id")!),
                Get("parent_id") is { } parent ? Guid.Parse(parent) : null,
                Get("step_id"),
                Get("name")!,
                Get("job"),
                Get("trigger"),
                Get("state")!,
                Time(reader, reader.GetOrdinal("created_at"))!.Value,
                Time(reader, reader.GetOrdinal("started_at")),
                Time(reader, reader.GetOrdinal("ended_at")),
                reader.GetInt32(reader.GetOrdinal("attempts")),
                Get("error")));
        }

        return runs;
    }

    private async Task<SqliteConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var wait = Command(connection, null, "PRAGMA busy_timeout = 5000;");
        await wait.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private bool Enqueue(Func<SqliteConnection, SqliteTransaction, Task> change, TaskCompletionSource? done = null)
    {
        var isTaken = _writes.Writer.TryWrite(new Write(change, done));
        if (!isTaken)
        {
            _logger.LogWarning("The run history is closed, so a change wasn't recorded.");
        }

        return isTaken;
    }

    /// <summary>Completes once the change is stored, and fails if it can't be.</summary>
    private Task EnqueueAsync(Func<SqliteConnection, SqliteTransaction, Task> change)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return Enqueue(change, done)
            ? done.Task
            : Task.FromException(new ObjectDisposedException(nameof(SqliteRunHistory), "The run history is closed."));
    }

    /// <summary>
    /// Takes everything that's waiting, stores it in one transaction, and repeats. Whatever goes wrong, everyone who waits
    /// for a change is told.
    /// </summary>
    private async Task WriteAsync()
    {
        SqliteConnection? connection = null;
        var isBlocked = false;
        var reader = _writes.Reader;
        try
        {
            while (await reader.WaitToReadAsync())
            {
                var batch = new List<Write>();
                while (batch.Count < 500 && reader.TryRead(out var write))
                {
                    batch.Add(write);
                }

                while (true)
                {
                    try
                    {
                        if (connection is null)
                        {
                            connection = await ConnectAsync(CancellationToken.None);

                            // In seconds. Waiting for a locked file goes on below, where closing can end it.
                            connection.DefaultTimeout = 5;
                        }

                        await StoreAsync(connection, batch);
                        if (isBlocked)
                        {
                            isBlocked = false;
                            _logger.LogInformation("The run history can be written again.");
                        }

                        break;
                    }
                    catch (SqliteException exception) when (exception.SqliteErrorCode is Busy or Locked && !_closing.IsCancellationRequested)
                    {
                        // Another program has it, such as a backup or a database viewer. Jobs wait rather than lose track.
                        if (!isBlocked)
                        {
                            isBlocked = true;
                            _logger.LogWarning(exception, "Another program keeps the run history locked. Jobs wait until it's free.");
                        }

                        await Task.Delay(RetryDelay, _closing.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogError(exception, "{Count} changes to the run history couldn't be stored.", batch.Count);
                        batch.ForEach(write => write.Done?.TrySetException(exception));
                        if (connection is not null)
                        {
                            await connection.DisposeAsync();
                            connection = null;
                        }

                        break;
                    }
                }
            }
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }
    }

    private async Task StoreAsync(SqliteConnection connection, List<Write> batch)
    {
        var failed = new Dictionary<Write, SqliteException>();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        foreach (var write in batch)
        {
            try
            {
                await write.Change(connection, transaction);
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode is not (Busy or Locked))
            {
                // One bad change mustn't lose the others.
                _logger.LogError(exception, "A change to the run history couldn't be stored.");
                failed[write] = exception;
            }
        }

        await transaction.CommitAsync();

        // Only now, because before this nothing is certain.
        foreach (var write in batch)
        {
            if (failed.TryGetValue(write, out var exception))
            {
                write.Done?.TrySetException(exception);
            }
            else
            {
                write.Done?.TrySetResult();
            }
        }
    }

    /// <summary>One change, and who waits for it, if anyone.</summary>
    private sealed class Write(Func<SqliteConnection, SqliteTransaction, Task> change, TaskCompletionSource? done)
    {
        public Func<SqliteConnection, SqliteTransaction, Task> Change => change;

        public TaskCompletionSource? Done => done;
    }
}
