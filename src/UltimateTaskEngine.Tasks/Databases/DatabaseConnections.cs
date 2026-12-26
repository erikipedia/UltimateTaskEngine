using System.Data;
using System.Data.Common;

namespace UltimateTaskEngine.Tasks;

/// <summary>How a database wants names and parameters to be written.</summary>
/// <param name="QuoteStart">What goes before a table or column name.</param>
/// <param name="QuoteEnd">What goes after it.</param>
/// <param name="ParameterPrefix">What goes before a parameter's name.</param>
public sealed record DatabaseSyntax(string QuoteStart, string QuoteEnd, string ParameterPrefix = "@")
{
    /// <summary>Names in double quotes, as in standard SQL. For SQLite and PostgreSQL.</summary>
    public static DatabaseSyntax Standard { get; } = new("\"", "\"");

    /// <summary>Names in square brackets, for SQL Server.</summary>
    public static DatabaseSyntax SqlServer { get; } = new("[", "]") { IsSqlServer = true };

    /// <summary>Names in backticks, for MySQL and MariaDB.</summary>
    public static DatabaseSyntax MySql { get; } = new("`", "`") { IsMySql = true };

    /// <summary>
    /// Names in double quotes and parameters with a colon, for Oracle. Quoted names are case-sensitive there, and
    /// tables that were created without quotes have names in capitals.
    /// </summary>
    public static DatabaseSyntax Oracle { get; } = new("\"", "\"", ":") { IsOracle = true };

    // Its library takes neither DateOnly nor bool, and its type DATE includes a time.
    internal bool IsOracle { get; init; }

    // Its library sends DateTime as the old type datetime, which rounds to 1/300 of a second.
    internal bool IsSqlServer { get; init; }

    // Its library doesn't tell how many rows each command of a batch changed.
    internal bool IsMySql { get; init; }

    internal void SetValue(DbParameter parameter, object? value)
    {
        parameter.Value = ToParameter(value);
        if (IsSqlServer && value is DateTime)
        {
            parameter.DbType = DbType.DateTime2;
        }
    }

    internal object ToParameter(object? value) => value switch
    {
        null => DBNull.Value,
        DateOnly date when IsOracle => date.ToDateTime(TimeOnly.MinValue),
        bool flag when IsOracle => flag ? 1 : 0,
        _ => value,
    };

    internal string Quote(string name) => string.IsNullOrWhiteSpace(name)
        ? throw new ArgumentException("A table or column name is missing.")
        : QuoteStart + name.Replace(QuoteEnd, QuoteEnd + QuoteEnd, StringComparison.Ordinal) + QuoteEnd;

    internal string Quote(string? schema, string table) => schema is null ? Quote(table) : $"{Quote(schema)}.{Quote(table)}";
}

/// <summary>The databases that the application registered with <see cref="StandardTasks.AddDatabase"/>.</summary>
/// <remarks>Pipelines only know their names, so definitions never hold connection strings or passwords.</remarks>
public sealed class DatabaseConnections
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, NamedDatabase> _databases;

    internal DatabaseConnections(IServiceProvider services, IEnumerable<NamedDatabase> databases)
    {
        _services = services;
        _databases = databases.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Opens a connection. The caller closes it.</summary>
    /// <param name="name">The database's name.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The open connection, and how to write names and parameters for it.</returns>
    /// <exception cref="ArgumentException">There is no database with that name.</exception>
    public async Task<(DbConnection Connection, DatabaseSyntax Syntax)> OpenAsync(string name, CancellationToken cancellationToken)
    {
        if (!_databases.TryGetValue(name, out var database))
        {
            throw new ArgumentException($"There is no database '{name}'. The registered ones are: {string.Join(", ", _databases.Keys)}.");
        }

        var connection = database.Create(_services);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return (connection, database.Syntax);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

internal sealed record NamedDatabase(string Name, Func<IServiceProvider, DbConnection> Create, DatabaseSyntax Syntax);
