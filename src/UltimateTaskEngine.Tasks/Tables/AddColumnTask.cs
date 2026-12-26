namespace UltimateTaskEngine.Tasks;

/// <summary>How a new column is worked out.</summary>
public enum ColumnOperation
{
    /// <summary>The sum.</summary>
    Add,

    /// <summary>The first minus the others.</summary>
    Subtract,

    /// <summary>The product.</summary>
    Multiply,

    /// <summary>The first divided by the others. Whole numbers give a decimal result, so 1 / 2 is 0.5.</summary>
    Divide,

    /// <summary>All of them as one text. Nulls are left out.</summary>
    Concatenate,

    /// <summary>The first one that isn't null. All must be of the same type.</summary>
    FirstNotNull,
}

/// <summary>A column or a fixed value. Set exactly one of them.</summary>
/// <param name="Column">The column's name.</param>
/// <param name="Value">The fixed value.</param>
public sealed record Operand(string? Column = null, object? Value = null);

/// <summary>Input for <see cref="AddColumnTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Name">The new column's name.</param>
/// <param name="Operation">How it's worked out.</param>
/// <param name="Operands">What from, in order.</param>
/// <param name="Separator">What to put between values that are concatenated. Nulls and empty texts are then left out, without a separator.</param>
public sealed record AddColumnInput(
    Table Table, string Name, ColumnOperation Operation, IReadOnlyList<Operand> Operands, string? Separator = null);

/// <summary>
/// Adds a column that's worked out from others. Arithmetic with a null gives null, as in SQL. A result that's
/// too large, or a division by zero, fails the task.
/// </summary>
[TaskType("table.add-column")]
public sealed class AddColumnTask : ITask<AddColumnInput, Table>
{
    private delegate object? Read(IReadOnlyList<object?> row);

    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(AddColumnInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        if (input.Operands.Count == 0)
        {
            throw new ArgumentException($"Column '{input.Name}' needs at least one operand.");
        }

        var operands = input.Operands.Select(o => Resolve(o, table)).ToArray();
        var (type, calculate) = Prepare(input, operands);
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                rows.Add([.. row, calculate([.. operands.Select(o => o.Read(row))])]);
            }
            catch (ArithmeticException exception)
            {
                throw new InvalidDataException(
                    $"In row {rows.Count + 1}, column '{input.Name}' can't be calculated. {exception.Message}", exception);
            }
        }

        return Task.FromResult(Table.FromChecked([.. table.Columns, new Column(input.Name, type)], rows));
    }

    private static (Read Read, ColumnType Type) Resolve(Operand operand, Table table)
    {
        switch (operand)
        {
            case { Column: { } name, Value: null }:
                var index = table.IndexOf(name);
                return (row => row[index], table.Columns[index].Type);

            case { Column: null, Value: { } fixedValue }:
                var (value, type) = Cell.Infer(fixedValue);
                return (_ => value, type);

            default:
                throw new ArgumentException("An operand needs either a column or a value.");
        }
    }

    private static (ColumnType Type, Func<object?[], object?> Calculate) Prepare(
        AddColumnInput input, (Read Read, ColumnType Type)[] operands)
    {
        var operation = input.Operation;
        if (operation == ColumnOperation.Concatenate)
        {
            return (ColumnType.Text, values => input.Separator is { } separator
                ? string.Join(separator, values.Select(Cell.ToText).Where(text => text.Length > 0))
                : string.Concat(values.Select(Cell.ToText)));
        }

        if (input.Separator is not null)
        {
            throw new ArgumentException($"A separator only works with {ColumnOperation.Concatenate}.");
        }

        var types = operands.Select(o => o.Type).Distinct().ToArray();
        if (operation == ColumnOperation.FirstNotNull)
        {
            return types.Length == 1
                ? (types[0], values => values.FirstOrDefault(v => v is not null))
                : throw new ArgumentException($"{operation} needs operands of one type, not {string.Join(" and ", types)}.");
        }

        var (type, combine) = Arithmetic.Prepare(operation, types);
        return (type, values => Array.Exists(values, v => v is null)
            ? null
            : values.Select(v => Cell.ChangeType(v, type)!).Aggregate(combine));
    }
}
