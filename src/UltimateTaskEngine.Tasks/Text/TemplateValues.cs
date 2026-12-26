using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using Fluid;
using Fluid.Values;

namespace UltimateTaskEngine.Tasks;

/// <summary>Turns cells into the values of the template library and back.</summary>
internal static class TemplateValues
{
    public static FluidValue FromSetting(string name, object? value)
    {
        try
        {
            return value is null or System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined }
                ? EmptyCell.Instance
                : FromCell(Cell.Infer(value).Value);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new ArgumentException($"The value '{name}' can't be used in a template. {exception.Message}", exception);
        }
    }

    public static FluidValue FromCell(object? cell) => cell switch
    {
        null => EmptyCell.Instance,
        string text => StringValue.Create(text),
        bool flag => BooleanValue.Create(flag),
        long number => NumberValue.Create(number),
        decimal number => NumberValue.Create(number),
        double number => FromDouble(number),
        DateOnly date => PlainDateTimeValue.Create(date),
        DateTime { Kind: DateTimeKind.Utc } time => DateTimeValue.Create(new DateTimeOffset(time)),
        DateTime time => PlainDateTimeValue.Create(time),
        _ => throw new ArgumentException($"A value of type {cell.GetType()} can't be used in a template."),
    };

    /// <summary>Returns a value as a cell, or itself if it's a table, a row or a list.</summary>
    public static object? ToCell(FluidValue value, TemplateContext context)
    {
        if (value.IsNil() || value is EmptyCell)
        {
            return null;
        }

        return value.Type switch
        {
            FluidValues.Boolean => value.ToBooleanValue(context),
            FluidValues.Number when value is NumberValue => value.ToNumberValue(context),
            FluidValues.Number => double.Parse(value.ToStringValue(context), CultureInfo.InvariantCulture),
            FluidValues.DateTime => value.ToObjectValue(context) switch
            {
                DateTimeOffset { Offset.Ticks: 0 } time => time.UtcDateTime,
                DateTimeOffset time => time.DateTime,
                var other => other,
            },
            FluidValues.String or FluidValues.Blank or FluidValues.Empty => value.ToStringValue(context),
            _ => value,
        };
    }

    public static string ToText(FluidValue value, TemplateContext context) =>
        ToCell(value, context) is var cell and not FluidValue ? Cell.ToText(cell) : value.ToStringValue(context);

    // The library calculates with decimals. Text keeps what they can't hold, such as 1E+300 or NaN.
    private static FluidValue FromDouble(double number)
    {
        var text = Cell.ToText(number);
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact) && (exact != 0 || number == 0)
            ? NumberValue.Create(exact)
            : StringValue.Create(text);
    }
}

/// <summary>
/// A cell without a value. It's known, so unlike the library's own null it isn't an error in strict mode. It's written as
/// nothing and counts as false.
/// </summary>
internal sealed class EmptyCell : FluidValue
{
    public static readonly EmptyCell Instance = new();

    private EmptyCell()
    {
    }

    public override FluidValues Type => FluidValues.Nil;

    public override bool Equals(FluidValue? other) => other is null || other.IsNil() || other is EmptyCell || other.Type == FluidValues.Blank;

    public override bool Equals(object? obj) => obj is FluidValue other && Equals(other);

    public override int GetHashCode() => 0;

    public override bool ToBooleanValue(TemplateContext context) => false;

    public override decimal ToNumberValue(TemplateContext context) => 0;

    public override string ToStringValue(TemplateContext context) => string.Empty;

    public override object? ToObjectValue(TemplateContext context) => null;
}

/// <summary>What tables, rows and lists of names have in common: they have members, but can't be written themselves.</summary>
internal abstract class TemplateObject : FluidValue
{
    public override FluidValues Type => FluidValues.Dictionary;

    /// <summary>What it is, for messages.</summary>
    protected abstract string Kind { get; }

    public override ValueTask<FluidValue> GetIndexAsync(FluidValue index, TemplateContext context) =>
        GetValueAsync(index.ToStringValue(context), context);

    public override bool Equals(FluidValue? other) => ReferenceEquals(this, other);

    public override bool Equals(object? obj) => ReferenceEquals(this, obj);

    public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);

    public override bool ToBooleanValue(TemplateContext context) => true;

    public override decimal ToNumberValue(TemplateContext context) => throw NotOne();

    public override string ToStringValue(TemplateContext context) => throw NotOne();

    public override object ToObjectValue(TemplateContext context) => this;

    public override ValueTask WriteToAsync(IFluidOutput output, TextEncoder encoder, TemplateContext context) => throw NotOne();

    private ArgumentException NotOne() =>
        new($"{Kind} isn't a single value. Loop over it, name one of its members, or write it as JSON with | json.");
}

/// <summary>A table in a template: a list of rows, with <c>size</c>, <c>first</c>, <c>last</c> and <c>columns</c>.</summary>
internal sealed class TableValue(string name, Table table) : TemplateObject
{
    private readonly RowValue?[] _rows = new RowValue?[table.Rows.Count];
    private readonly Dictionary<int, ILookup<object, int>> _indexes = [];

    public Table Table => table;

    public override FluidValues Type => FluidValues.Array;

    protected override string Kind => $"Table '{name}'";

    public override ValueTask<FluidValue> GetValueAsync(string name1, TemplateContext context) => name1.ToLowerInvariant() switch
    {
        "size" => NumberValue.Create(table.Rows.Count),
        "first" => Row(0),
        "last" => Row(table.Rows.Count - 1),
        "columns" => ArrayValue.Create([.. table.Columns.Select(c => StringValue.Create(c.Name))]),
        _ => throw new ArgumentException(
            $"{Kind} has no '{name1}'. It has size, first, last and columns. For a column's value, name a row: {name}.first.{name1}, or loop over the rows."),
    };

    public override ValueTask<FluidValue> GetIndexAsync(FluidValue index, TemplateContext context)
    {
        if (index is not NumberValue || index.ToNumberValue(context) is var number && (number % 1 != 0 || Math.Abs(number) > int.MaxValue))
        {
            throw new ArgumentException($"{Kind} takes the number of a row in brackets, such as {name}[0].");
        }

        // As usual in Liquid, -1 is the last row.
        return Row((int)number < 0 ? table.Rows.Count + (int)number : (int)number);
    }

    public override async IAsyncEnumerable<FluidValue> EnumerateAsync(TemplateContext context)
    {
        for (var i = 0; i < _rows.Length; i++)
        {
            yield return Row(i);
        }

        await Task.CompletedTask;
    }

    /// <summary>Finds the rows with a value in a column. It remembers where each value is, so that inner loops stay fast.</summary>
    public FluidValue Where(string column, FluidValue value, TemplateContext context)
    {
        var index = table.IndexOf(column);
        if (TemplateValues.ToCell(value, context) is not { } wanted)
        {
            // As in SQL, nothing equals null.
            return new TableValue(name, Table.FromChecked(table.Columns, []));
        }

        var type = table.Columns[index].Type;
        var fits = wanted switch
        {
            string => type == ColumnType.Text,
            bool => type == ColumnType.Boolean,
            decimal or double => Arithmetic.IsNumber(type),
            _ => type is ColumnType.Date or ColumnType.DateTime,
        };
        if (!fits)
        {
            throw new ArgumentException(
                $"Column '{column}' of table '{name}' holds {type}, so it can't be compared with '{TemplateValues.ToText(value, context)}'. Convert one of them with table.select first.");
        }

        if (!_indexes.TryGetValue(index, out var rows))
        {
            _indexes[index] = rows = Enumerable.Range(0, _rows.Length)
                .Where(i => table.Rows[i][index] is not null)
                .ToLookup(i => Key(TemplateValues.ToCell(TemplateValues.FromCell(table.Rows[i][index]), context)!));
        }

        return new TableValue(name, Table.FromChecked(table.Columns, [.. rows[Key(wanted)].Select(i => table.Rows[i])]));
    }

    private static object Key(object cell) => cell is DateOnly date ? date.ToDateTime(TimeOnly.MinValue) : cell;

    private RowValue Row(int index) => index >= 0 && index < _rows.Length
        ? _rows[index] ??= new RowValue(name, table, table.Rows[index])
        : throw new ArgumentException(_rows.Length == 0
            ? $"{Kind} has no rows. Check {name}.size first."
            : $"{Kind} has {_rows.Length} rows, so there is no row {index} (the first is 0).");
}

/// <summary>A row in a template. Its members are its columns, and a loop over it gives each column's name and value.</summary>
internal sealed class RowValue(string tableName, Table table, IReadOnlyList<object?> row) : TemplateObject
{
    public Table Table => table;

    public IReadOnlyList<object?> Cells => row;

    protected override string Kind => $"A row of table '{tableName}'";

    public override ValueTask<FluidValue> GetValueAsync(string name, TemplateContext context) => table.TryIndexOf(name) is { } index
        ? TemplateValues.FromCell(row[index])
        : throw new ArgumentException(
            $"Table '{tableName}' has no column '{name}'. It has: {string.Join(", ", table.Columns.Take(20).Select(c => c.Name))}.");

    public override async IAsyncEnumerable<FluidValue> EnumerateAsync(TemplateContext context)
    {
        for (var i = 0; i < row.Count; i++)
        {
            yield return ArrayValue.Create([StringValue.Create(table.Columns[i].Name), TemplateValues.FromCell(row[i])]);
        }

        await Task.CompletedTask;
    }
}
