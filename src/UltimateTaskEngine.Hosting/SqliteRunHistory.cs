using System.Globalization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Hosting;

/// <summary>
/// Keeps the history in one SQLite file. Writes go through one background writer, in order, so recording never
/// holds up a task. Runs older than the keeping time are deleted.
/// </summary>
public sealed class SqliteRunHistory : IRunHistory, IAsyncDisposable
{
    private const int MaxErrorLength = 4000;
    private const string Interrupted = "Interrupted";

    private readonly Channel<Func<SqliteConnection, SqliteTransaction, Task>> _writes =
        Channel.CreateUnbounded<Func<SqliteConnection, SqliteTransaction, Task>>(new UnboundedChannelOptions { SingleReader = true });

    private readonly string _connectionString;
    private readonly TimeSpan _keepFor;
    private readonly TimeProvider _time;
    private readonly ILogger<SqliteRunHistory> _logger;
    private Task? _writer;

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
            CREATE TABLE IF NOT EXISTS files (
                job TEXT NOT NULL, path TEXT NOT NULL, length INTEGER NOT NULL, modified_at TEXT NOT NULL,
                run_id TEXT NOT NULL, handled_at TEXT NOT NULL, PRIMARY KEY (job, path, length, modified_at));
            """, cancellationToken);

        var now = Text(_time.GetUtcNow().UtcDateTime);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var interrupted = await ReadRunsAsync(
            connection, transaction, "SELECT * FROM runs WHERE ended_at IS NULL AND parent_id IS NULL ORDER BY created_at", [], cancellationToken);
        await ExecuteAsync(connection, transaction, """
            UPDATE runs SET state = $state, ended_at = $now, error = COALESCE(error, $error) WHERE ended_at IS NULL;
            DELETE FROM runs WHERE created_at < $before;
            DELETE FROM files WHERE handled_at < $before;
            """, cancellationToken,
            ("$state", Interrupted), ("$now", now), ("$error", "The engine stopped before the run ended."),
            ("$before", Text(_time.GetUtcNow().UtcDateTime - _keepFor)));
        await transaction.CommitAsync(cancellationToken);

        _writer = Task.Run(WriteAsync, CancellationToken.None);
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
    public void RecordJob(Guid runId, string job, string trigger) =>
        Enqueue((connection, transaction) => ExecuteAsync(
            connection, transaction, "UPDATE runs SET job = $job, trigger = $trigger WHERE id = $id", CancellationToken.None,
            ("$job", job), ("$trigger", trigger), ("$id", runId.ToString())));

    /// <inheritdoc/>
    public Task RecordJobRunAsync(string job, DateTime startedAt, bool succeeded) =>
        EnqueueAsync((connection, transaction) => ExecuteAsync(connection, transaction, succeeded
            ? """
              INSERT INTO jobs (name, last_success_at) VALUES ($job, $at)
              ON CONFLICT (name) DO UPDATE SET last_success_at = MAX(COALESCE(jobs.last_success_at, ''), excluded.last_success_at);
              """
            : """
              INSERT INTO jobs (name, last_started_at) VALUES ($job, $at)
              ON CONFLICT (name) DO UPDATE SET last_started_at = excluded.last_started_at;
              """,
            CancellationToken.None, ("$job", job), ("$at", Text(startedAt))));

    /// <inheritdoc/>
    public Task RecordFileAsync(string job, FileStamp file, Guid runId) =>
        EnqueueAsync((connection, transaction) => ExecuteAsync(connection, transaction, """
            INSERT OR REPLACE INTO files (job, path, length, modified_at, run_id, handled_at)
            VALUES ($job, $path, $length, $modified, $run, $now);
            """, CancellationToken.None,
            ("$job", job), ("$path", file.Path), ("$length", file.Length), ("$modified", Text(file.ModifiedAt)),
            ("$run", runId.ToString()), ("$now", Text(_time.GetUtcNow().UtcDateTime))));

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
        _writes.Writer.TryComplete();
        if (_writer is not null)
        {
            await _writer.ConfigureAwait(false);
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

    private void Enqueue(Func<SqliteConnection, SqliteTransaction, Task> write)
    {
        if (!_writes.Writer.TryWrite(write))
        {
            _logger.LogWarning("The run history is closed, so a change wasn't recorded.");
        }
    }

    private Task EnqueueAsync(Func<SqliteConnection, SqliteTransaction, Task> write)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(async (connection, transaction) =>
        {
            try
            {
                await write(connection, transaction);
            }
            catch (Exception exception)
            {
                done.TrySetException(exception);
                throw;
            }

            // Only once the transaction is committed; see WriteAsync.
            _committed.Add(done);
        });
        return done.Task;
    }

    private readonly List<TaskCompletionSource> _committed = [];

    /// <summary>Takes everything that's waiting, stores it in one transaction, and repeats.</summary>
    private async Task WriteAsync()
    {
        await using var connection = await ConnectAsync(CancellationToken.None);
        var reader = _writes.Reader;
        while (await reader.WaitToReadAsync())
        {
            var batch = new List<Func<SqliteConnection, SqliteTransaction, Task>>();
            while (batch.Count < 500 && reader.TryRead(out var write))
            {
                batch.Add(write);
            }

            try
            {
                await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
                foreach (var write in batch)
                {
                    try
                    {
                        await write(connection, transaction);
                    }
                    catch (SqliteException exception)
                    {
                        // One bad change mustn't lose the others.
                        _logger.LogError(exception, "A change to the run history couldn't be stored.");
                    }
                }

                await transaction.CommitAsync();
                _committed.ForEach(done => done.TrySetResult());
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "{Count} changes to the run history couldn't be stored.", batch.Count);
                _committed.ForEach(done => done.TrySetException(exception));
            }
            finally
            {
                _committed.Clear();
            }
        }
    }
}
