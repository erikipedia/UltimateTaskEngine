using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using UltimateTaskEngine.Tasks;
using Xunit.Sdk;

namespace UltimateTaskEngine.ServerTests;

/// <summary>A database server to test against.</summary>
/// <param name="Variable">The environment variable with the connection string. Without it, the tests are skipped.</param>
/// <param name="Types">The column type for each <see cref="ColumnType"/>, in that order.</param>
public sealed record Server(string Variable, Func<string, DbConnection> Create, DatabaseSyntax Syntax, string[] Types)
{
    private static readonly ConcurrentDictionary<string, Lazy<Task>> Ready = new();

    public static Server SqlServer { get; } = new(
        "UTE_TEST_SQLSERVER", s => new SqlConnection(s), DatabaseSyntax.SqlServer,
        ["nvarchar(100)", "bigint", "decimal(18,4)", "float", "bit", "date", "datetime2(6)"]);

    public static Server Postgres { get; } = new(
        "UTE_TEST_POSTGRES", s => new NpgsqlConnection(s), DatabaseSyntax.Standard,
        ["varchar(100)", "bigint", "numeric(18,4)", "double precision", "boolean", "date", "timestamp(6)"]);

    public static Server MySql { get; } = new(
        "UTE_TEST_MYSQL", s => new MySqlConnection(s), DatabaseSyntax.MySql,
        ["varchar(100)", "bigint", "decimal(18,4)", "double", "tinyint(1)", "date", "datetime(6)"]);

    public static Server Oracle { get; } = new(
        "UTE_TEST_ORACLE", s => new OracleConnection(s), DatabaseSyntax.Oracle,
        ["nvarchar2(100)", "number(19)", "number(18,4)", "binary_double", "number(1)", "date", "timestamp(6)"]);

    public string? ConnectionString => Environment.GetEnvironmentVariable(Variable);

    public DbConnection Connect() => Create(ConnectionString!);

    /// <summary>Waits until the server accepts connections. A new container can take minutes.</summary>
    public Task WaitUntilReadyAsync() => Ready.GetOrAdd(Variable, _ => new Lazy<Task>(async () =>
    {
        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (true)
        {
            try
            {
                await using var connection = Connect();
                await connection.OpenAsync();
                return;
            }
            catch (DbException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(1000);
            }
        }
    })).Value;

    public override string ToString() => Variable["UTE_TEST_".Length..];
}

/// <summary>Runs a theory on one server, or skips it if that server isn't there.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class OnAttribute(string server) : DataAttribute
{
    private readonly Server _server = (Server)typeof(Server).GetProperty(server)!.GetValue(null)!;

    public override string? Skip
    {
        get => _server.ConnectionString is null ? $"Set {_server.Variable}, or run eng/test-servers.ps1." : null;
        set => throw new NotSupportedException();
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod) => [[_server]];
}
