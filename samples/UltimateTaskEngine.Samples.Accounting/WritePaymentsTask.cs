using Microsoft.Extensions.Logging;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Samples.Accounting;

/// <summary>Input for <see cref="WritePaymentsTask"/>.</summary>
/// <param name="Payments">
/// One row per payment, with the columns <c>invoiceId</c>, <c>amount</c> (a decimal), <c>paidOn</c> (a date) and
/// <c>reference</c>, which is the payment's own number. Other columns are kept but not sent.
/// </param>
public sealed record WritePaymentsInput(Table Payments);

/// <summary>
/// Writes payments, one by one. Returns the table with two more columns: <c>paymentId</c>, and <c>error</c> if the
/// service refused that payment. One bad payment doesn't stop the others.
/// </summary>
/// <remarks>
/// If something is wrong that has nothing to do with one payment, such as the login or the network, the task fails. It
/// can then run again: the service knows each payment by its reference, so none is written twice.
/// </remarks>
[TaskType("accounting.write-payments")]
public sealed class WritePaymentsTask(AccountingClient client) : ITask<WritePaymentsInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(WritePaymentsInput input, TaskContext context, CancellationToken cancellationToken)
    {
        // Everything that can be checked first is, so that a mistake doesn't leave half of the payments written.
        var payments = Read(input.Payments);
        Column[] columns = [.. input.Payments.Columns, new("paymentId"), new("error")];
        _ = new Table(columns, []);

        var rows = new List<object?[]>();
        for (var i = 0; i < payments.Count; i++)
        {
            var (id, refusal) = await client.AddPaymentAsync(payments[i], cancellationToken);
            if (refusal is not null)
            {
                context.Logger.LogWarning("Payment {Reference} was refused: {Reason}", payments[i].Reference, refusal);
            }

            rows.Add([.. input.Payments.Rows[i], id, refusal]);
        }

        return new Table(columns, rows);
    }

    private static List<Payment> Read(Table table)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        var payments = new List<Payment>();
        for (var i = 0; i < table.Rows.Count; i++)
        {
            var payment = new Payment(Get<string>("invoiceId"), Get<decimal>("amount"), Get<DateOnly>("paidOn"), Get<string>("reference"));
            if (!references.Add(payment.Reference))
            {
                throw new ArgumentException($"Row {i + 1} has the reference '{payment.Reference}' again. Each payment needs its own.");
            }

            payments.Add(payment);

            T Get<T>(string column) => table[i, column] is T value
                ? value
                : throw new ArgumentException(
                    $"In row {i + 1}, column '{column}' must hold {typeof(T).Name}, but it's {table[i, column]?.GetType().Name ?? "empty"}.");
        }

        return payments;
    }
}
