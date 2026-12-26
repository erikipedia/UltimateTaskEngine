using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;

namespace UltimateTaskEngine.Tasks;

/// <summary>Registers the MongoDB tasks.</summary>
public static class MongoDbTasks
{
    /// <summary>
    /// Registers the tasks that use MongoDB. Their names start with <c>mongodb.</c>. Add the databases themselves with
    /// <see cref="AddMongoDatabase"/>.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddMongoDbTasks(this TaskEngineBuilder engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Services.TryAddSingleton(services => new MongoDatabases(services, services.GetServices<NamedMongoDatabase>()));
        return engine
            .AddTask<MongoFindTask>()
            .AddTask<MongoAggregateTask>()
            .AddTask<MongoWriteTask>()
            .AddTask<MongoDeleteTask>();
    }

    /// <summary>
    /// Makes a MongoDB database available to pipelines. They can do whatever its account can, so give that account
    /// only the rights it needs.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <param name="name">What pipelines call it.</param>
    /// <param name="createClient">
    /// Creates the client. It's called once and the client is reused, as MongoDB recommends. The application owns it.
    /// </param>
    /// <param name="database">The database's name on the server.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">A name is missing, or the name is taken.</exception>
    public static TaskEngineBuilder AddMongoDatabase(
        this TaskEngineBuilder engine, string name, Func<IServiceProvider, IMongoClient> createClient, string database)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(createClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        if (engine.Services.Select(s => s.IsKeyedService ? null : s.ImplementationInstance as NamedMongoDatabase)
            .Any(other => other is not null && other.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"The name '{name}' is already taken.", nameof(name));
        }

        engine.Services.AddSingleton(new NamedMongoDatabase(name, createClient, database));
        return engine;
    }
}

/// <summary>The MongoDB databases that the application registered with <see cref="MongoDbTasks.AddMongoDatabase"/>.</summary>
/// <remarks>Pipelines only know their names, so definitions never hold connection strings or passwords.</remarks>
public sealed class MongoDatabases
{
    private readonly Dictionary<string, (Lazy<IMongoClient> Client, string Database)> _databases;

    internal MongoDatabases(IServiceProvider services, IEnumerable<NamedMongoDatabase> databases) =>
        _databases = databases.ToDictionary(
            d => d.Name,
            d => (new Lazy<IMongoClient>(() => d.CreateClient(services)), d.Database),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns a registered database.</summary>
    /// <param name="name">The name it was registered under.</param>
    /// <returns>The database.</returns>
    /// <exception cref="ArgumentException">There is no database with that name.</exception>
    public IMongoDatabase Get(string name)
    {
        if (!_databases.TryGetValue(name, out var database))
        {
            throw new ArgumentException(
                $"There is no MongoDB database '{name}'. The registered ones are: {string.Join(", ", _databases.Keys)}.");
        }

        return database.Client.Value.GetDatabase(database.Database);
    }
}

internal sealed record NamedMongoDatabase(string Name, Func<IServiceProvider, IMongoClient> CreateClient, string Database);
