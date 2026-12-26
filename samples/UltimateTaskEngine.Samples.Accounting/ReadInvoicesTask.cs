using Microsoft.Extensions.Logging;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Samples.Accounting;

/// <summary>Input for <see cref="ReadInvoicesTask"/>.</summary>
/// <param name="Status">Only invoices with this status: <c>open</c> or <c>paid</c>. All if not set.</param>
/// <param name="ChangedSince">
/// Only invoices that changed at this time or later. In a job, <c>$input.lastSuccessAt</c> gives only what's new.
/// </param>
public sealed record ReadInvoicesInput(string? Status = null, DateTimeOffset? ChangedSince = null);

/// <summary>Reads invoices as a table, which every table task can then work on.</summary>
[TaskType("accounting.read-invoices")]
public sealed class ReadInvoicesTask(AccountingClient client) : ITask<ReadInvoicesInput, Table>
{
    // Always the same columns with the same types, also if there are no invoices, so that the next steps can rely on them.
    private static readonly Column[] Columns =
    [
        new("id"),
        new("number"),
        new("customer"),
        new("dueOn", ColumnType.Date),
        new("total", ColumnType.Decimal),
        new("open", ColumnType.Decimal),
        new("status"),
        new("changedAt", ColumnType.DateTime),
    ];

    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(ReadInvoicesInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var rows = new List<object?[]>();
        await foreach (var i in client.GetInvoicesAsync(input.Status, input.ChangedSince, cancellationToken))
        {
            rows.Add([i.Id, i.Number, i.Customer, i.DueOn, i.Total, i.Open, i.Status, i.ChangedAt.UtcDateTime]);
        }

        context.Logger.LogInformation("Read {Count} invoices", rows.Count);
        return new Table(Columns, rows);
    }
}
