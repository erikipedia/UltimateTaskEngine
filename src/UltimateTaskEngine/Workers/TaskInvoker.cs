using Microsoft.Extensions.DependencyInjection;

namespace UltimateTaskEngine;

/// <summary>Creates and calls a task. The same in every kind of worker.</summary>
internal static class TaskInvoker
{
    /// <returns>Whether the task agreed to run, and its output.</returns>
    public static async Task<(bool Executed, object? Output)> InvokeAsync(
        IServiceScopeFactory scopes,
        TaskDescriptor descriptor,
        TaskContext context,
        Func<object?> getInput,
        Func<Task> onStarting,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The scope ends before this returns, so a task that fails while being disposed isn't a success.
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var task = scope.ServiceProvider.GetRequiredService(descriptor.ImplementationType);
            if (!descriptor.CanExecute(task, context))
            {
                return (false, null);
            }

            var input = getInput();
            cancellationToken.ThrowIfCancellationRequested();
            await onStarting().ConfigureAwait(false);
            return (true, await descriptor.ExecuteAsync(task, input, context, cancellationToken).ConfigureAwait(false));
        }
    }
}
