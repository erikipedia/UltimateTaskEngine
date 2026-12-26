using System.Net;
using Microsoft.Extensions.DependencyInjection;

namespace UltimateTaskEngine.Samples.Accounting;

/// <summary>Registers the accounting tasks.</summary>
public static class AccountingTasks
{
    /// <summary>Registers <c>accounting.read-invoices</c> and <c>accounting.write-payments</c>.</summary>
    /// <param name="engine">The builder.</param>
    /// <param name="configure">Fills in the settings, for example from configuration.</param>
    /// <param name="createHandler">
    /// Makes what sends the requests. The application logs in there, for example with OAuth, so the tasks never see a
    /// token. It shouldn't follow redirects, which could take the login to another server.
    /// </param>
    /// <returns>The same builder.</returns>
    /// <exception cref="InvalidOperationException">A setting is missing or wrong.</exception>
    public static TaskEngineBuilder AddAccountingTasks(
        this TaskEngineBuilder engine, Action<AccountingOptions> configure, Func<IServiceProvider, HttpMessageHandler> createHandler)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentNullException.ThrowIfNull(createHandler);
        var options = new AccountingOptions();
        configure(options);
        options.Validate();

        // One for the whole application, so that connections are used again. Tasks get it through their constructor.
        engine.Services.AddSingleton(services => new AccountingClient(options, createHandler(services)));
        return engine.AddTask<ReadInvoicesTask>(RetryTrouble).AddTask<WritePaymentsTask>(RetryTrouble);
    }

    /// <summary>
    /// A good start for a service that can be busy or away for a moment. The application can still change it with
    /// <see cref="TaskEngineBuilder.ConfigureTask"/>. Both tasks are safe to repeat.
    /// </summary>
    private static void RetryTrouble(TaskPolicy policy)
    {
        policy.MaxAttempts = 3;
        policy.RetryWhen = error => error is TimeoutException
            or HttpRequestException { StatusCode: null or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError };
    }
}
