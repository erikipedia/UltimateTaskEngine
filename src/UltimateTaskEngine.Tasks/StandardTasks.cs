using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace UltimateTaskEngine.Tasks;

/// <summary>Registers the standard tasks.</summary>
public static class StandardTasks
{
    /// <summary>Registers the tasks that work on tables and text in memory. Their names start with <c>table.</c>, <c>text.</c> or <c>date.</c>.</summary>
    /// <param name="engine">The builder.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddTableTasks(this TaskEngineBuilder engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return engine
            .AddTask<FilterTask>()
            .AddTask<SortTask>()
            .AddTask<SelectTask>()
            .AddTask<AddColumnTask>()
            .AddTask<CalculateTask>()
            .AddTask<JoinTask>()
            .AddTask<UnionTask>()
            .AddTask<AggregateTask>()
            .AddTask<PivotTask>()
            .AddTask<ExpandListTask>()
            .AddTask<ChildrenTask>()
            .AddTask<DistinctTask>()
            .AddTask<DifferenceTask>()
            .AddTask<HasRowsTask>()
            .AddTask<ExpandObjectTask>()
            .AddTask<LimitTask>()
            .AddTask<SplitTask>()
            .AddTask<RowsTask>()
            .AddTask<RoundTask>()
            .AddTask<DatePartTask>()
            .AddTask<DateAddTask>()
            .AddTask<PeriodStartTask>()
            .AddTask<ChangeTimeZoneTask>()
            .AddTask<DateRangeTask>()
            .AddTask<CompareTask>()
            .AddTask<FromJsonTask>()
            .AddTask<ToJsonTask>()
            .AddTask<FromCsvTask>()
            .AddTask<ToCsvTask>()
            .AddTask<ExtractTextTask>()
            .AddTask<TextTemplateTask>();
    }

    /// <summary>
    /// Registers the tasks that work with files and folders, on this computer or the network. Their names start with
    /// <c>file.</c>. Pipelines can only use the folders given here, with everything below them.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <param name="folder">A folder that pipelines may use.</param>
    /// <param name="moreFolders">More of them.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddFileTasks(this TaskEngineBuilder engine, string folder, params string[] moreFolders)
    {
        ArgumentNullException.ThrowIfNull(moreFolders);
        return engine.AddFileTasks(options =>
        {
            foreach (var allowed in moreFolders.Prepend(folder))
            {
                options.Folders.Add(allowed);
            }
        });
    }

    /// <summary>
    /// Registers the tasks that work with files and folders, on this computer or the network. Their names start with
    /// <c>file.</c>.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <param name="configure">Says which folders pipelines may use.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">There is neither a folder nor <see cref="FileTaskOptions.AllowAnyFolder"/>, or there are both.</exception>
    public static TaskEngineBuilder AddFileTasks(this TaskEngineBuilder engine, Action<FileTaskOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new FileTaskOptions();
        configure(options);
        engine.Services.TryAddSingleton(new FileFolders(options));
        return engine
            .AddTask<FileListTask>()
            .AddTask<ReadFileTask>()
            .AddTask<ReadTextTask>()
            .AddTask<WriteFileTask>()
            .AddTask<WriteTextTask>()
            .AddTask<FileCopyTask>()
            .AddTask<FileMoveTask>()
            .AddTask<FileDeleteTask>();
    }

    /// <summary>
    /// Registers the tasks that use databases. Their names start with <c>database.</c>. Add the databases themselves
    /// with <see cref="AddDatabase"/>.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddDatabaseTasks(this TaskEngineBuilder engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Services.TryAddSingleton(services => new DatabaseConnections(services, services.GetServices<NamedDatabase>()));
        return engine.AddTask<DatabaseQueryTask>().AddTask<DatabaseExecuteTask>().AddTask<DatabaseWriteTask>().AddTask<DatabaseDeleteTask>();
    }

    /// <summary>
    /// Makes a database available to pipelines. They can do whatever its account can, so give that account only the
    /// rights it needs.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <param name="name">What pipelines call it.</param>
    /// <param name="createConnection">Creates a closed connection, with the database library of your choice.</param>
    /// <param name="syntax">How it wants names and parameters to be written. Standard SQL if left out.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">The name is missing or taken.</exception>
    public static TaskEngineBuilder AddDatabase(
        this TaskEngineBuilder engine, string name, Func<IServiceProvider, DbConnection> createConnection, DatabaseSyntax? syntax = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(createConnection);
        CheckName<NamedDatabase>(engine, name, d => d.Name);
        engine.Services.AddSingleton(new NamedDatabase(name, createConnection, syntax ?? DatabaseSyntax.Standard));
        return engine;
    }

    /// <summary>
    /// Registers the tasks that use web services. Their names start with <c>web.</c>. Add the services themselves with
    /// <see cref="AddWebConnection"/>.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddWebTasks(this TaskEngineBuilder engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Services.TryAddSingleton(services => new WebConnections(
            services.GetServices<NamedWebConnection>(), services.GetRequiredService<TimeProvider>()));
        return engine.AddTask<WebGetTask>().AddTask<WebGetTableTask>().AddTask<WebSendTask>().AddTask<WebSendRowsTask>();
    }

    /// <summary>Makes a web service available to pipelines. They can reach every address below the base address, and no others.</summary>
    /// <param name="engine">The builder.</param>
    /// <param name="name">What pipelines call it.</param>
    /// <param name="baseAddress">Where it is, such as <c>https://example.com/api/</c>.</param>
    /// <param name="configure">Sets logins, limits and the like.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">The name is missing or taken, or the address can't be used.</exception>
    public static TaskEngineBuilder AddWebConnection(
        this TaskEngineBuilder engine, string name, string baseAddress, Action<WebConnectionOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(baseAddress);
        CheckName<NamedWebConnection>(engine, name, c => c.Name);

        // Without the last slash, "orders" would replace the last part of the address instead of following it.
        if (!Uri.TryCreate(baseAddress.TrimEnd('/') + "/", UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps)
            || address.Query.Length + address.Fragment.Length + address.UserInfo.Length > 0)
        {
            throw new ArgumentException(
                $"The base address of '{name}' must start with http:// or https:// and can't have a login, '?' or '#'.", nameof(baseAddress));
        }

        var options = new WebConnectionOptions();
        configure?.Invoke(options);
        engine.Services.AddSingleton(new NamedWebConnection(name, address, options));
        return engine;
    }

    /// <summary>
    /// Registers the tasks that send email. Their names start with <c>email.</c>.
    /// Add the senders themselves with <see cref="AddEmailSender"/>.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddMessageTasks(this TaskEngineBuilder engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Services.TryAddSingleton(services => new MessageSenders(services, services.GetServices<NamedSender>()));
        return engine.AddTask<EmailSendTask>().AddTask<EmailSendRowsTask>();
    }

    /// <summary>Makes an email sender available to pipelines. They can't change its From address or its settings.</summary>
    /// <param name="engine">The builder.</param>
    /// <param name="name">What pipelines call it.</param>
    /// <param name="from">The address emails come from.</param>
    /// <param name="createSender">Makes the sender, such as an <see cref="SmtpEmailSender"/>. It's called each time a task runs.</param>
    /// <param name="configure">Sets a test recipient, a limit and the sender's name.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">The name is missing or taken, or an address or setting is wrong.</exception>
    public static TaskEngineBuilder AddEmailSender(
        this TaskEngineBuilder engine, string name, string from, Func<IServiceProvider, IEmailSender> createSender, Action<MessageSenderOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(createSender);
        var options = CheckSender(engine, name, from, configure);
        engine.Services.AddSingleton(new NamedSender(name, createSender, from, options));
        return engine;
    }

    private static MessageSenderOptions CheckSender(
        TaskEngineBuilder engine, string name, string from, Action<MessageSenderOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CheckName<NamedSender>(engine, name, s => s.Name);
        var options = new MessageSenderOptions();
        configure?.Invoke(options);
        try
        {
            // Applications without nullable checks can pass null.
            // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
            MessageSenders.CheckEmail(from ?? "");
            if (options.TestRecipient is { } test)
            {
                MessageSenders.CheckEmail(test);
            }
        }
        catch (FormatException exception)
        {
            throw new ArgumentException($"Sender '{name}': {exception.Message}", exception);
        }

        return options.MaxMessagesPerTask > 0
            ? options
            : throw new ArgumentException($"Sender '{name}': MaxMessagesPerTask must be more than 0.");
    }

    private static void CheckName<T>(TaskEngineBuilder engine, string name, Func<T, string> getName)
        where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (engine.Services.Select(s => s.IsKeyedService ? null : s.ImplementationInstance as T).OfType<T>()
            .Any(other => getName(other).Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"The name '{name}' is already taken.", nameof(name));
        }
    }
}
